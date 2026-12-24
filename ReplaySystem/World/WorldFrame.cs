using System;
using System.Collections.Generic;
using System.IO;
using Mirror;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    internal sealed class WorldCapture
    {
        public const int Interval = 64;
        int index;
        internal readonly NetworkWriter Balls = new();
        readonly Dictionary<uint, WorldSnapshot> states = new();
        readonly HashSet<uint> skipped = new(), seen = new();
        // Only IDs are retained for toys outside the recording or hidden at time zero.
        // Mark them if they later appear. No out-of-area snapshot is written.
        readonly HashSet<uint> initiallyAbsent = new();
        readonly List<uint> removed = new();
        readonly Dictionary<uint, WorldSnapshot> transient = new();
        public static readonly HashSet<uint> Dirty = new();

        // Preserve prefabs created and destroyed between two timeline samples.
        internal static void BeforeDestroy(NetworkIdentity __0)
        {
            var track = Director.World;
            if (track == null || __0 == null || Director.RecordingArea?.Contains(__0.transform.position) == false || __0.visible == Visibility.ForceHidden ||
                __0.sceneId != 0 || __0.assetId == 0 || track.states.ContainsKey(__0.netId)) return;
            try
            {
                if (WorldSnapshot.Eligible(__0)) track.transient[__0.netId] = WorldSnapshot.Capture(__0);
            }
            catch (Exception e) { Logger.Warn("Transient replay object skipped: " + e.Message); }
        }

        // A send can clear the bits between two timeline samples.
        internal static void BeforeClear(NetworkBehaviour __instance)
        {
            if (Director.Tracking && __instance.netIdentity != null && ComponentSnapshot.Dirty(__instance))
                Dirty.Add(__instance.netId);
        }

        public static bool Changed(NetworkIdentity id)
        {
            if (Dirty.Contains(id.netId)) return true;
            foreach (var b in id.NetworkBehaviours)
                if (ComponentSnapshot.Dirty(b)) return true;
            return false;
        }

        void WriteState(NetworkWriter w, byte op, WorldSnapshot state)
        {
            if (initiallyAbsent.Contains(state.Key.Recorded)) op |= 64;
            bool local = state.Position != state.WorldPosition;
            w.WriteByte((byte)(local ? op | 128 : op));
            if (local) w.WriteVector3(state.WorldPosition);
            state.Write(w);
        }

        public void Write(NetworkWriter writer)
        {
            using var w = NetworkWriterPool.Get();
            bool key = index % Interval == 0;
            seen.Clear();
            Balls.Position = 0;
            foreach (var pair in NetworkServer.spawned)
            {
                var id = pair.Value;
                uint serial = pair.Key;
                if (id == null || skipped.Contains(serial)) continue;
                bool outside = Director.RecordingArea?.Contains(id.transform.position) == false;
                if (index == 0 && (outside || id.visible == Visibility.ForceHidden) && WorldSnapshot.IsToy(id))
                    initiallyAbsent.Add(serial);
                if (outside) continue;
                states.TryGetValue(serial, out var old);
                if (id.visible == Visibility.ForceHidden)
                {
                    if (old == null) continue;
                    seen.Add(serial);
                    if (!old.Hidden || key) { old.Hidden = true; WriteState(w, 2, old); }
                    continue;
                }
                if (old == null && !WorldSnapshot.Eligible(id)) { skipped.Add(serial); continue; }
                seen.Add(serial);
                if ((old == null || old.HasPhysics) &&
                    id.TryGetComponent<InventorySystem.Items.ThrowableProjectiles.Scp018Projectile>(out var ball))
                    Scp018Track.Write(Balls, ball);
                // The chamber moves by client-side interpolation of its SyncVars.
                // Its temporary transform during map generation is not an identity.
                if (!key && old != null && !old.Hidden && old.Key.Anchor?.StartsWith("lift/", StringComparison.Ordinal) == true &&
                    !Changed(id)) continue;
                var tr = id.transform;
                if (!key && old != null && !old.Hidden && !Changed(id) && tr.position == old.WorldPosition && tr.localPosition == old.Position &&
                    tr.localRotation == old.Rotation && tr.localScale == old.Scale) continue;
                WorldSnapshot current;
                try { current = WorldSnapshot.Capture(id, old); }
                catch (Exception error)
                {
                    skipped.Add(serial);
                    seen.Remove(serial);
                    Logger.Warn($"Skipping {id.name} ({serial}) in replay: {error.Message}");
                    continue;
                }
                if (!key && old != null && !old.Hidden && current.WorldPosition == old.WorldPosition && (current.HasPhysics || current.SamePose(old)) && current.Changed(old) == 0) continue;
                states[serial] = current;
                WriteState(w, 1, current);
            }
            removed.Clear();
            foreach (uint serial in states.Keys)
                if (!seen.Contains(serial)) removed.Add(serial);
            foreach (uint serial in removed)
            {
                states.Remove(serial);
                if (!key) { w.WriteByte(0); w.WriteUInt(serial); }
            }
            foreach (var pair in transient)
                if (!seen.Contains(pair.Key)) { WriteState(w, 3, pair.Value); }
            transient.Clear();
            Dirty.Clear();
            writer.WriteArraySegmentAndSize(w.ToArraySegment());
            index++;
        }
    }

    // One cursor for the current take. Forward playback consumes one block per
    // frame. Random seeks need at most Interval blocks, without replaying events.
    internal sealed class WorldCursor
    {
        public ReplayArea Area;
        // Optional NewOnly baseline, collected before applying playback bounds.
        public HashSet<uint> InitialObjects;
        public readonly Dictionary<uint, WorldSnapshot> Objects = new();
        public readonly List<WorldSnapshot> Transient = new();
        // Retain only the overwritten entries in the current 64-frame interval.
        // Rewinding one sample then costs one delta instead of another disk scan.
        readonly List<(int Frame, uint Id, WorldSnapshot Previous)> undo = new();
        int at = -1;

        public void Load(Take take, int index, ArraySegment<byte> block)
        {
            if (at == index) return;
            int key = index - index % WorldCapture.Interval;
            if (at < key || at - key >= WorldCapture.Interval)
            {
                Objects.Clear();
                undo.Clear();
                at = key - 1;
            }
            else if (at > index)
            {
                Transient.Clear();
                while (undo.Count > 0)
                {
                    var change = undo[undo.Count - 1];
                    if (change.Frame <= index) break;
                    if (change.Previous == null) Objects.Remove(change.Id);
                    else Objects[change.Id] = change.Previous;
                    undo.RemoveAt(undo.Count - 1);
                }
                at = index;
                return;
            }
            while (at + 1 < index)
            {
                using var frame = NetworkReaderPool.Get(ItemFrame.Extension(take.Read(at + 1)));
                uint version = frame.ReadUInt();
                if (version != ItemCapture.BallExtension && version != ItemCapture.SyncExtension && version != ItemCapture.DamageExtension && version != ItemCapture.Extension && version != ItemCapture.SubtitleExtension &&
                    version != ItemCapture.SceneExtension &&
                    version != ItemCapture.InteractionExtension && version != ItemCapture.PlayerExtension &&
                    version != ItemCapture.WorldExtension) throw new InvalidDataException("Missing world keyframe");
                Apply(frame.ReadArraySegmentAndSize(), at + 1);
                at++;
            }
            Apply(block, index);
            at = index;
        }

        void Save(int frame, uint id)
        {
            if (frame % WorldCapture.Interval == 0) return;
            Objects.TryGetValue(id, out var previous);
            undo.Add((frame, id, previous));
        }

        void Apply(ArraySegment<byte> block, int index)
        {
            Transient.Clear();
            if (block.Count == 0) return;
            using var r = NetworkReaderPool.Get(block);
            while (r.Remaining != 0)
            {
                byte op = r.ReadByte();
                Vector3? world = (op & 128) != 0 ? r.ReadVector3() : (Vector3?)null;
                switch (op & 63)
                {
                    case 3:
                        var temp = WorldSnapshot.Read(r);
                        if ((op & 64) != 0) InitialObjects?.Add(temp.Key.Recorded);
                        temp.WorldPosition = world ?? temp.Position;
                        if (Area?.Contains(temp.WorldPosition) != false) Transient.Add(temp);
                        break;
                    case 0:
                        uint id = r.ReadUInt();
                        Save(index, id);
                        Objects.Remove(id);
                        break;
                    case 1:
                    case 2:
                        var state = WorldSnapshot.Read(r);
                        state.WorldPosition = world ?? state.Position;
                        state.Hidden = (op & 63) == 2;
                        if (index == 0 || (op & 64) != 0) InitialObjects?.Add(state.Key.Recorded);
                        Save(index, state.Key.Recorded);
                        if (Area?.Contains(state.WorldPosition) == false) Objects.Remove(state.Key.Recorded);
                        else Objects[state.Key.Recorded] = state;
                        break;
                    default: throw new InvalidDataException("Invalid world change");
                }
            }
        }
    }
}
