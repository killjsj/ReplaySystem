using System;
using System.Linq;
using System.Collections.Generic;
using AudioPooling;
using HarmonyLib;
using InventorySystem.Items.Firearms.Modules;
using InventorySystem.Items.Firearms.ShotEvents;
using InventorySystem.Items.Identifiers;
using PlayerRoles.FirstPersonControl;
using Gun = InventorySystem.Items.Firearms.Firearm;
using Interaction = ReplaySystem.RpcTrack.Interaction;
using InventorySystem;
using InventorySystem.Items;
using InventorySystem.Items.Autosync;
using InventorySystem.Items.Pickups;
using InventorySystem.Items.Usables;
using InventorySystem.Items.Usables.Scp1344;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using Mirror;
using RelativePositioning;
using RadioMessages = InventorySystem.Items.Radio.RadioMessages;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    internal sealed class ItemStage : IDisposable
    {
        [ThreadStatic] internal static ReferenceHub AddingFor;
        public bool FireEnabled;
        public readonly ShotPlayback Shots = new();
        public int Fired { get; private set; }
        public void ResetFireCount() => Fired = Shots.Drawn = Shots.Replayed = 0;

        // Replay the hit test only. Calling ServerShoot would spend ammo, send
        // another observer RPC and produce a second muzzle sound.
        void Fire(ushort serial, ArraySegment<byte> packet)
        {
            if (!carried.TryGetValue(serial, out var held) || held.Actor.IsDestroyed || !held.Actor.IsAlive ||
                held.Copy.IsDestroyed || !(held.Copy.Base is Gun gun) || gun.Owner != held.Actor.ReferenceHub ||
                held.Actor.Inventory.CurItem.SerialNumber != gun.ItemSerial || held.Actor.Inventory.CurInstance != gun ||
                !(held.Actor.RoleBase is IFpcRole role) || !role.FpcModule.ModuleReady ||
                !gun.TryGetModule<IHitregModule>(out var hitreg, true)) return;
            var data = packet.Array;
            int offset = packet.Offset;
            int index = data[offset + 6];
            if (index >= gun.AllSubcomponents.Length || packet.Count != data[offset + 5] + 6) return;
            byte opcode = data[offset + 7];
            int value = packet.Count > 8 ? data[offset + 8] : 0;
            int count = 1;
            var id = new ItemIdentifier(gun);
            ShotEvent single = null;
            switch (gun.AllSubcomponents[index])
            {
                case AutomaticActionModule automatic when opcode == 3 && packet.Count == 9:
                    count = Math.Min(value, automatic.ChamberSize);
                    break;
                case PumpActionModule when opcode == 2 && packet.Count >= 9:
                    count = packet.Count - 8;
                    break;
                case DoubleActionModule when opcode == 3 && packet.Count == 8:
                    single = new BulletShotEvent(id);
                    break;
                case DisruptorActionModule when opcode == 5 && packet.Count == 9 && (value == 1 || value == 2):
                    single = new DisruptorShotEvent(gun, (DisruptorActionModule.FiringState)value);
                    break;
                default: return;
            }
            if (count <= 0 || count > 8) return;
            var args = new PlayerShootingWeaponEventArgs(gun.Owner, gun);
            PlayerEvents.OnShootingWeapon(args);
            if (!args.IsAllowed) return;
            role.FpcModule.MouseLook.UpdateRotation();
            for (int i = 0; i < count; i++)
            {
                int chamber = gun.AllSubcomponents[index] is PumpActionModule ? data[offset + 8 + i] : i;
                var shot = Shots.Next(serial, held.Actor, gun.ItemTypeId);
                if (shot != null && shot.Rays.Count == 0) continue;
                Patches.ShotCapture.Fire(hitreg, single ?? new BulletShotEvent(id, chamber), shot);
                Fired++;
            }
            PlayerEvents.OnShotWeapon(new PlayerShotWeaponEventArgs(gun.Owner, gun));
        }
        readonly Dictionary<uint, (Pickup Copy, ushort Original)> props = new();
        readonly Dictionary<ushort, (Dummy Actor, Item Copy)> carried = new();
        readonly Dictionary<ushort, (ItemType Type, ushort Live)> serials = new();
        readonly Dictionary<ushort, ushort> previousHeld = new(), useFlags = new();
        readonly Dictionary<NetworkIdentity, Visibility> hidden = new();
        readonly List<uint> retired = new();
        readonly List<ushort> removed = new();
        static readonly Dictionary<ItemPickupBase, byte> sequences = new();
        // All playback copies must be excluded from the primary track's AOI changes.
        static readonly HashSet<NetworkIdentity> copies = new();
        HashSet<uint> shared;
        public void Promote() => shared = null;

        readonly Dictionary<uint, Pickup> native = new();
        readonly HashSet<NetworkIdentity> used = new();
        readonly Dictionary<ItemType, List<Pickup>> candidates = new();
        public int NativeCount => native.Count;
        public int CopyCount => props.Count;

        readonly bool animation;
        public ItemStage(HashSet<uint> shared, bool animation)
        {
            this.shared = shared;
            this.animation = animation;
            if (animation) return;
            PlayerEvents.SearchingPickup += Searching;
            PlayerEvents.PickingUpItem += PickingUp;
        }

        // Do not dirty every native pickup's SyncVars just to lock it for filming.
        void Searching(PlayerSearchingPickupEventArgs args)
        {
            if (used.Contains(args.Pickup.NetworkIdentity)) args.IsAllowed = false;
        }

        void PickingUp(PlayerPickingUpItemEventArgs args)
        {
            if (used.Contains(args.Pickup.NetworkIdentity)) args.IsAllowed = false;
        }

        static bool Matches(Pickup p, GroundItem state, bool details)
        {
            if (p.IsDestroyed || !p.IsSpawned || p.IsInUse || p.Type != state.Type ||
                (p.Position - state.Position).sqrMagnitude > 0.0004f ||
                Mathf.Abs(Quaternion.Dot(p.Rotation, state.Rotation)) < .9998f ||
                p.Transform.localScale != state.Scale || p.Weight != state.Weight) return false;
            if (!details) return true;
            if (p is AmmoPickup ammo) return ammo.Ammo == state.Amount;
            if (p is RadioPickup radio)
                return radio.Battery == state.Battery && (int)radio.RangeLevel == (state.RadioState & 127) &&
                    radio.IsEnabled == ((state.RadioState & 128) != 0);
            return true;
        }

        void MatchOriginals(ItemFrame frame)
        {
            used.Clear();
            retired.Clear();
            foreach (var pair in native)
            {
                var p = pair.Value;
                if (!frame.Ground.TryGetValue(pair.Key, out var state) || p.IsDestroyed || Area?.Contains(p.Position) == false || !Matches(p, state, frame.Details) ||
                    p.NetworkIdentity.visible == Visibility.ForceHidden) retired.Add(pair.Key);
                else used.Add(p.NetworkIdentity);
            }
            foreach (uint id in retired) native.Remove(id);
            if (native.Count == frame.Ground.Count) return;

            foreach (var list in candidates.Values) list.Clear();
            foreach (var p in Pickup.List)
            {
                if (p.IsDestroyed || p.IsPrefab || !p.IsSpawned || Area?.Contains(p.Position) == false ||
                    p.Base is InventorySystem.Items.ThrowableProjectiles.ThrownProjectile) continue;
                var id = p.NetworkIdentity;
                if (copies.Contains(id) || used.Contains(id) ||
                    (id.visible == Visibility.ForceHidden && !hidden.ContainsKey(id))) continue;
                if (!candidates.TryGetValue(p.Type, out var list)) candidates[p.Type] = list = new List<Pickup>();
                list.Add(p);
            }
            foreach (var pair in frame.Ground)
            {
                if (native.ContainsKey(pair.Key) || !candidates.TryGetValue(pair.Value.Type, out var list)) continue;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    var p = list[i];
                    if (!Matches(p, pair.Value, frame.Details)) continue;
                    var id = p.NetworkIdentity;
                    list.RemoveAt(i);
                    native.Add(pair.Key, p);
                    used.Add(id);
                    if (hidden.TryGetValue(id, out var original))
                    {
                        id.visible = original;
                        NetworkServer.RebuildObservers(id, true);
                        hidden.Remove(id);
                    }
                    break;
                }
            }
        }

        internal static bool UseLivePhysics(PickupStandardPhysics __instance) =>
            sequences.Count == 0 || !sequences.ContainsKey(__instance.Pickup);

        // Leave the live inventory and pickup instances intact. Visibility is
        // restored through Mirror's normal AOI when the take stops.
        void HideOriginals()
        {
            foreach (var p in Pickup.List)
            {
                if (p.IsDestroyed || p.IsPrefab || !p.IsSpawned || Area?.Contains(p.Position) == false ||
                    p.Base is InventorySystem.Items.ThrowableProjectiles.ThrownProjectile) continue;
                var id = p.NetworkIdentity;
                if (used.Contains(id) || copies.Contains(id) || hidden.ContainsKey(id) || id.visible == Visibility.ForceHidden) continue;
                hidden.Add(id, id.visible);
                id.visible = Visibility.ForceHidden;
                foreach (var conn in id.observers.Values)
                {
                    conn.observing.Remove(id);
                    if (conn.isReady) conn.Send(new ObjectHideMessage { netId = id.netId });
                }
                id.observers.Clear();
            }
        }

        readonly List<(Interaction Kind, ushort Serial, ArraySegment<byte> Bytes)> pending = new();

        static readonly Action<AutomaticActionModule, int> LegacyShotSound =
            AccessTools.MethodDelegate<Action<AutomaticActionModule, int>>(
                AccessTools.Method(typeof(AutomaticActionModule), "PlayFire"));

        static readonly Action<AudioModule, int, MixerChannel, float, float> GunSound =
            AccessTools.MethodDelegate<Action<AudioModule, int, MixerChannel, float, float>>(
                AccessTools.Method(typeof(AudioModule), "ServerSendToNearbyPlayers"));

        public ReplayArea Area;
        bool legacyAudio;
        void Dispatch(Interaction kind, ushort serial, ArraySegment<byte> packet, RpcTrack track)
        {
            if (kind == Interaction.Sound)
            {
                using var r = NetworkReaderPool.Get(packet);
                byte slot = r.ReadByte();
                if (!carried.TryGetValue(serial, out var held) || held.Copy.IsDestroyed ||
                    !(held.Copy.Base is Gun gun) || slot >= gun.AllSubcomponents.Length ||
                    !(gun.AllSubcomponents[slot] is AudioModule audio))
                {
                    track.Played(kind, false);
                    return;
                }
                // Invoke the stock distance and visibility checks on the mapped
                // firearm. Do not rebroadcast a specific listener's private RPC.
                GunSound(audio, r.ReadByte(), MixerChannel.Weapons, r.ReadFloat(), r.ReadFloat());
                track.Mapping(serial, held.Copy.Serial, "GunSound", true);
                track.Played(kind, true);
                return;
            }
            if (kind == Interaction.Shot)
            {
                bool sent = Broadcast(packet, track, true);
                track.Played(kind, sent);
                if (sent && FireEnabled) Fire(serial, packet);
                // ITM6 has the chamber count but no sound clip. The vanilla
                // presentation method selects the clip without firing a shot.
                if (sent && legacyAudio && packet.Count == 9 &&
                    carried.TryGetValue(serial, out var old) && !old.Copy.IsDestroyed && old.Copy.Base is Gun weapon &&
                    packet.Array[packet.Offset + 6] < weapon.AllSubcomponents.Length &&
                    weapon.AllSubcomponents[packet.Array[packet.Offset + 6]] is AutomaticActionModule module)
                {
                    LegacyShotSound(module, packet.Array[packet.Offset + 8]);
                    track.Played(Interaction.Sound, true);
                }
                return;
            }
            if (!carried.TryGetValue(serial, out var entry) || entry.Copy.IsDestroyed ||
                !(entry.Copy.Base is InventorySystem.Items.Usables.UsableItem))
            {
                track.Played(kind, false);
                return;
            }
            ushort live = entry.Copy.Serial;
            track.Mapping(serial, live, "ItemUse", true);
            Director.Events?.Use(kind, live);
            // Completion has no stock status packet. Effects and consumption
            // come from the snapshot. Do not interrupt the animation with Cancel.
            bool start = kind == Interaction.Start;
            if (kind != Interaction.Completed)
                NetworkServer.SendToReady(new StatusMessage(start ? StatusMessage.StatusType.Start : StatusMessage.StatusType.Cancel, live));
            useFlags.TryGetValue(serial, out ushort flags);
            useFlags[serial] = (ushort)((flags & ~1) | (start ? 1 : 0));
            track.Played(kind, true);
        }

        void PrepareInteractions(ItemFrame frame, RpcTrack track)
        {
            using var reader = NetworkReaderPool.Get(frame.Interactions);
            while (reader.Remaining != 0)
            {
                var kind = (Interaction)reader.ReadByte();
                if (kind > Interaction.Sound) throw new System.IO.InvalidDataException("Invalid item interaction");
                var packet = kind == Interaction.Shot ? reader.ReadArraySegmentAndSize() : default;
                if (kind == Interaction.Shot && packet.Count < 8) throw new System.IO.InvalidDataException("Invalid shot");
                ushort serial = kind == Interaction.Shot ? BitConverter.ToUInt16(packet.Array, packet.Offset + 2) : reader.ReadUShort();
                if (kind == Interaction.Sound) packet = reader.ReadBytesSegment(10);
                // Dispatch events on consumed or holstered items before their
                // old IDs disappear. New items must first be equipped below.
                if (carried.TryGetValue(serial, out var old) && !old.Actor.IsDestroyed && !old.Copy.IsDestroyed &&
                    (!frame.Inventory.ContainsKey(serial) || old.Actor.Inventory.CurItem.SerialNumber == old.Copy.Serial))
                    Dispatch(kind, serial, packet, track);
                else pending.Add((kind, serial, packet));
            }
        }

        readonly HashSet<ItemBase> mappedItems = new();

        // Waves, RA commands and other plugins can equip our dummies. These
        // items have no recorded serial and must not consume the eight slots
        // needed by the next loadout or leak into a concurrent recording.
        void ReconcileCastInventory(Dictionary<uint, Dummy> actors)
        {
            mappedItems.Clear();
            foreach (var entry in carried.Values) mappedItems.Add(entry.Copy.Base);
            foreach (var actor in actors.Values)
            {
                if (actor.IsDestroyed || !actor.IsDummy) continue;
                var inventory = actor.Inventory;
                removed.Clear();
                foreach (var pair in inventory.UserInventory.Items)
                    if (!mappedItems.Contains(pair.Value)) removed.Add(pair.Key);
                foreach (var serial in removed) inventory.ServerRemoveItem(serial, null);
            }
            mappedItems.Clear();
        }

        readonly Dictionary<ushort, Pickup> pickupSources = new();
        public static bool Available(Pickup p) => p != null && !p.IsDestroyed && !p.IsPrefab && p.IsSpawned &&
            !p.IsLocked && !p.IsInUse && !copies.Contains(p.NetworkIdentity) &&
            p.NetworkIdentity.visible != Visibility.ForceHidden && !(p.Base is InventorySystem.Items.ThrowableProjectiles.ThrownProjectile);

        public bool UsePickup(ushort serial, Pickup source)
        {
            if (!Available(source)) return false;
            pickupSources[serial] = source;
            return true;
        }

        public void Apply(ItemFrame frame, Dictionary<uint, Dummy> actors, IdentityMap map, RpcTrack track, bool emit)
        {
            if (!frame.Enabled) return;
            map.Items = this;
            if (shared == null)
            {
                MatchOriginals(frame);
                if (Area != null)
                {
                    foreach (var pair in hidden.ToArray())
                        if (pair.Key != null && !Area.Contains(pair.Key.transform.position))
                        {
                            pair.Key.visible = pair.Value;
                            NetworkServer.RebuildObservers(pair.Key, true);
                            hidden.Remove(pair.Key);
                        }
                }
                HideOriginals();
            }
            legacyAudio = frame.Scene.Count == 0;
            pending.Clear();
            Shots.Read(emit && (FireEnabled || Shots.Visible) ? frame.Damage : default, actors, Area);
            if (emit && frame.Interactions.Count != 0) PrepareInteractions(frame, track);
            previousHeld.Clear();
            foreach (var pair in carried)
                if (serials.TryGetValue(pair.Key, out var prior)) previousHeld[pair.Key] = prior.Live;
            serials.Clear();
            removed.Clear();
            foreach (var pair in carried)
            {
                var (actor, item) = pair.Value;
                if (!frame.Inventory.TryGetValue(pair.Key, out var wanted) ||
                    !actors.TryGetValue(wanted.Owner, out var owner) || owner != actor ||
                    actor.IsDestroyed || item.IsDestroyed || item.Type != wanted.Type ||
                    !actor.Inventory.UserInventory.Items.TryGetValue(item.Serial, out var actual) || actual != item.Base)
                    removed.Add(pair.Key);
            }
            foreach (var key in removed) RemoveItem(key);
            ReconcileCastInventory(actors);
            retired.Clear();
            foreach (var pair in props)
            {
                var (copy, serial) = pair.Value;
                if (native.ContainsKey(pair.Key) || !frame.Ground.TryGetValue(pair.Key, out var state) || serial != state.Serial ||
                    copy.IsDestroyed || copy.Type != state.Type || copy.Transform.localScale != state.Scale)
                    retired.Add(pair.Key);
            }
            foreach (uint id in retired) RemoveProp(id);

            foreach (var pair in frame.Inventory)
            {
                if (!actors.TryGetValue(pair.Value.Owner, out var owner) || owner.IsDestroyed) continue;
                if (!carried.TryGetValue(pair.Key, out var entry))
                {
                    Item added;
                    var previous = AddingFor;
                    AddingFor = owner.ReferenceHub;
                    try
                    {
                        // Use the live pickup as the stock OnAdded source but allocate a
                        // fresh serial. The map's original remains available to players.
                        added = pickupSources.TryGetValue(pair.Key, out var source) && !source.IsDestroyed &&
                            source.Type == pair.Value.Type
                            ? Item.Get(owner.Inventory.ServerAddItem(source.Type, ItemAddReason.PickedUp, 0, source.Base))
                            : owner.AddItem(pair.Value.Type);
                    }
                    finally { AddingFor = previous; }
                    if (added == null || added.IsDestroyed) continue;
                    carried[pair.Key] = entry = (owner, added);
                }
                serials[pair.Key] = (entry.Copy.Type, entry.Copy.Serial);
            }
            pickupSources.Clear();
            foreach (var pair in actors)
            {
                var actor = pair.Value;
                if (actor.IsDestroyed) continue;
                frame.Held.TryGetValue(pair.Key, out ushort selected);
                var held = carried.TryGetValue(selected, out var item) && item.Actor == actor ? item.Copy : null;
                if (actor.Inventory.CurItem.SerialNumber != (held?.Serial ?? 0)) actor.CurrentItem = held;
            }
            foreach (var action in pending) Dispatch(action.Kind, action.Serial, action.Bytes, track);
            // Equipping a light changes its default on/off state, so apply
            // recorded item state after selection, also on a paused seek.
            if (frame.Details)
            {
                foreach (var pair in carried)
                {
                    ushort status = frame.Inventory[pair.Key].Status;
                    if (frame.HasPlayers && pair.Value.Copy.Base is InventorySystem.Items.Usables.UsableItem usable)
                    {
                        useFlags.TryGetValue(pair.Key, out ushort old);
                        ushort live = pair.Value.Copy.Serial;
                        if (((status ^ old) & 1) != 0)
                            NetworkServer.SendToReady(new StatusMessage((status & 1) != 0 ?
                                StatusMessage.StatusType.Start : StatusMessage.StatusType.Cancel, live));
                        if (usable is InventorySystem.Items.Usables.Scp1344.Scp1344Item && status >> 8 != old >> 8)
                            NetworkServer.SendToReady(new Scp1344StatusMessage(live, (Scp1344Status)(status >> 8)));
                        useFlags[pair.Key] = status;
                    }
                    if (pair.Value.Copy is LightItem light && light.IsEmitting != (status != 0))
                        light.IsEmitting = status != 0;
                    if (pair.Value.Copy is RadioItem radio)
                    {
                        byte battery = (byte)status;
                        var range = (RadioMessages.RadioRangeLevel)((status >> 8) - 1);
                        if (radio.BatteryPercent != battery) radio.BatteryPercent = battery;
                        if (radio.RangeLevel == range) continue;
                        if (range == RadioMessages.RadioRangeLevel.RadioDisabled)
                            radio.Base.ServerProcessCmd(RadioMessages.RadioCommand.Disable);
                        else if (radio.RangeLevel == RadioMessages.RadioRangeLevel.RadioDisabled)
                            radio.Base.ServerProcessCmd(RadioMessages.RadioCommand.Enable);
                        else radio.Base.ServerProcessCmd(RadioMessages.RadioCommand.ChangeRange);
                    }
                }
            }
            foreach (var pair in frame.Ground)
            {
                if (shared?.Contains(pair.Key) == true) continue;
                var state = pair.Value;
                if (native.TryGetValue(pair.Key, out var live))
                {
                    map.Bind(pair.Key, live.NetworkIdentity);
                    serials[state.Serial] = (state.Type, live.Serial);
                    continue;
                }
                bool create = !props.TryGetValue(pair.Key, out var entry);
                Pickup copy = entry.Copy;
                if (create)
                {
                    if (!InventoryItemLoader.AvailableItems.TryGetValue(state.Type, out var model) ||
                        model.PickupDropModel == null) continue;
                    copy = Pickup.Create(state.Type, state.Position, state.Rotation, state.Scale, false);
                    if (copy == null) continue;
                    props.Add(pair.Key, (copy, state.Serial));
                    copies.Add(copy.NetworkIdentity);
                    copy.IsLocked = true;
                    if (copy.Rigidbody != null)
                    {
                        copy.Rigidbody.isKinematic = true;
                        copy.Rigidbody.detectCollisions = false;
                    }
                }
                if (create || copy.Position != state.Position || copy.Rotation != state.Rotation)
                    Place(copy, state);
                if (copy.Weight != state.Weight) copy.Weight = state.Weight;
                if (frame.Details)
                {
                    if (copy is AmmoPickup stack && stack.Ammo != state.Amount) stack.Ammo = state.Amount;
                    if (copy is RadioPickup radio)
                    {
                        var range = (RadioMessages.RadioRangeLevel)(state.RadioState & 127);
                        bool enabled = (state.RadioState & 128) != 0;
                        if (radio.RangeLevel != range) radio.RangeLevel = range;
                        if (radio.IsEnabled != enabled) radio.IsEnabled = enabled;
                        if (radio.Battery != state.Battery) radio.Battery = state.Battery;
                    }
                }
                if (create) copy.Spawn();
                map.Bind(pair.Key, copy.NetworkIdentity);
                serials[state.Serial] = (state.Type, copy.Serial);
            }
        }

        static void Place(Pickup copy, GroundItem state)
        {
            copy.Position = state.Position;
            copy.Rotation = state.Rotation;
            if (copy.PickupStandardPhysics == null) return;

            // A freeze packet contains the current waypoint-relative pose and no
            // velocity. Use a new per-copy order clock, including after seeks.
            sequences.TryGetValue(copy.Base, out byte sequence);
            sequences[copy.Base] = unchecked((byte)(sequence + 1));
            var relative = new RelativePosition(state.Position);
            using var w = NetworkWriterPool.Get();
            w.WriteByte(sequence);
            w.WriteRelativePosition(relative);
            w.WriteLowPrecisionQuaternion(new LowPrecisionQuaternion(
                WaypointBase.GetRelativeRotation(relative.WaypointId, state.Rotation)));
            var sync = copy.Base.PhysicsModuleSyncData;
            sync.Clear();
            foreach (var b in w.ToArraySegment()) sync.Add(b);
        }

        readonly Dictionary<ushort, ushort> projectiles = new();

        public ushort ProjectileSerial(ushort recorded)
        {
            if (recorded == 0) return 0;
            if (!projectiles.TryGetValue(recorded, out var live))
            {
                if (!TryThrowSerial(recorded, out live))
                    live = InventorySystem.Items.Identifiers.ItemSerialGenerator.GenerateNext();
                projectiles.Add(recorded, live);
            }
            return live;
        }

        public bool TryThrowSerial(ushort recorded, out ushort live)
        {
            if (previousHeld.TryGetValue(recorded, out live)) return true;
            if (!serials.TryGetValue(recorded, out var mapped)) return projectiles.TryGetValue(recorded, out live);
            live = mapped.Live;
            return true;
        }

        public bool TryMapSerial(ushort recorded, ItemType type, out ushort live)
        {
            if (serials.TryGetValue(recorded, out var item) && item.Type == type)
            {
                live = item.Live;
                return true;
            }
            live = 0;
            return false;
        }

        // AutosyncMessage uses a shared static payload buffer. Work from the
        // captured wire bytes and replace only its documented serial field.
        public bool Broadcast(ArraySegment<byte> data, RpcTrack track, bool shot = false)
        {
            using var r = NetworkReaderPool.Get(data);
            if (r.Remaining < 6 || r.ReadUShort() != NetworkMessages.GetId<AutosyncMessage>()) return false;
            ushort serial = r.ReadUShort();
            if (!serials.TryGetValue(serial, out var mapped) || (byte)mapped.Type != r.ReadByte())
            {
                return false;
            }
            track.Mapping(serial, mapped.Live, shot ? "Shot" : "Autosync", true);
            using var w = NetworkWriterPool.Get();
            w.WriteUShort(NetworkMessages.GetId<AutosyncMessage>());
            w.WriteUShort(mapped.Live);
            // MagazineModule.ServerResyncData embeds the serial a second
            // time in the payload. Its client ignores the envelope serial.
            if (data.Count == 13 && data.Array[data.Offset + 5] == 7 &&
                BitConverter.ToUInt16(data.Array, data.Offset + 7) == serial &&
                InventoryItemLoader.TryGetItem<Gun>(mapped.Type, out var model) &&
                model.AllSubcomponents is { } parts && data.Array[data.Offset + 6] < parts.Length &&
                parts[data.Array[data.Offset + 6]] is MagazineModule)
            {
                w.WriteBytes(data.Array, data.Offset + 4, 3);
                w.WriteUShort(mapped.Live);
                w.WriteBytes(data.Array, data.Offset + 9, 4);
            }
            else w.WriteBytes(data.Array, data.Offset + 4, data.Count - 4);
            var segment = w.ToArraySegment();
            Director.Events?.RecordItem(segment, shot);
            foreach (var conn in NetworkServer.connections.Values)
                if (conn.isReady && conn.isAuthenticated && conn.connectionId > 0) conn.Send(segment);
            return true;
        }

        void RemoveItem(ushort serial)
        {
            var (actor, item) = carried[serial];
            carried.Remove(serial);
            useFlags.Remove(serial);
            if (!actor.IsDestroyed && !item.IsDestroyed &&
                actor.Inventory.UserInventory.Items.TryGetValue(item.Serial, out var actual) && actual == item.Base)
                actor.RemoveItem(item);
        }

        void RemoveProp(uint id)
        {
            var copy = props[id].Copy;
            props.Remove(id);
            sequences.Remove(copy.Base);
            if (!copy.IsDestroyed)
            {
                copies.Remove(copy.NetworkIdentity);
                copy.Destroy();
            }
        }

        public void Release(Dummy actor)
        {
            removed.Clear();
            foreach (var pair in carried)
                if (pair.Value.Actor == actor) removed.Add(pair.Key);
            foreach (var serial in removed) RemoveItem(serial);
        }

        public void Dispose()
        {
            if (!animation)
            {
                PlayerEvents.SearchingPickup -= Searching;
                PlayerEvents.PickingUpItem -= PickingUp;
            }
            foreach (var key in new List<ushort>(carried.Keys))
                try { RemoveItem(key); } catch (Exception e) { Logger.Error(e.ToString()); }
            foreach (var id in new List<uint>(props.Keys))
                try { RemoveProp(id); } catch (Exception e) { Logger.Error(e.ToString()); }
            copies.RemoveWhere(id => id == null);
            foreach (var pair in hidden)
            {
                if (pair.Key == null || pair.Key.netId == 0) continue;
                try
                {
                    pair.Key.visible = pair.Value;
                    NetworkServer.RebuildObservers(pair.Key, true);
                }
                catch (Exception e) { Logger.Error(e.ToString()); }
            }
        }
    }
}
