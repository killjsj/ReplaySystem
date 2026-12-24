using System;
using System.Collections.Generic;
using System.IO;
using InventorySystem.Items;
using InventorySystem.Items.ToggleableLights;
using Radio = InventorySystem.Items.Radio.RadioItem;
using LabApi.Features.Wrappers;
using Mirror;
using UnityEngine;

namespace ReplaySystem
{
    internal struct GroundItem
    {
        public ushort Serial;
        public ItemType Type;
        public Vector3 Position, Scale;
        public Quaternion Rotation;
        public float Weight;
        public ushort Amount;
        public float Battery;
        public byte RadioState;

        public bool Same(GroundItem other) => Serial == other.Serial && Type == other.Type &&
            Amount == other.Amount && RadioState == other.RadioState && Battery == other.Battery &&
            Weight == other.Weight && Position == other.Position && Rotation == other.Rotation && Scale == other.Scale;

        public void Write(NetworkWriter writer)
        {
            writer.WriteUShort(Serial);
            writer.WriteInt((int)Type);
            writer.WriteVector3(Position);
            writer.WriteQuaternion(Rotation);
            writer.WriteVector3(Scale);
            writer.WriteFloat(Weight);
            writer.WriteUShort(Amount);
            if (Type == ItemType.Radio)
            {
                writer.WriteByte(RadioState);
                writer.WriteFloat(Battery);
            }
        }

        public static GroundItem Read(NetworkReader r, bool details)
        {
            var item = new GroundItem
            {
                Serial = r.ReadUShort(), Type = (ItemType)r.ReadInt(), Position = r.ReadVector3(),
                Rotation = r.ReadQuaternion(), Scale = r.ReadVector3(), Weight = r.ReadFloat()
            };
            if (details)
            {
                item.Amount = r.ReadUShort();
                if (item.Type == ItemType.Radio)
                {
                    item.RadioState = r.ReadByte();
                    item.Battery = r.ReadFloat();
                }
            }
            float norm = Quaternion.Dot(item.Rotation, item.Rotation);
            if (!(item.Position.sqrMagnitude < 1e12f && item.Scale.sqrMagnitude < 1e8f &&
                  norm > 0.9f && norm < 1.1f && Math.Abs(item.Weight) < 1e6f))
                throw new InvalidDataException("Invalid pickup pose");
            return item;
        }
    }

    internal sealed class ItemCapture
    {
        public const uint LegacyExtension = 0x314D5449;
        public const uint ItemExtension = 0x324D5449;
        public const uint VoiceExtension = 0x334D5449;
        public const uint WorldExtension = 0x344D5449;
        public const uint PlayerExtension = 0x354D5449;
        public const uint InteractionExtension = 0x364D5449;
        public const uint SceneExtension = 0x374D5449;
        public const uint SubtitleExtension = 0x384D5449;
        public const uint Extension = 0x394D5449; // ITM9 adds role assignment counters and world interactions.
        public const uint DamageExtension = 0x414D5449; // ITMA adds shot rays and damage after contacts.
        public const uint BallExtension = 0x434D5449; // ITMC appends SCP-018 predictions after sync.
        public const uint SyncExtension = 0x424D5449; // ITMB adds a review-only delta after voice.
        readonly SyncCapture sync = new();
        public readonly WorldCapture World = new();
        readonly Dictionary<uint, GroundItem> baseline = new();
        readonly HashSet<uint> seen = new();
        int frame, key;
        bool refresh;

