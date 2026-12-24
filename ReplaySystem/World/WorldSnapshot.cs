using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using Mirror;
using UnityEngine;
using InventorySystem.Items.Pickups;
using InventorySystem.Items.ThrowableProjectiles;

namespace ReplaySystem
{
    // The two encodings are Mirror's initial and incremental OnDeserialize formats.
    // No server-side OnDeserialize calls or client-side replay types are needed.
    internal sealed class ComponentSnapshot
    {
        public byte Index;
        public bool PlayerTimes, Ragdoll;
        public int ProjectileSerial = -1, ProjectileDelta;
        public bool Timed;
        public byte[] Initial, Update;
        public int ParentOffset = -1;
        static readonly AccessTools.FieldRef<NetworkBehaviour, ulong> Vars =
            AccessTools.FieldRefAccess<NetworkBehaviour, ulong>("<syncVarDirtyBits>k__BackingField");
        static readonly AccessTools.FieldRef<NetworkBehaviour, ulong> Objects =
            AccessTools.FieldRefAccess<NetworkBehaviour, ulong>("syncObjectDirtyBits");
        static readonly AccessTools.FieldRef<NetworkBehaviour, List<SyncObject>> Collections =
            AccessTools.FieldRefAccess<NetworkBehaviour, List<SyncObject>>("syncObjects");

        public static bool Dirty(NetworkBehaviour b) => Vars(b) != 0 || Objects(b) != 0;

        // A saved collection must work after a backward seek too. Emit Mirror's
        // CLEAR followed by ADDs, independent of the live changes queue.
        delegate void WriteCollection(NetworkWriter writer, SyncObject obj);
        static readonly Dictionary<Type, WriteCollection> codecs = new();

        static void Sequence<T>(NetworkWriter w, SyncObject obj)
        {
            var entries = (ICollection<T>)obj;
            w.WriteUInt((uint)entries.Count + 1);
            w.WriteByte(1);
            foreach (var item in entries) { w.WriteByte(0); w.Write(item); }
        }

        static void DictionaryEntries<K,V>(NetworkWriter w, SyncObject obj)
        {
            var entries = (IDictionary<K,V>)obj;
            w.WriteUInt((uint)entries.Count + 1);
            w.WriteByte(1);
            foreach (var pair in entries) { w.WriteByte(0); w.Write(pair.Key); w.Write(pair.Value); }
        }

        static WriteCollection Codec(Type type)
        {
            if (codecs.TryGetValue(type, out var fn)) return fn;
            for (var t = type; t != null; t = t.BaseType)
            {
                if (!t.IsGenericType) continue;
                var generic = t.GetGenericTypeDefinition();
                var name = generic == typeof(SyncIDictionary<,>) ? nameof(DictionaryEntries) :
                    generic == typeof(SyncList<>) || generic == typeof(SyncSet<>) ? nameof(Sequence) : null;
                if (name == null) continue;
                var method = AccessTools.Method(typeof(ComponentSnapshot), name).MakeGenericMethod(t.GetGenericArguments());
                return codecs[type] = (WriteCollection)Delegate.CreateDelegate(typeof(WriteCollection), method);
            }
            return codecs[type] = null;
        }

        public static ComponentSnapshot Capture(NetworkBehaviour behaviour)
        {
            var part = new ComponentSnapshot { PlayerTimes = behaviour is AdminToys.InvisibleInteractableToy };
            using var full = NetworkWriterPool.Get();
            behaviour.OnSerialize(full, true);
            part.Initial = full.ToArray();
            if (behaviour is AdminToys.AdminToyBase)
                part.ParentOffset = part.Initial.Length - 4 -
                    (behaviour is AdminToys.Scp079CameraToy ? 2 : behaviour is AdminToys.WaypointToy ? 1 : 0);

            using var delta = NetworkWriterPool.Get();
            var objects = Collections(behaviour);
            if (objects.Count > 64) throw new InvalidDataException("Too many SyncObjects");
            delta.WriteULong(objects.Count == 64 ? ulong.MaxValue : (1UL << objects.Count) - 1);
            using var scratch = NetworkWriterPool.Get();
            foreach (var obj in objects)
            {
                var write = Codec(obj.GetType());
                if (write == null) return part; // Custom collection requires an initial payload.
                obj.OnSerializeAll(scratch);
                // No pending server operations will follow this virtual spawn.
                Array.Clear(part.Initial, scratch.Position - 4, 4);
                write(delta, obj);
            }
            if (behaviour is ThrownProjectile)
            {
                // PickupSyncInfo follows the physics SyncList. The delta has an
                // additional dirty mask before the type byte and serial.
                part.ProjectileSerial = scratch.Position + 1;
                part.ProjectileDelta = delta.Position + 8 + 1;
                part.Timed = behaviour is TimeGrenade;
            }
            scratch.Position = 0;
            ulong vars = Vars(behaviour), bits = Objects(behaviour);
            try
            {
                Vars(behaviour) = ulong.MaxValue;
                Objects(behaviour) = 0;
                behaviour.OnSerialize(scratch, false);
            }
            finally
            {
                Vars(behaviour) = vars;
                Objects(behaviour) = bits;
            }
            if (behaviour is PlayerRoles.Ragdolls.BasicRagdoll && Director.Events != null)
            {
                if (objects.Count != 0) throw new InvalidDataException("Unsupported ragdoll collections");
                part.Ragdoll = true;
                part.Initial = Director.Events.References.EncodeBody(full);
                part.Update = Director.Events.References.EncodeBody(scratch);
                return part;
            }
            var raw = scratch.ToArraySegment();
            if (raw.Count >= 8)
            {
                // Replace the empty SyncObject mask, retaining the generated SyncVar layout.
                delta.WriteBytes(raw.Array, raw.Offset + 8, raw.Count - 8);
                part.Update = delta.ToArray();
            }
            return part;
        }

