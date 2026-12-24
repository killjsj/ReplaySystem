using System;
using System.Collections.Generic;
using HarmonyLib;
using Mirror;
using PlayerRoles;
using PlayerRoles.Ragdolls;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    // Keep the simulation on the server intact. A missing prefab only needs
    // an allocation from Mirror's ID space and normal observer messages.
    internal sealed partial class WorldStage : IDisposable
    {
        sealed class Binding
        {
            public uint Id, Asset;
            public NetworkIdentity Native, Model;
            public WorldSnapshot Live;
            public WorldSnapshot DetachedSource, DetachedPose;
            public bool Virtual, Invalidated, ReferenceOnly;
            public int SpeakerSlot = -1, BallSlot = -1;
            public Dictionary<NetworkConnectionToClient, BallCursor> BallViews;
            public Flyby Flight;
            public byte? Controller;
            public readonly Dictionary<NetworkConnectionToClient, WorldSnapshot> Views = new();
        }

        static readonly Func<uint> Allocate = AccessTools.MethodDelegate<Func<uint>>(
            AccessTools.Method(typeof(NetworkIdentity), "GetNextNetworkId"));
        static readonly Action<NetworkIdentity, NetworkConnection> Restore =
            AccessTools.MethodDelegate<Action<NetworkIdentity, NetworkConnection>>(
                AccessTools.Method(typeof(NetworkServer), "SendSpawnMessage"));

        public ReplayArea Area { get => cursor.Area; set => cursor.Area = value; }
        readonly WorldCursor cursor = new();
        readonly Dictionary<uint, Binding> bindings = new();
        readonly Dictionary<uint, List<(uint Asset, NetworkIdentity Model)>> byLayout = new();
        readonly HashSet<uint> registered = new();
        readonly HashSet<NetworkIdentity> assigned = new();
        readonly HashSet<NetworkConnectionToClient> ready = new();
        readonly List<NetworkConnectionToClient> stale = new();
        readonly List<uint> removed = new();
        readonly HashSet<uint> unsupported = new();
        readonly List<Binding> transient = new();
        int spawns, updates, hides, destroys, native, copies;
        public string Stats => $"bounces018={bounceMessages} hits018={ballHits} nativeWorld={native} virtualWorld={copies} spawn={spawns} state={updates} " +
            $"hide={hides} destroy={destroys} unsupported={unsupported.Count} reusedToys={reuse?.Count ?? 0} speakerPackets={speakerPackets}";

        readonly HashSet<uint> toyLayouts = new();

        public WorldStage()
        {
            // The dedicated server can register toys outside spawnPrefabs.
            foreach (var entry in NetworkClient.prefabs)
                Register(entry.Key, entry.Value);
            if (NetworkManager.singleton == null) return;
            foreach (var prefab in NetworkManager.singleton.spawnPrefabs)
                Register(0, prefab);
        }

        void Register(uint asset, UnityEngine.GameObject prefab)
        {
            if (prefab == null || !prefab.TryGetComponent<NetworkIdentity>(out var id)) return;
            if (asset == 0) asset = id.assetId;
            if (asset == 0 || !registered.Add(asset)) return;
            uint layout = WorldSnapshot.Schema(id);
            if (!byLayout.TryGetValue(layout, out var list))
                byLayout.Add(layout, list = new List<(uint, NetworkIdentity)>());
            list.Add((asset, id));
            if (prefab.TryGetComponent<InventorySystem.Items.ThrowableProjectiles.Scp018Projectile>(out _)) ballLayouts.Add(layout);
            if (WorldSnapshot.IsToy(id)) toyLayouts.Add(layout);
        }

        // The schema includes component type names, order and sync modes.
        // Variants such as shooting targets can share a schema. Use their names
        // to disambiguate before considering the original ID as a tie-breaker.
        Binding VirtualBinding(WorldSnapshot state)
        {
            // RagdollManager uses custom spawn handlers. Their models need not
            // appear in NetworkClient.prefabs and multiple roles can share a name.
            foreach (var part in state.Parts)
            {
                if (!part.Ragdoll) continue;
                // EncodeBody starts with the reference count, then the length of
                // the first raw run. WriteRagdollData begins that run with RoleTypeId.
                using var r = NetworkReaderPool.Get(new ArraySegment<byte>(part.Initial));
                if (r.Remaining < 7 || r.ReadUShort() == 0 || r.ReadInt() < 1 ||
                    !PlayerRoleLoader.AllRoles.TryGetValue((RoleTypeId)r.ReadByte(), out var role) ||
                    !(role is IRagdollRole body) || body.Ragdoll == null) return null;
                var model = body.Ragdoll.netIdentity;
                if (model == null || model.assetId == 0 || WorldSnapshot.Schema(model) != state.Layout) return null;
                return new Binding { Id = Allocate(), Asset = model.assetId, Virtual = true, Model = model };
            }
            if (!byLayout.TryGetValue(state.Layout, out var list)) return null;
            var choice = list[0];
            if (list.Count > 1)
            {
                string name = state.Key.PrefabName;
                int matches = 0;
                foreach (var entry in list)
                {
                    if (entry.Model == null || entry.Model.name != name) continue;
                    choice = entry;
                    matches++;
                    if (entry.Asset == state.Asset) { matches = 1; break; }
                }
                if (matches != 1) return null;
            }
            if (choice.Model == null) return null;
            return new Binding { Id = Allocate(), Asset = choice.Asset, Virtual = true, Model = choice.Model };
        }

        // AudioMessage addresses a group of speakers by a byte, independently of netId.
        // Each virtual copy needs its own group, including copies of the same take.
        static readonly HashSet<byte> leased = new();
        readonly Dictionary<byte, byte> controllers = new(), audible = new();
        readonly byte[] audioBuffer = new byte[512];
        int speakerPackets;

        static bool InUse(byte id)
        {
            foreach (var speaker in LabApi.Features.Wrappers.SpeakerToy.List)
                if (!speaker.IsDestroyed && speaker.ControllerId == id) return true;
            return false;
        }

        void TrackSpeaker(Binding link, WorldSnapshot state)
        {
            if (link.SpeakerSlot < 0 || state.Hidden) return;
            foreach (var part in state.Parts)
            {
                if (part.Index != link.SpeakerSlot || part.ParentOffset < 14 ||
                    part.ParentOffset != part.Initial.Length - 4) continue;
                // ControllerId, IsSpatial and three floats precede the initial parent id.
                byte recorded = part.Initial[part.ParentOffset - 14];
                byte output = recorded;
                if (link.Virtual && !controllers.TryGetValue(recorded, out output))
                {
                    int id = byte.MaxValue;
                    while (id >= 0 && (leased.Contains((byte)id) || InUse((byte)id))) id--;
                    if (id < 0) { link.Controller = null; return; }
                    controllers[recorded] = output = (byte)id;
                    leased.Add(output);
                }
                link.Controller = output;
                audible[recorded] = output;
                return;
            }
        }

        public void PlaySpeaker(byte recorded, ArraySegment<byte> data, int channel)
        {
            if (!audible.TryGetValue(recorded, out byte output) ||
                (controllers.ContainsKey(recorded) && InUse(output))) return;
            Array.Copy(data.Array, data.Offset, audioBuffer, 0, data.Count);
            var message = new VoiceChat.Networking.AudioMessage(output, audioBuffer, data.Count);
            foreach (var conn in ready) conn.Send(message, channel);
            speakerPackets++;
        }

        static void FindSpeaker(Binding link)
        {
            var model = link.Virtual ? link.Model : link.Native;
            if (model == null || !model.TryGetComponent<AdminToys.SpeakerToy>(out _)) return;
            var parts = model.NetworkBehaviours ?? model.GetComponentsInChildren<NetworkBehaviour>(true);
            link.SpeakerSlot = Array.FindIndex(parts, part => part is AdminToys.SpeakerToy);
        }

        HashSet<uint> shared;
        bool animation;
        ToyPlaybackMode mode;
        ToyReuse reuse;
        public NetworkIdentity Existing(uint recorded) =>
            bindings.TryGetValue(recorded, out var link) && !link.Virtual ? link.Native : reuse?.Resolve(recorded);

        public bool AdoptToy(uint recorded, NetworkIdentity live)
        {
            if (!cursor.Objects.TryGetValue(recorded, out var state) || !IsToy(state) ||
                state.Layout != WorldSnapshot.Schema(live) || assigned.Contains(live)) return false;
            if (bindings.TryGetValue(recorded, out var prior))
            {
                if (!prior.Virtual) return false;
                Destroy(prior);
            }
            assigned.Add(live);
            bindings[recorded] = new Binding { Id = live.netId, Native = live, ReferenceOnly = true };
            return true;
        }

        public void MoveToys(Take take, int index, ArraySegment<byte> data)
        {
            if (reuse == null) return;
            cursor.Load(take, index, data);
            reuse.Apply(cursor.Objects);
        }
        bool IsToy(WorldSnapshot state) => toyLayouts.Contains(state.Layout);
        WorldSnapshot DisplayState(WorldSnapshot state, Binding link, IdentityMap map)
        {
            if (mode != ToyPlaybackMode.NewOnly || !link.Virtual || !IsToy(state)) return state;
            uint parent = state.ToyParent;
            if (parent == 0 || map.Remap(parent) != 0) return state;
            // A stationary child may still rotate or scale with a skipped parent.
            var pose = state.WithoutParent(cursor.Objects, link.Model.TryGetComponent<AdminToys.TextToy>(out _),
                link.DetachedSource == state ? link.DetachedPose : null);
            link.DetachedSource = state;
            return link.DetachedPose = pose;
        }

        bool Excluded(WorldSnapshot state)
        {
            if (IsToy(state))
                return mode == ToyPlaybackMode.Ignore ||
                    mode == ToyPlaybackMode.NewOnly && cursor.InitialObjects.Contains(state.Key.Recorded);
            return (animation || Area != null) && !state.HasPhysics;
        }

        public void Overlay(Take take, ArraySegment<byte> initial, bool animationMode, ToyPlaybackMode toyMode, bool primary)
        {
            animation = animationMode;
            mode = toyMode;
            if (mode == ToyPlaybackMode.NewOnly) cursor.InitialObjects = new HashSet<uint>();
            cursor.Load(take, 0, initial);
            if (toyMode == ToyPlaybackMode.ReuseExisting) reuse = new ToyReuse(cursor.Objects, toyLayouts, Area);
            if (primary) return;
            shared = new HashSet<uint>();
            foreach (var pair in cursor.Objects)
                if (!IsToy(pair.Value) && (animation ? !IsBall(pair.Value) : !pair.Value.HasPhysics)) shared.Add(pair.Key);
        }

        public void Promote() => shared = null;

        public void RestoreRecordedKnob(SceneTrack scene)
        {
            var machine = Scp914.Scp914Controller.Singleton;
            if (machine == null) return;
            foreach (var pair in bindings)
            {
                if (pair.Value.Native != machine.netIdentity || !cursor.Objects.TryGetValue(pair.Key, out var state)) continue;
                foreach (var part in state.Parts)
                    if (part.Index == machine.ComponentIndex && part.Initial.Length == 1) scene.Knob(part.Initial[0]);
                return;
            }
        }

        Binding Bind(WorldSnapshot state, IdentityMap map)
        {
            if (IsBall(state) || mode == ToyPlaybackMode.NewOnly && IsToy(state)) return VirtualBinding(state);
            var live = reuse != null && IsToy(state) ? reuse.Resolve(state.Key.Recorded) :
                shared == null ? map.Resolve(state.Key) : null;
            if (live != null && !assigned.Contains(live) && WorldSnapshot.Eligible(live) &&
                WorldSnapshot.Schema(live) == state.Layout)
            {
                assigned.Add(live);
                return new Binding { Id = live.netId, Native = live };
            }
            if (state.Scene != 0 || state.Asset == 0 || state.Key.Anchor?.StartsWith("lift/", StringComparison.Ordinal) == true)
                return null;
            return VirtualBinding(state);
        }

        public bool DedicatedClocks;
        public bool ClockChanged;
        public void Apply(Take take, int index, ArraySegment<byte> data, IdentityMap map, bool emit)
        {
            ClockChanged = false;
            cursor.Load(take, index, data);
            ready.Clear();
            audible.Clear();
            foreach (var conn in NetworkServer.connections.Values)
                if (conn.connectionId > 0 && conn.isReady && conn.isAuthenticated &&
                    (conn.identity == null || !conn.identity.TryGetComponent<ReferenceHub>(out var hub) || !hub.IsDummy))
                    ready.Add(conn);

            removed.Clear();
            foreach (var pair in bindings)
            {
                var link = pair.Value;
                if (link.Virtual && !cursor.Objects.ContainsKey(pair.Key))
                {
                    Destroy(link);
                    removed.Add(pair.Key);
                }
                else if (!link.Virtual && (link.Native == null || link.Native.netId != link.Id))
                {
                    assigned.Remove(link.Native);
                    removed.Add(pair.Key);
                }
            }
            foreach (uint id in removed) bindings.Remove(id);
            native = copies = 0;
            // Establish all reference mappings before any component is sent.
            foreach (var pair in cursor.Objects)
            {
                if (shared?.Contains(pair.Key) == true || unsupported.Contains(pair.Key) || Excluded(pair.Value))
                {
                    map.Suppress(pair.Key);
                    continue;
                }
                if (!bindings.TryGetValue(pair.Key, out var link))
                {
                    link = Bind(pair.Value, map);
                    if (link == null) { unsupported.Add(pair.Key); map.Suppress(pair.Key); continue; }
                    FindSpeaker(link);
                    if (link.Virtual && IsBall(pair.Value))
                    {
                        var parts = link.Model.NetworkBehaviours ?? link.Model.GetComponentsInChildren<NetworkBehaviour>(true);
                        link.BallSlot = Array.FindIndex(parts, p => p is InventorySystem.Items.ThrowableProjectiles.Scp018Projectile);
                        if (link.BallSlot >= 0) link.BallViews = new();
                    }
                    bindings.Add(pair.Key, link);
                }
                if (pair.Value.Hidden) { map.Suppress(pair.Key); continue; }
                TrackSpeaker(link, pair.Value);
                if (link.Virtual) { map.BindVirtual(pair.Key, link.Id, link.Model, link.Views); copies++; }
                else { map.Bind(pair.Key, link.Native); native++; }
            }

            foreach (var pair in bindings)
            {
                var link = pair.Value;
                cursor.Objects.TryGetValue(pair.Key, out var state);
                if (state != null && state.Hidden) state = null;
                if (state == null) map.Suppress(pair.Key);
                else state = DisplayState(state, link, map);
                if (link.ReferenceOnly) continue;
                if (!link.Virtual && (link.Live == null || WorldCapture.Changed(link.Native)))
                {
                    var live = WorldSnapshot.Capture(link.Native);
                    link.Invalidated = link.Live != null && live.Changed(link.Live) != 0;
                    link.Live = live;
                }
                stale.Clear();
                foreach (var c in link.Views.Keys)
                    if (!Observes(link, c)) stale.Add(c);
                foreach (var c in stale) { link.Views.Remove(c); link.BallViews?.Remove(c); }
                if (link.BallViews != null && ResetBalls)
                {
                    Destroy(link);
                    link.Views.Clear();
                    link.BallViews.Clear();
                    link.Flight = null;
                }
                foreach (var conn in ready)
                    if (Observes(link, conn)) Present(conn, link, state, map);
                link.Invalidated = false;
            }
            if (emit)
                foreach (var state in cursor.Transient)
                {
                    if (Excluded(state)) { map.Suppress(state.Key.Recorded); continue; }
                    var link = VirtualBinding(state);
                    if (link == null) { unsupported.Add(state.Key.Recorded); continue; }
                    FindSpeaker(link);
                    TrackSpeaker(link, state);
                    transient.Add(link);
                    map.BindVirtual(state.Key.Recorded, link.Id, link.Model, link.Views);
                    var display = DisplayState(state, link, map);
                    foreach (var conn in ready) Present(conn, link, display, map);
                }
            if (shared == null && Director.World == null) WorldCapture.Dirty.Clear();
        }

        bool Observes(Binding link, NetworkConnectionToClient conn) => ready.Contains(conn) &&
            (link.Virtual || (link.Native.visible != Visibility.ForceHidden &&
                link.Native.observers.TryGetValue(conn.connectionId, out var observer) && observer == conn));

        void Present(NetworkConnectionToClient conn, Binding link, WorldSnapshot state, IdentityMap map)
        {
            bool known = link.Views.TryGetValue(conn, out var before);
            if (state == null)
            {
                if ((known || link.Virtual) && before == null) return;
                conn.Send(new ObjectHideMessage { netId = link.Id });
                link.Views[conn] = null;
                hides++;
                return;
            }
            if (!known && !link.Virtual) before = link.Live;
            if (before == state && !link.Invalidated) return;
            ulong mask = state.Changed(before);
            if (link.Invalidated) mask |= state.Changed(link.Live);
            bool spawn = before == null || (link.Virtual && mask == 0 && !state.HasPhysics && !state.SamePose(before));
            for (int i = 0; i < state.Parts.Length && !spawn; i++)
            {
                var p = state.Parts[i];
                if ((mask & (1UL << p.Index)) == 0) continue;
                // Absolute recorded timestamps must never reach the client.
                // The dedicated scene track writes adjusted clock deltas.
                if (DedicatedClocks && !link.Virtual &&
                    (link.Native.NetworkBehaviours[p.Index] is AlphaWarheadController ||
                     link.Native.NetworkBehaviours[p.Index] is LightContainmentZoneDecontamination.DecontaminationController))
                {
                    mask &= ~(1UL << p.Index);
                    ClockChanged = true;
                    continue;
                }
                var prior = before.Parts[i];
                if (p.Update == null || (p.ParentOffset >= 0 && prior.ParentOffset >= 0 &&
                    BitConverter.ToUInt32(p.Initial, p.ParentOffset) != BitConverter.ToUInt32(prior.Initial, prior.ParentOffset)))
                    spawn = true;
            }
            if (spawn || mask != 0)
            {
                using var w = NetworkWriterPool.Get();
                if (spawn) mask = state.Changed(null);
                if (mask != 0) Compression.CompressVarUInt(w, mask);
                foreach (var p in state.Parts)
                {
                    if ((mask & (1UL << p.Index)) == 0) continue;
                    p.WritePayload(w, spawn, map,
                        link.Virtual && p.Index == link.SpeakerSlot ? link.Controller : null);
                }
                if (spawn)
                {
                    conn.Send(new SpawnMessage
                    {
                        netId = link.Id, assetId = link.Virtual ? link.Asset : link.Native.assetId,
                        sceneId = state.Scene, position = state.Position,
                        rotation = state.Rotation, scale = state.Scale, payload = w.ToArraySegment()
                    });
                    spawns++;
                }
                else
                {
                    conn.Send(new EntityStateMessage { netId = link.Id, payload = w.ToArraySegment() });
                    updates++;
                }
            }
            if (spawn) link.BallViews?.Remove(conn);
            link.Views[conn] = state;
        }

        void Destroy(Binding link)
        {
            foreach (var c in link.Views.Keys)
                if (ready.Contains(c) && c.isReady && link.Views[c] != null)
                {
                    c.Send(new ObjectDestroyMessage { netId = link.Id });
                    destroys++;
                }
        }

        public void FinishTransient()
        {
            foreach (var link in transient) Destroy(link);
            transient.Clear();
        }

        public void Dispose() => Close(true);

        public void Close(bool restore)
        {
            if (restore) reuse?.Restore();
            foreach (byte id in controllers.Values) leased.Remove(id);
            controllers.Clear();
            FinishTransient();
            foreach (var link in bindings.Values)
            {
                try
                {
                    if (link.Virtual) { Destroy(link); continue; }
                    if (link.Native == null || link.Native.netId != link.Id) continue;
                    var actual = restore ? WorldSnapshot.Capture(link.Native) : null;
                    foreach (var view in link.Views)
                        if (view.Key.isReady && Observes(link, view.Key) &&
                            (view.Value == null || restore && actual.Changed(view.Value) != 0))
                            Restore(link.Native, view.Key);
                }
                catch (Exception e) { Logger.Error(e.ToString()); }
            }
        }
    }
}