        public void Write(NetworkWriter w, RpcTrack events, VoiceCapture voice)
        {
            int start = w.Position;
            w.WriteUInt(SyncExtension);
            sync.Capture();
            World.Write(w);
            Director.Actions.Drain(w);
            events.DrainInteractions(w);
            events.Scene.Write(w);
            events.Drain(w);
            voice.Drain(w);
            sync.Write(w);
            if (World.Balls.Position > 0)
            {
                int tail = w.Position;
                w.Position = start;
                w.WriteUInt(BallExtension);
                w.Position = tail;
                w.WriteArraySegmentAndSize(World.Balls.ToArraySegment());
            }
            int offset = w.Position;
            w.WriteUShort(0);
            ushort count = 0;
            foreach (var p in Player.List)
            {
                if (p.IsDestroyed || p.IsHost || p.IsPrefab || Director.RecordingArea?.Contains(p.ReferenceHub) == false || !(p.RoleBase is PlayerRoles.FirstPersonControl.IFpcRole)) continue;
                var inventory = p.Inventory;
                var items = inventory.UserInventory.Items;
                if (items.Count == 0) continue;
                count++;
                w.WriteUInt(p.NetworkId);
                w.WriteUShort(inventory.CurItem.SerialNumber);
                w.WriteUShort(checked((ushort)items.Count));
                foreach (var pair in items)
                {
                    w.WriteUShort(pair.Key);
                    w.WriteInt((int)pair.Value.ItemTypeId);
                    ushort status = 0;
                    if (pair.Value is ToggleableLightItemBase light && light.IsEmittingLight) status = 1;
                    if (pair.Value is Radio radio)
                        status = (ushort)(radio.BatteryPercent | (((int)radio.RangeLevel + 1) << 8));
                    if (pair.Value is InventorySystem.Items.Usables.UsableItem usable)
                    {
                        status = (ushort)(usable.IsUsing ? 1 : 0);
                        if (usable is InventorySystem.Items.Usables.Scp1344.Scp1344Item goggles)
                            status |= (ushort)((byte)goggles.Status << 8);
                    }
                    w.WriteUShort(status);
                }
            }
            PatchCount(w, offset, count);

            // Every delta refers directly to one keyframe, never to a chain.
            if (frame == 0 || frame - key >= 100 || refresh)
            {
                key = frame;
                baseline.Clear();
            }
            w.WriteInt(key);
            offset = w.Position;
            w.WriteUShort(0);
            count = 0;
            seen.Clear();
            foreach (var p in Pickup.List)
            {
                if (p.IsDestroyed || p.IsPrefab || !p.IsSpawned || p.NetworkIdentity.visible == Visibility.ForceHidden ||
                    p.Base is InventorySystem.Items.ThrowableProjectiles.ThrownProjectile) continue;
                if (Director.RecordingArea?.Contains(p.Position) == false) continue;
                uint id = p.NetworkIdentity.netId;
                var state = new GroundItem
                {
                    Serial = p.Serial, Type = p.Type, Position = p.Position, Rotation = p.Rotation,
                    Scale = p.Transform.localScale, Weight = p.Weight
                };
                if (p is AmmoPickup stack) state.Amount = stack.Ammo;
                if (p is RadioPickup radio)
                {
                    state.Battery = radio.Battery;
                    state.RadioState = (byte)((int)radio.RangeLevel | (radio.IsEnabled ? 128 : 0));
                }
                seen.Add(id);
                if (frame == key) baseline[id] = state;
                else if (baseline.TryGetValue(id, out var original) && state.Same(original)) continue;
                w.WriteUInt(id);
                state.Write(w);
                count++;
            }
            PatchCount(w, offset, count);
            int changed = count;
            offset = w.Position;
            w.WriteUShort(0);
            count = 0;
            foreach (var id in baseline.Keys)
                if (!seen.Contains(id)) { w.WriteUInt(id); count++; }
            PatchCount(w, offset, count);
            // Map setup and mass movement can make the old baseline expensive.
            refresh = key != frame && (changed + count) * 4 > Math.Max(16, baseline.Count);
            w.WriteInt(start);
            frame++;
        }

        static void PatchCount(NetworkWriter w, int offset, ushort count)
        {
            int end = w.Position;
            w.Position = offset;
            w.WriteUShort(count);
            w.Position = end;
        }
    }

    internal sealed class ItemFrame
    {
        public readonly Dictionary<uint, GroundItem> Ground = new();
        public readonly Dictionary<uint, ushort> Held = new();
        public readonly Dictionary<ushort, (uint Owner, ItemType Type, ushort Status)> Inventory = new();
        public ArraySegment<byte> Events, Voice, World, Sync, Balls;
        public bool HasWorld, HasPlayers;
        public double Clock;
        public readonly Dictionary<uint,PlayerFrame> Players = new();
        public ArraySegment<byte> States, Actions, Contacts, Damage, Interactions, Scene, PublicEvents;
        public bool Enabled;
        public bool Details;

        public static ArraySegment<byte> Extension(byte[] frame)
        {
            int start = BitConverter.ToInt32(frame, frame.Length - 4);
            if (start < 0 || start > frame.Length - 8)
                throw new InvalidDataException("Invalid item extension");
            return new ArraySegment<byte>(frame, start, frame.Length - start - 4);
        }

        public void Load(NetworkReader r, int index, Take take, ItemBaseline cache)
        {
            Ground.Clear();
            Held.Clear();
            Inventory.Clear();
            Events = Voice = World = Sync = Balls = default;
            Players.Clear();
            Actions = States = Contacts = Damage = Interactions = Scene = PublicEvents = default;
            HasWorld = HasPlayers = false;
            Enabled = r.Remaining != 0;
            if (!Enabled) return;
            int offset = r.Position;
            ReadTracks(r, false);
            ReadInventory(r, index, take, cache, offset);
        }

