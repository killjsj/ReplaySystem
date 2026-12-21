using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using InventorySystem.Items;
using Mirror;
using Utils.Networking;

namespace ReplaySystem
{
    // Record the positions at which the real serializers write references. This
    // also works for references inside a generated struct, array or list without
    // invoking a client reader, or guessing which integers might be IDs.
    internal sealed class RpcReferences
    {
        enum Kind : byte { Identity = 1, Behaviour, Player, Item, Pickup, Clock }
        readonly ConditionalWeakTable<NetworkWriter, List<(int Offset, Kind Type)>> marks = new();

        internal static void Reset(NetworkWriter __instance)
        {
            var track = Director.Events;
            if (track != null && track.References.marks.TryGetValue(__instance, out var list)) list.Clear();
        }

        internal static void Cooldown(NetworkWriter __0)
        {
            if (Director.Events == null) return;
            Mark(__0, Kind.Clock);
            Director.Events.References.marks.GetOrCreateValue(__0).Add((__0.Position + 8, Kind.Clock));
        }

        public byte[] EncodeBody(NetworkWriter source)
        {
            // WriteRagdollData ends with double CreationTime, ushort Serial and OwnerHub.
            var fields = marks.GetOrCreateValue(source);
            int owner = fields.FindLastIndex(f => f.Type == Kind.Player);
            if (owner < 0) throw new InvalidDataException("Missing ragdoll owner field");
            fields.Insert(owner, (fields[owner].Offset - 10, Kind.Clock));
            using var output = NetworkWriterPool.Get();
            if (!Encode(source, output)) throw new InvalidDataException("Unknown ragdoll reference");
            return output.ToArray();
        }

        internal static void Identity(NetworkWriter __0) => Mark(__0, Kind.Identity);
        internal static void Behaviour(NetworkWriter __0) => Mark(__0, Kind.Behaviour);
        internal static void Player(NetworkWriter __0) => Mark(__0, Kind.Player);
        internal static void Item(NetworkWriter __0) => Mark(__0, Kind.Item);
        internal static void Pickup(NetworkWriter __0) => Mark(__0, Kind.Pickup);

        static void Mark(NetworkWriter writer, Kind type)
        {
            var track = Director.Events;
            if (track == null) return;
            var list = track.References.marks.GetOrCreateValue(writer);
            // WriteGameObject and WriteReferenceHub delegate to another
            // instrumented writer at the same position.
            while (list.Count > 0 && list[list.Count - 1].Offset >= writer.Position)
                list.RemoveAt(list.Count - 1);
            list.Add((writer.Position, type));
        }

        public bool HasReferences(NetworkWriter writer, string signature)
        {
            // These two vanilla calls have known layouts even if an older
            // Mono JIT already inlined the writer before plugin loading.
            if (signature == "System.Void AdminToys.AdminToyBase::RpcChangeParent(System.UInt32)")
                MarkAtStart(writer, Kind.Identity);
            else if (signature.EndsWith("::RpcDeployPlayerDummy(ReferenceHub,System.Byte,System.Byte)", StringComparison.Ordinal))
                MarkAtStart(writer, Kind.Player);
            return marks.TryGetValue(writer, out var list) && list.Count > 0;
        }

        void MarkAtStart(NetworkWriter writer, Kind type)
        {
            var list = marks.GetOrCreateValue(writer);
            list.Clear();
            list.Add((0, type));
        }

        static void Copy(NetworkReader r, NetworkWriter w, int count)
        {
            if (count == 0) return;
            if (count < 0 || count > r.Remaining) throw new InvalidDataException("Invalid RPC field boundary");
            var segment = r.ReadBytesSegment(count);
            w.WriteBytes(segment.Array, segment.Offset, segment.Count);
        }