        // InvisibleInteractableToy keys its first collection by the player's
        // netId. Translate only this documented key, never arbitrary uint fields.
        int WriteTimes(NetworkWriter w, byte[] bytes, bool initial, IdentityMap map)
        {
            using var r = NetworkReaderPool.Get(new ArraySegment<byte>(bytes));
            if (!initial) w.WriteULong(r.ReadULong());
            uint n = r.ReadUInt();
            int offset = w.Position;
            w.WriteUInt(0);
            uint kept = 0;
            if (!initial)
            {
                if (n == 0 || r.ReadByte() != 1) throw new InvalidDataException("Expected dictionary reset");
                w.WriteByte(1);
                kept++;
                n--;
            }
            for (uint i = 0; i < n; i++)
            {
                if (!initial && r.ReadByte() != 0) throw new InvalidDataException("Expected dictionary entry");
                uint player = map.Remap(r.ReadUInt());
                float value = r.ReadFloat();
                if (player == 0) continue;
                if (!initial) w.WriteByte(0);
                w.WriteUInt(player);
                w.WriteFloat(value);
                kept++;
            }
            int end = w.Position;
            w.Position = offset;
            w.WriteUInt(kept);
            w.Position = end;
            return r.Position;
        }

        public void WritePayload(NetworkWriter w, bool initial, IdentityMap map, byte? controller = null)
        {
            byte[] bytes = initial ? Initial : Update;
            int start = w.Position;
            w.WriteByte(0);
            if (Ragdoll)
            {
                if (!RpcReferences.Rewrite(new ArraySegment<byte>(bytes), w, map, null, out _, true))
                    throw new InvalidDataException("Invalid ragdoll reference");
                bytes = Array.Empty<byte>();
            }
            int offset = PlayerTimes ? WriteTimes(w, bytes, initial, map) : 0;
            if (controller.HasValue)
            {
                // SpeakerToy writes the same 14 bytes of audio settings in a full
                // delta and an initial spawn. Only the spawn appends the parent id.
                int field = (initial ? ParentOffset : bytes.Length) - 14;
                if (field < 0) throw new InvalidDataException("Invalid speaker payload");
                w.WriteBytes(bytes, 0, field);
                w.WriteByte(controller.Value);
                offset = field + 1;
            }
            if (ProjectileSerial >= 0)
            {
                int field = initial ? ProjectileSerial : ProjectileDelta;
                w.WriteBytes(bytes, 0, field);
                w.WriteUShort(map.Items.ProjectileSerial(BitConverter.ToUInt16(bytes, field)));
                offset = field + 2;
                if (Timed)
                {
                    // Weight and flags, then TimeGrenade's optional dirty mask.
                    int clock = offset + 5 + (initial ? 0 : 8);
                    w.WriteBytes(bytes, offset, clock - offset);
                    double target = BitConverter.ToDouble(bytes, clock);
                    w.WriteDouble(target == 0 ? 0 : NetworkTime.time + (target - map.Time) / map.Speed);
                    offset = clock + 8;
                }
            }
            else if (initial && ParentOffset >= 0)
            {
                w.WriteBytes(bytes, offset, ParentOffset - offset);
                w.WriteUInt(map.Remap(BitConverter.ToUInt32(bytes, ParentOffset)));
                offset = ParentOffset + 4;
            }
            w.WriteBytes(bytes, offset, bytes.Length - offset);
            int end = w.Position;
            w.Position = start;
            w.WriteByte(unchecked((byte)(end - start - 1)));
            w.Position = end;
        }

