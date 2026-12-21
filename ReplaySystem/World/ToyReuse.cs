using System;
using System.Collections.Generic;
using AdminToys;
using Mirror;
using UnityEngine;

namespace ReplaySystem
{
    // Resolve the entire hierarchy against frame zero even when starting mid-clip.
    // Never use the recorded netId as a live identity across sessions.
    internal sealed class ToyReuse
    {
        sealed class Match
        {
            public NetworkIdentity Live;
            public uint Id, Parent;
            public WorldSnapshot Initial, Last;
            public bool Moved;
        }

        readonly Dictionary<uint, Match> matches = new();
        public int Count => matches.Count;
        public NetworkIdentity Resolve(uint recorded) =>
            matches.TryGetValue(recorded, out var m) && m.Live != null && m.Live.netId == m.Id ? m.Live : null;

        static uint Parent(WorldSnapshot state)
        {
            foreach (var part in state.Parts)
                if (part.ParentOffset >= 0) return BitConverter.ToUInt32(part.Initial, part.ParentOffset);
            return 0;
        }

        static (uint, uint, int, int, int) Key(uint layout, uint parent, Vector3 pos) =>
            (layout, parent, Mathf.RoundToInt(pos.x * 100), Mathf.RoundToInt(pos.y * 100), Mathf.RoundToInt(pos.z * 100));

        readonly ReplayArea area;
        public ToyReuse(Dictionary<uint, WorldSnapshot> initial, HashSet<uint> toyLayouts, ReplayArea area)
        {
            this.area = area;
            var candidates = new Dictionary<(uint, uint, int, int, int), List<NetworkIdentity>>();
            foreach (var live in NetworkServer.spawned.Values)
            {
                if (live == null || area?.Contains(live.transform.position) == false || live.visible == Visibility.ForceHidden ||
                    !(live.TryGetComponent<AdminToyBase>(out _) || live.TryGetComponent<SpawnableCullingParent>(out _)) ||
                    !WorldSnapshot.Eligible(live)) continue;
                var t = live.transform;
                uint parent = 0;
                if (t.parent != null)
                {
                    if (!t.parent.TryGetComponent<NetworkIdentity>(out var p)) continue;
                    parent = p.netId;
                }
                var key = Key(WorldSnapshot.Schema(live), parent, t.localPosition);
                if (!candidates.TryGetValue(key, out var list)) candidates[key] = list = new List<NetworkIdentity>();
                list.Add(live);
            }

            var children = new Dictionary<uint, List<WorldSnapshot>>();
            foreach (var state in initial.Values)
            {
                if (!toyLayouts.Contains(state.Layout) || state.Hidden) continue;
                uint parent = Parent(state);
                if (!children.TryGetValue(parent, out var list)) children[parent] = list = new List<WorldSnapshot>();
                list.Add(state);
            }
            var queue = new Queue<uint>();
            queue.Enqueue(0);
            while (queue.Count != 0)
            {
                uint parent = queue.Dequeue();
                if (!children.TryGetValue(parent, out var group)) continue;
                uint liveParent = parent == 0 ? 0 : matches[parent].Id;
                foreach (var state in group)
                {
                    if (!candidates.TryGetValue(Key(state.Layout, liveParent, state.Position), out var list)) continue;
                    NetworkIdentity found = null;
                    foreach (var live in list)
                    {
                        var tr = live.transform;
                        if (Quaternion.Angle(tr.localRotation, state.Rotation) > .1f ||
                            (tr.localScale - state.Scale).sqrMagnitude > .000001f) continue;
                        if (found != null) { found = null; break; }
                        found = live;
                    }
                    if (found == null) continue;
                    list.Remove(found);
                    matches.Add(state.Key.Recorded, new Match
                    {
                        Live = found, Id = found.netId, Parent = parent, Initial = WorldSnapshot.Capture(found), Last = state
                    });
                    queue.Enqueue(state.Key.Recorded);
                }
            }
        }

        // Keep the original collider in step with moving scenery. Static scenery
        // stays under the map plugin's control. Never reparent or destroy live objects.
        static void Move(NetworkIdentity live, WorldSnapshot state)
        {
            var tr = live.transform;
            tr.localPosition = state.Position;
            tr.localRotation = state.Rotation;
            tr.localScale = state.Scale;
            if (!live.TryGetComponent<AdminToyBase>(out var toy)) return;
            toy.NetworkPosition = state.Position;
            toy.NetworkRotation = state.Rotation;
            toy.NetworkScale = state.Scale;
        }

        public void Apply(Dictionary<uint, WorldSnapshot> objects)
        {
            bool changed = false;
            foreach (var pair in matches)
            {
                var m = pair.Value;
                if (!objects.TryGetValue(pair.Key, out var state) || m.Last == state || state.Hidden ||
                    m.Live == null || area?.Contains(m.Live.transform.position) == false || m.Live.netId != m.Id || Parent(state) != m.Parent) continue;
                if (!state.SamePose(m.Last))
                {
                    Move(m.Live, state);
                    m.Moved = changed = true;
                }
                m.Last = state;
            }
            if (changed) Physics.SyncTransforms();
        }

        public void Restore()
        {
            foreach (var m in matches.Values)
                if (m.Moved && m.Live != null && m.Live.netId == m.Id) Move(m.Live, m.Initial);
        }
    }
}