        // Encoded only in the take. The outer record remains length-delimited
        // so a failed reference never consumes any part of the next event.
        public bool Encode(NetworkWriter source, NetworkWriter output)
        {
            var list = marks.GetOrCreateValue(source);
            using var r = NetworkReaderPool.Get(source.ToArraySegment());
            output.WriteUShort(checked((ushort)list.Count));
            foreach (var (offset, type) in list)
            {
                int gap = offset - r.Position;
                output.WriteInt(gap);
                Copy(r, output, gap);
                output.WriteByte((byte)type);
                if (type == Kind.Clock) { Copy(r, output, 8); continue; }
                if (type == Kind.Item || type == Kind.Pickup)
                {
                    // Retain the type and (for PickupSyncInfo) the trailing
                    // weight/flags exactly as written by the game.
                    Copy(r, output, type == Kind.Item ? 4 : 1);
                    output.WriteUShort(r.ReadUShort());
                    continue;
                }
                NetworkIdentity id = null;
                if (type == Kind.Player)
                {
                    int player = r.ReadRecyclablePlayerId().Value;
                    if (player != 0)
                    {
                        if (!ReferenceHub.TryGetHub(player, out var hub)) return false;
                        id = hub.netIdentity;
                    }
                }
                else
                {
                    uint value = r.ReadUInt();
                    if (value != 0 && (!NetworkServer.spawned.TryGetValue(value, out id) || id == null)) return false;
                }
                if (id == null) { default(ObjectKey).Write(output); continue; }
                new ObjectKey(id).Write(output);
                if (type == Kind.Behaviour)
                {
                    int index = r.ReadByte();
                    if (index >= id.NetworkBehaviours.Length || id.NetworkBehaviours[index] == null) return false;
                    new BehaviourKey(id.NetworkBehaviours[index]).Write(output);
                }
            }
            Copy(r, output, r.Remaining);
            return true;
        }

        public static bool Rewrite(ArraySegment<byte> data, NetworkWriter output, IdentityMap map,
            ItemStage items, out int mapped, bool allowMissingPlayer = false, RpcTrack log = null)
        {
            mapped = 0;
            using var r = NetworkReaderPool.Get(data);
            int count = r.ReadUShort();
            for (int i = 0; i < count; i++)
            {
                Copy(r, output, r.ReadInt());
                Kind type = (Kind)r.ReadByte();
                if (type == Kind.Clock)
                {
                    Mark(output, Kind.Clock);
                    double stamp = r.ReadDouble();
                    output.WriteDouble(stamp == 0 ? 0 : NetworkTime.time + (stamp - map.Time) / map.Speed);
                    continue;
                }
                if (type == Kind.Item || type == Kind.Pickup)
                {
                    Mark(output, type);
                    ItemType item;
                    if (type == Kind.Item) { item = (ItemType)r.ReadInt(); output.WriteInt((int)item); }
                    else { item = (ItemType)r.ReadSByte(); output.WriteSByte((sbyte)item); }
                    ushort serial = r.ReadUShort();
                    if (serial == 0) { output.WriteUShort(0); continue; }
                    if (items == null || !items.TryMapSerial(serial, item, out ushort replacement))
                    {
                        return false;
                    }
                    log?.Mapping(serial, replacement, "Argument", true);
                    output.WriteUShort(replacement);
                    mapped++;
                    continue;
                }
                if (type < Kind.Identity || type > Kind.Player) throw new InvalidDataException("Unknown RPC reference");
                var key = new ObjectKey(r);
                Mark(output, type);
                if (key.Recorded == 0)
                {
                    if (type == Kind.Player) output.WriteReferenceHub(null);
                    else output.WriteUInt(0);
                    continue;
                }
                var live = map.Resolve(key);
                if (type == Kind.Player)
                {
                    if (live == null || !live.TryGetComponent<ReferenceHub>(out var hub))
                    {
                        if (!allowMissingPlayer) return false;
                        output.WriteReferenceHub(null);
                        continue;
                    }
                    log?.Mapping(key.Recorded, live.netId, "Player");
                    output.WriteReferenceHub(hub);
                }
                else
                {
                    uint netId = live == null ? map.Remap(key.Recorded) : live.netId;
                    log?.Mapping(key.Recorded, netId, "Argument");
                    if (netId == 0) return false;
                    output.WriteUInt(netId);
                    if (type == Kind.Behaviour)
                    {
                        if (live == null && map.Virtual(key.Recorded, out var obj)) live = obj.Model;
                        if (live == null || new BehaviourKey(r).Resolve(live, out byte index) == null) return false;
                        output.WriteByte(index);
                    }
                }
                mapped++;
            }
            Copy(r, output, r.Remaining);
            return true;
        }
    }
}
