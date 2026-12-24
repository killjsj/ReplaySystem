using System;
using System.Collections.Generic;
using InventorySystem.Items.Pickups;
using Mirror;
using UnityEngine;

namespace ReplaySystem
{
    // ComponentIndex is local to a prefab. Preserve the occurrence of a repeated
    // component type so reordering unrelated behaviours doesn't change the target.
    internal readonly struct BehaviourKey
    {
        readonly string type;
        readonly byte occurrence;

        public BehaviourKey(NetworkBehaviour component)
        {
            type = component.GetType().FullName;
            occurrence = 0;
            foreach (var other in component.netIdentity.NetworkBehaviours)
            {
                if (other == component) return;
                if (other != null && other.GetType() == component.GetType()) occurrence++;
            }
            throw new InvalidOperationException("Unregistered NetworkBehaviour");
        }

        public BehaviourKey(NetworkReader r)
        {
            type = r.ReadString();
            occurrence = r.ReadByte();
        }

        public void Write(NetworkWriter w)
        {
            w.WriteString(type);
            w.WriteByte(occurrence);
        }

        public NetworkBehaviour Resolve(NetworkIdentity identity, out byte componentIndex)
        {
            int index = occurrence;
            componentIndex = 0;
            foreach (var component in identity.NetworkBehaviours ?? identity.GetComponentsInChildren<NetworkBehaviour>(true))
            {
                if (component != null && component.GetType().FullName == type && index-- == 0)
                    return component;
                componentIndex++;
            }
            return null;
        }
    }

    internal readonly struct ObjectKey
    {
        public readonly uint Recorded;
        public readonly string Anchor;

        // Keep the wire format of existing takes. Mirror asset IDs belong to a
        // particular build, so exclude that field from cross-session lookups.
        public string StableAnchor
        {
            get
            {
                if (Anchor == null || !Anchor.StartsWith("map/", StringComparison.Ordinal)) return Anchor;
                int end = Anchor.IndexOf('/', 4);
                return end < 0 ? Anchor : "map" + Anchor.Substring(end);
            }
        }

        public string PrefabName
        {
            get
            {
                var key = StableAnchor;
                if (key == null || !key.StartsWith("map/", StringComparison.Ordinal)) return null;
                int end = key.Length;
                for (int i = 0; i < 3; ++i)
                {
                    end = key.LastIndexOf('/', end - 1);
                    if (end <= 4) return null;
                }
                var name = key.Substring(4, end - 4);
                return name.EndsWith("(Clone)", StringComparison.Ordinal) ? name.Substring(0, name.Length - 7) : name;
            }
        }

        public ObjectKey(NetworkIdentity identity)
        {
            Recorded = identity.netId;
            if (identity.TryGetComponent<ReferenceHub>(out var hub))
                Anchor = hub.isLocalPlayer ? "host" : null;
            else if (identity.TryGetComponent<ItemPickupBase>(out _))
                Anchor = null;
            else if (identity.TryGetComponent<Interactables.Interobjects.ElevatorChamber>(out var lift))
                Anchor = "lift/" + (int)lift.AssignedGroup;
            else if (identity.sceneId != 0)
                Anchor = "scene/" + identity.sceneId;
            else
            {
                // Procedurally generated map objects have no persistent sceneId.
                Vector3 pos = identity.transform.position;
                Anchor = $"map/{identity.assetId}/{identity.name}/{Mathf.RoundToInt(pos.x * 100)}/" +
                    $"{Mathf.RoundToInt(pos.y * 100)}/{Mathf.RoundToInt(pos.z * 100)}";
            }
        }

        public ObjectKey(NetworkReader r)
        {
            Recorded = r.ReadUInt();
            Anchor = r.ReadString();
        }

        public void Write(NetworkWriter w)
        {
            w.WriteUInt(Recorded);
            w.WriteString(Anchor);
        }
    }

    internal sealed class IdentityMap
    {
        public ItemStage Items;
        public double Time, Speed = 1;
        readonly Dictionary<uint, NetworkIdentity> dynamicObjects = new();
        readonly Dictionary<string, NetworkIdentity> scene = new(StringComparer.Ordinal);

        public void IndexScene(ToyPlaybackMode mode)
        {
            scene.Clear();
            foreach (var identity in NetworkServer.spawned.Values)
            {
                if (identity == null) continue;
                // A skipped or already-despawned toy RPC must not fall back to a live scene anchor.
                if ((mode == ToyPlaybackMode.Ignore || mode == ToyPlaybackMode.NewOnly) &&
                    WorldSnapshot.IsToy(identity)) continue;
                var key = new ObjectKey(identity).StableAnchor;
                if (key == null) continue;
                // An ambiguous anchor must never select an arbitrary live object.
                scene[key] = scene.ContainsKey(key) ? null : identity;
            }
        }

        internal readonly struct VirtualObject
        {
            public readonly uint Id;
            public readonly NetworkIdentity Model;
            readonly Dictionary<NetworkConnectionToClient, WorldSnapshot> views;

            public VirtualObject(uint id, NetworkIdentity model, Dictionary<NetworkConnectionToClient, WorldSnapshot> views)
            {
                Id = id;
                Model = model;
                this.views = views;
            }

            public void Send(RpcMessage message, int channel)
            {
                foreach (var pair in views)
                {
                    var conn = pair.Key;
                    if (pair.Value != null && conn.isReady && conn.isAuthenticated)
                        conn.Send(message, channel);
                }
            }
        }

        readonly Dictionary<uint, VirtualObject> virtuals = new();
        readonly HashSet<uint> suppressed = new();
        public void BeginFrame()
        {
            dynamicObjects.Clear();
            virtuals.Clear();
            suppressed.Clear();
        }
        public void Suppress(uint recorded) => suppressed.Add(recorded);
        public void BindVirtual(uint recorded, uint live, NetworkIdentity model,
            Dictionary<NetworkConnectionToClient, WorldSnapshot> views) =>
            virtuals[recorded] = new VirtualObject(live, model, views);
        public bool Virtual(uint recorded, out VirtualObject obj) => virtuals.TryGetValue(recorded, out obj);
        public uint Remap(uint recorded)
        {
            if (virtuals.TryGetValue(recorded, out var obj)) return obj.Id;
            return dynamicObjects.TryGetValue(recorded, out var id) && id != null ? id.netId : 0;
        }
        public void Bind(uint recorded, NetworkIdentity live) => dynamicObjects[recorded] = live;

        public NetworkIdentity Resolve(ObjectKey key)
        {
            if (suppressed.Contains(key.Recorded)) return null;
            NetworkIdentity identity;
            if (!dynamicObjects.TryGetValue(key.Recorded, out identity))
            {
                if (key.Anchor == null || virtuals.ContainsKey(key.Recorded)) return null;
                scene.TryGetValue(key.StableAnchor, out identity);
            }
            return identity != null && identity.netId != 0 ? identity : null;
        }
    }
}