        // A new child can outlive the decision to omit its recorded parent.
        // Rewrite only the base toy pose, keeping the cached recording immutable.
        public ComponentSnapshot WithoutParent(WorldSnapshot world, bool text)
        {
            int full = 0, delta = 16; // SyncObject and SyncVar masks
            if (text || PlayerTimes)
            {
                // TextToy.Arguments or InvisibleInteractableToy's player dictionary
                // precedes the base pose. Delta adds CLEAR and one ADD per entry.
                using var r = NetworkReaderPool.Get(new ArraySegment<byte>(Initial));
                int count = checked((int)r.ReadUInt());
                if (text)
                    for (int i = 0; i < count; i++) r.ReadString();
                else r.ReadBytesSegment(checked(count * 8));
                full = r.Position + 4; // pending change count
                delta += r.Position + 1 + count;
            }
            using var pose = NetworkWriterPool.Get();
            pose.WriteVector3(world.Position);
            pose.WriteQuaternion(world.Rotation);
            pose.WriteVector3(world.Scale);
            var bytes = pose.ToArraySegment();
            var copy = (ComponentSnapshot)MemberwiseClone();
            copy.Initial = (byte[])Initial.Clone();
            Buffer.BlockCopy(bytes.Array, bytes.Offset, copy.Initial, full, bytes.Count);
            Array.Clear(copy.Initial, ParentOffset, 4);
            if (Update != null)
            {
                copy.Update = (byte[])Update.Clone();
                Buffer.BlockCopy(bytes.Array, bytes.Offset, copy.Update, delta, bytes.Count);
            }
            return copy;
        }