        // The voice-only reader shares the frame layout without instantiating
        // player snapshots or loading pickup baselines for skipped frames.
        public ArraySegment<byte> ReadTracks(NetworkReader r, bool speechOnly)
        {
            Voice = default;
            uint version = r.ReadUInt();
            bool sync = version == ItemCapture.SyncExtension || version == ItemCapture.BallExtension;
            bool contacts = sync || version == ItemCapture.Extension || version == ItemCapture.DamageExtension;
            bool current = contacts || version == ItemCapture.SubtitleExtension ||
                version == ItemCapture.SceneExtension;
            HasPlayers = current || version == ItemCapture.InteractionExtension || version == ItemCapture.PlayerExtension;
            HasWorld = HasPlayers || version == ItemCapture.WorldExtension;
            if (HasWorld) World = r.ReadArraySegmentAndSize();
            if (HasPlayers)
            {
                Clock = r.ReadDouble();
                var playerBlock = r.ReadArraySegmentAndSize();
                if (!speechOnly)
                {
                    using var people = NetworkReaderPool.Get(playerBlock);
                    while (people.Remaining > 0)
                        Players.Add(people.ReadUInt(), new PlayerFrame(people, current, contacts));
                }
                States = r.ReadArraySegmentAndSize();
                Actions = r.ReadArraySegmentAndSize();
                if (contacts) Contacts = r.ReadArraySegmentAndSize();
                if (sync || version == ItemCapture.DamageExtension) Damage = r.ReadArraySegmentAndSize();
                if (current || version == ItemCapture.InteractionExtension) Interactions = r.ReadArraySegmentAndSize();
                if (current)
                {
                    Scene = r.ReadArraySegmentAndSize();
                    PublicEvents = r.ReadArraySegmentAndSize();
                }
            }
            Details = HasWorld || version == ItemCapture.VoiceExtension || version == ItemCapture.ItemExtension;
            if (!Details && version != ItemCapture.LegacyExtension) throw new InvalidDataException("Unknown frame extension");
            Events = r.ReadArraySegmentAndSize();
            if (HasWorld || version == ItemCapture.VoiceExtension) Voice = r.ReadArraySegmentAndSize();
            Sync = sync ? r.ReadArraySegmentAndSize() : default;
            Balls = version == ItemCapture.BallExtension ? r.ReadArraySegmentAndSize() : default;
            return Voice;
        }

        void ReadInventory(NetworkReader r, int index, Take take, ItemBaseline cache, int offset)
        {
            int actors = r.ReadUShort();
            for (int i = 0; i < actors; i++)
            {
                uint owner = r.ReadUInt();
                Held.Add(owner, r.ReadUShort());
                int count = r.ReadUShort();
                for (int j = 0; j < count; j++) Inventory.Add(r.ReadUShort(), (owner, (ItemType)r.ReadInt(), Details ? r.ReadUShort() : (ushort)0));
            }
            int key = r.ReadInt();
            if (key < 0 || key > index || index - key >= 100) throw new InvalidDataException("Invalid pickup keyframe");
            if (key < index && cache == null) throw new InvalidDataException("Expected full pickup frame");
            if (key < index) cache.CopyTo(Ground, take, key);
            ReadGround(r, Ground, Details);
            if (cache != null && (r.ReadInt() != offset || r.Remaining != 0))
                throw new InvalidDataException("Invalid item frame length");
        }

        static void ReadGround(NetworkReader r, Dictionary<uint, GroundItem> target, bool details)
        {
            int count = r.ReadUShort();
            for (int i = 0; i < count; i++) target[r.ReadUInt()] = GroundItem.Read(r, details);
            count = r.ReadUShort();
            for (int i = 0; i < count; i++) target.Remove(r.ReadUInt());
        }
    }

    internal sealed class ItemBaseline
    {
        readonly ItemFrame cached = new();
        int current = -1;

        public void CopyTo(Dictionary<uint, GroundItem> target, Take take, int key)
        {
            if (current != key)
            {
                using var r = NetworkReaderPool.Get(ItemFrame.Extension(take.Read(key)));
                cached.Load(r, key, take, null);
                current = key;
            }
            foreach (var pair in cached.Ground) target.Add(pair.Key, pair.Value);
        }
    }
}