        public static bool Equal(byte[] left, byte[] right)
        {
            if (left == right) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++) if (left[i] != right[i]) return false;
            return true;
        }
    }

    internal sealed class WorldSnapshot
    {
        internal static bool IsToy(NetworkIdentity id) => id.TryGetComponent<AdminToys.AdminToyBase>(out _) ||
            id.TryGetComponent<AdminToys.SpawnableCullingParent>(out _);

        public bool Hidden;
        public ObjectKey Key;
        public uint Asset, Layout;
        public ulong Scene;
        public Vector3 Position, Scale, WorldPosition;
        public Quaternion Rotation;
        public ComponentSnapshot[] Parts;

        public uint ToyParent
        {
            get
            {
                foreach (var part in Parts)
                    if (part.ParentOffset >= 0) return BitConverter.ToUInt32(part.Initial, part.ParentOffset);
                return 0;
            }
        }

        public WorldSnapshot WithoutParent(Dictionary<uint, WorldSnapshot> objects, bool text, WorldSnapshot cached)
        {
            var rotation = Rotation;
            var scale = Scale;
            uint parent = ToyParent;
            // The world position is stored verbatim. Rotation and scale are local.
            for (int i = 0; i < 64 && parent != 0 && objects.TryGetValue(parent, out var p); i++)
            {
                rotation = p.Rotation * rotation;
                scale = Vector3.Scale(p.Scale, scale);
                parent = p.ToyParent;
            }
            if (cached != null && cached.Rotation == rotation && cached.Scale == scale) return cached;
            var copy = (WorldSnapshot)MemberwiseClone();
            copy.Position = WorldPosition;
            copy.Rotation = rotation;
            copy.Scale = scale;
            copy.Parts = (ComponentSnapshot[])Parts.Clone();
            for (int i = 0; i < Parts.Length; i++)
                if (Parts[i].ParentOffset >= 0) copy.Parts[i] = Parts[i].WithoutParent(copy, text);
            return copy;
        }

        public static bool Eligible(NetworkIdentity id)
        {
            if (id == null || id.serverOnly || id.netId == 0 || id.connectionToClient != null ||
                id.TryGetComponent<ReferenceHub>(out _) || (id.TryGetComponent<ItemPickupBase>(out var pickup) && !(pickup is ThrownProjectile))) return false;
            foreach (var b in id.NetworkBehaviours)
            {
                if (b == null || b is ServerConfigSynchronizer || b is RoundSummary || b is GameCore.RoundStart ||
                    b.GetType().FullName.IndexOf("HintDisplay", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            }
            return id.NetworkBehaviours.Length <= 32;
        }

        public static uint Schema(NetworkIdentity id)
        {
            uint hash = 2166136261;
            foreach (var b in id.NetworkBehaviours ?? id.GetComponentsInChildren<NetworkBehaviour>(true))
            {
                foreach (char c in b.GetType().FullName) hash = unchecked((hash ^ c) * 16777619);
                hash = unchecked((hash ^ (uint)b.syncMode) * 16777619);
            }
            return hash;
        }

        public static WorldSnapshot Capture(NetworkIdentity id, WorldSnapshot previous = null)
        {
            var parts = new List<ComponentSnapshot>();
            // Nested identities (e.g. checkpoint gates) can share a behaviour.
            // Mirror serializes by the slot in this identity's array.
            for (int i = 0; i < id.NetworkBehaviours.Length; i++)
            {
                var b = id.NetworkBehaviours[i];
                if (b.syncMode != SyncMode.Observers) continue;
                var part = ComponentSnapshot.Capture(b);
                part.Index = (byte)i;
                parts.Add(part);
            }
            var tr = id.transform;
            return new WorldSnapshot
            {
                Key = previous?.Key ?? new ObjectKey(id), Asset = id.assetId, Scene = id.sceneId,
                Layout = Schema(id), WorldPosition = tr.position, Position = tr.localPosition, Rotation = tr.localRotation,
                Scale = tr.localScale, Parts = parts.ToArray()
            };
        }

        public bool HasPhysics
        {
            get
            {
                foreach (var p in Parts)
                    if (p.Ragdoll || p.ProjectileSerial >= 0) return true;
                return false;
            }
        }

        public bool SamePose(WorldSnapshot other) => Position == other.Position &&
            Rotation == other.Rotation && Scale == other.Scale;

        public ulong Changed(WorldSnapshot previous)
        {
            ulong mask = 0;
            for (int i = 0; i < Parts.Length; i++)
                if (previous == null || previous.Layout != Layout || previous.Parts.Length != Parts.Length ||
                    !ComponentSnapshot.Equal(Parts[i].Initial, previous.Parts[i].Initial))
                    mask |= 1UL << Parts[i].Index;
            return mask;
        }

        public void Write(NetworkWriter w)
        {
            Key.Write(w);
            w.WriteUInt(Asset);
            w.WriteULong(Scene);
            w.WriteUInt(Layout);
            w.WriteVector3(Position);
            w.WriteQuaternion(Rotation);
            w.WriteVector3(Scale);
            w.WriteByte((byte)Parts.Length);
            foreach (var part in Parts)
            {
                w.WriteByte((byte)(part.Index | (part.ProjectileSerial >= 0 ? 32 : 0) | (part.Ragdoll ? 64 : 0) | (part.PlayerTimes ? 128 : 0)));
                if (part.ProjectileSerial >= 0)
                {
                    w.WriteInt(part.ProjectileSerial);
                    w.WriteInt(part.ProjectileDelta);
                    w.WriteBool(part.Timed);
                }
                w.WriteInt(part.ParentOffset);
                w.WriteBytesAndSize(part.Initial);
                w.WriteBytesAndSize(part.Update);
            }
        }

        public static WorldSnapshot Read(NetworkReader r)
        {
            var state = new WorldSnapshot
            {
                Key = new ObjectKey(r), Asset = r.ReadUInt(), Scene = r.ReadULong(), Layout = r.ReadUInt(),
                Position = r.ReadVector3(), Rotation = r.ReadQuaternion(), Scale = r.ReadVector3(),
                Parts = new ComponentSnapshot[r.ReadByte()]
            };
            if (state.Key.Recorded == 0 || state.Parts.Length > 32 ||
                !(state.Position.sqrMagnitude < 1e12f && state.Scale.sqrMagnitude < 1e12f &&
                Mathf.Abs(Quaternion.Dot(state.Rotation, state.Rotation) - 1) < .01f))
                throw new InvalidDataException("Invalid network object");
            int last = -1;
            for (int i = 0; i < state.Parts.Length; i++)
            {
                byte slot = r.ReadByte();
                var p = new ComponentSnapshot { Index = (byte)(slot & 31),
                    ProjectileSerial = (slot & 32) != 0 ? r.ReadInt() : -1,
                    ProjectileDelta = (slot & 32) != 0 ? r.ReadInt() : 0,
                    Timed = (slot & 32) != 0 && r.ReadBool(),
                    Ragdoll = (slot & 64) != 0, PlayerTimes = (slot & 128) != 0, ParentOffset = r.ReadInt(),
                    Initial = r.ReadBytesAndSize(), Update = r.ReadBytesAndSize() };
                if ((slot & 224) != 0 && (slot & 224) != 128 && (slot & 224) != 64 && (slot & 224) != 32)
                    throw new InvalidDataException("Conflicting behaviour codecs");
                if ((slot & 32) != 0 && (p.ProjectileSerial < 1 || p.ProjectileDelta < 9 ||
                    p.Initial == null || p.ProjectileSerial > p.Initial.Length - (p.Timed ? 15 : 7) ||
                    p.Update == null || p.ProjectileDelta > p.Update.Length - (p.Timed ? 23 : 7)))
                    throw new InvalidDataException("Invalid projectile fields");
                if (p.Index <= last || p.Index >= 32 || p.Initial == null || p.ParentOffset < -1 ||
                    (p.ParentOffset >= 0 && p.ParentOffset > p.Initial.Length - 4))
                    throw new InvalidDataException("Invalid behaviour state");
                last = p.Index;
                state.Parts[i] = p;
            }
            return state;
        }
    }
}
