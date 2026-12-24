using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using UnityEngine;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using PlayerRoles.ChaosCar;
using PlayerRoles.PlayableScps.Scp079;
using PlayerRoles.FirstPersonControl;
using RelativePositioning;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers;

namespace ReplaySystem
{
    // Full, receiver-independent counterpart to per-client FpcPositionMessage deltas.
    internal static class StageWriter
    {
        internal static Transform CarBody(ChaosCarRole car) =>
            car.ThirdpersonInstance != null ? car.ThirdpersonInstance.transform :
            car.FirstpersonInstance != null ? car.FirstpersonInstance.transform : null;

        internal static bool TryPose(Player p, out Vector3 position, out Vector3 angles)
        {
            if (p.RoleBase is ChaosCarRole car)
            {
                var body = CarBody(car);
                if (body != null)
                {
                    position = body.position;
                    angles = body.eulerAngles;
                    return true;
                }
            }
            if (p.RoleBase is Scp079Role scp && scp.CurrentCameraSync != null &&
                scp.CurrentCameraSync.TryGetCurrentCamera(out var camera) && camera != null && camera.CameraAnchor != null)
            {
                position = camera.CameraAnchor.position;
                angles = camera.CameraAnchor.eulerAngles;
                return true;
            }
            position = angles = Vector3.zero;
            return false;
        }

        public static void Write(NetworkWriter w, Door[] doors)
        {
            int start = w.Position;
            w.WriteUShort(0);
            ushort count = 0;
            foreach (var p in Player.List)
            {
                if (p.IsHost || p.IsDestroyed || p.IsPrefab || p.NetworkId == 0) continue;
                var area = Director.RecordingArea;
                if (p.Role == RoleTypeId.Destroyed || area?.Contains(p.ReferenceHub) == false) continue;
                if (!(p.RoleBase is IFpcRole role) || !role.FpcModule.ModuleReady)
                {
                    bool waiting = p.Role == RoleTypeId.None || p.RoleBase is IFpcRole;
                    if (waiting && !p.IsDummy && !p.IsReady) continue;
                    if (!waiting) Director.Actions.Add(p);
                    // Keep spectators from join through respawn, including silent dummies.
                    count++;
                    w.WriteUInt(p.NetworkId);
                    w.WriteSByte((sbyte)(waiting ? RoleTypeId.Spectator : p.Role));
                    bool located = TryPose(p, out var position, out var angles);
                    w.WriteVector3(position);
                    w.WriteFloat(angles.y);
                    w.WriteFloat(Mathf.DeltaAngle(0, angles.x));
                    w.WriteByte(located ? (byte)1 : (byte)0);
                    w.WriteByte(0);
                    continue;
                }
                var f = role.FpcModule;
                var motion = Motion.Get(p.NetworkId, f);
                if (area?.Contains(motion.Position) == false) continue;
                Director.Actions.Add(p);
                count++;
                w.WriteUInt(p.NetworkId);
                w.WriteSByte((sbyte)p.Role);
                w.WriteVector3(motion.Position);
                w.WriteFloat(motion.Yaw);
                w.WriteFloat(motion.Pitch);
                w.WriteByte(motion.Flags);
                w.WriteByte((byte)EmotionSync.GetEmotionPreset(p.ReferenceHub));
            }
            int end = w.Position;
            w.Position = start;
            w.WriteUShort(count);
            w.Position = end;
            w.WriteInt(doors.Length);
            for (int i = 0; i < doors.Length; i += 8)
            {
                byte mask = 0;
                for (int j = 0; j < 8 && i + j < doors.Length; j++)
                    if (!doors[i+j].IsDestroyed && doors[i+j].IsOpened && Director.RecordingArea?.Contains(doors[i+j].Position) != false) mask |= (byte)(1 << j);
                w.WriteByte(mask);
            }
        }
    }

    internal sealed class Stage : IDisposable
    {
        readonly Dictionary<uint, Dummy> cast = new();
        readonly Dictionary<uint, ActorLife> lives = new();
        public int DummyMode { get; set; }
        public ToyPlaybackMode ToyMode { get; }
        readonly Dictionary<Door, bool> changed = new();
        readonly List<uint> missing = new();
        readonly Door[] doors;
        readonly bool matchesLayout;
        const int MaxCatchUpFrames = 16;
        int skippedTicks;
        Frame current = new(), following = new();

        readonly ItemStage items;
        readonly ItemBaseline baseline = new();
        readonly WorldStage world = new();
        readonly ContactTrack contacts = new();
        readonly IdentityMap identities = new();
        readonly SceneTrack scene;
        bool refreshScene;
        readonly RecordedPlayers recordedPlayers = new();

        internal bool ActorInfo(ReferenceHub hub, Take take, out ReplayActorInfo info)
        {
            info = null;
            foreach (var pair in cast)
            {
                if (pair.Value.IsDestroyed || pair.Value.ReferenceHub != hub ||
                    !current.Actors.TryGetValue(pair.Key, out var pose)) continue;
                current.Items.Players.TryGetValue(pair.Key, out var frame);
                info = new ReplayActorInfo
                {
                    NetId = pair.Key, Nickname = frame?.Name, Role = pose.Role, Position = pose.Position,
                    Health = frame?.Health, ArtificialHealth = frame?.Ahp, HumeShield = frame?.Shield, Flags = frame?.Flags
                };
                try { recordedPlayers.Fill(take, current.Index, info); }
                catch (Exception ex) { recordedPlayers.Disable(ex); }
                return true;
            }
            return false;
        }

        public bool Owns(ReferenceHub hub) => cast.Values.Any(a => !a.IsDestroyed && a.ReferenceHub == hub);
        public ReplayArea Area { get; }
        public bool Primary { get; private set; }
        public bool Animation { get; }
        public bool LiveFire { get; set; } = true;
        public bool Tracers { get => items.Shots.Visible; set => items.Shots.Visible = value; }
        public bool RestoreOnStop { get; set; } = true;
        public int Fired => items.Fired;
        public RpcTrack Events { get; private set; }
        readonly VoicePlayback voice = new();
        internal readonly ActionStage Actions = new();
        double rate = 1, previousTime = -1;
        int end, clipStart;
        bool playAudio;
        public string Stats => $"tracers={Tracers} drawnRays={items.Shots.Drawn} replayedRays={items.Shots.Replayed} " +
            $"voice={voice.Enabled} voiceMessages={voice.Messages} deliveries={voice.Deliveries} " +
            $"announcements={scene.Announcements} waveEvents={scene.Waves} sceneUpdates={scene.Updates} subtitles={scene.Subtitles} doorLayoutMatch={matchesLayout} skippedTicks={skippedTicks} nativePickups={items.NativeCount} copies={items.CopyCount} {world.Stats} {contacts.Stats} {Actions.Stats}";

        public void Restart()
        {
            Events = new RpcTrack(Events.Label) { LogMappings = Events.LogMappings, Seen = Events.Seen };
            presented = -1;
            previousTime = -1;
            seeks = 0;
            skippedTicks = 0;
            items.ResetFireCount();
        }

        public void ToggleVoice(Timeline timeline, bool enabled)
        {
            if (voice.Enabled != enabled) voice.Reset(timeline.Position, timeline.Speed, enabled);
        }
        long seeks;
        int presented = -1;

        public Stage(Door[] sceneDoors, bool matchesLayout, Take take, bool primary, string label, string rawPath, bool animation, ToyPlaybackMode toyMode, ReplayArea area)
        {
            Area = current.Area = following.Area = world.Area = Actions.Impacts.Area = contacts.Area = area;
            this.matchesLayout = matchesLayout;
            doors = sceneDoors;
            if (!matchesLayout) LabApi.Features.Console.Logger.Warn("Door layout changed. Skipping indexed door states.");
            Events = new RpcTrack(label);
            scene = new SceneTrack(take, rawPath);
            Animation = animation;
            ToyMode = toyMode;
            Primary = primary;
            if (primary && Area == null) identities.IndexScene(ToyMode);
            if (!primary || toyMode != ToyPlaybackMode.All)
            {
                // Only the oldest track owns shared scenery. Later tracks add
                // their cast, carried items, new drops and newly spawned effects.
                current.Load(take, 0, baseline);
                if (current.Items.HasWorld) world.Overlay(take, current.Items.World, animation, toyMode, primary);
            }
            items = new ItemStage(primary ? null : new HashSet<uint>(current.Items.Ground.Keys), animation) { Area = Area };
        }

        public void Promote()
        {
            if (Area == null) identities.IndexScene(ToyMode);
            items.Promote();
            world.Promote();
            Primary = true;
        }

        static int Quantize(float value) => Mathf.RoundToInt(value * 100f);

        public static Door[] Doors() => Door.List.Where(d => !d.IsDestroyed && !d.IsPrefab)
            .OrderBy(d => Quantize(d.Position.x)).ThenBy(d => Quantize(d.Position.z))
            .ThenBy(d => Quantize(d.Position.y)).ThenBy(d => d.DoorName).ThenBy(d => d.NameTag, StringComparer.Ordinal)
            .ToArray();

        public static uint Layout(Door[] doors)
        {
            uint hash = 2166136261;
            foreach (var d in doors)
            {
                Vector3 pos = d.Position;
                hash = unchecked((hash ^ (uint)Quantize(pos.x)) * 16777619);
                hash = unchecked((hash ^ (uint)Quantize(pos.y)) * 16777619);
                hash = unchecked((hash ^ (uint)Quantize(pos.z)) * 16777619);
                hash = unchecked((hash ^ (uint)d.DoorName) * 16777619);
            }
            return hash;
        }

        struct Pose
        {
            public RoleTypeId Role;
            public Vector3 Position;
            public float Yaw, Pitch;
            public byte Flags;
            public EmotionPresetType Emotion;
        }

        sealed class Frame
        {
            public ReplayArea Area;
            public int Index = -1;
            public readonly Dictionary<uint, Pose> Actors = new();
            public byte[] Doors;
            public readonly ItemFrame Items = new();

            public void AddSpectator(uint id)
            {
                if (!Actors.ContainsKey(id)) Actors.Add(id, new Pose { Role = RoleTypeId.Spectator });
            }

            public void Load(Take take, int index, ItemBaseline baseline)
            {
                if (index == Index) return;
                using var r = NetworkReaderPool.Get(new ArraySegment<byte>(take.Read(index)));
                Actors.Clear();
                int count = r.ReadUShort();
                for (int i = 0; i < count; i++)
                {
                    uint id = r.ReadUInt();
                    var pose = new Pose
                    {
                        Role = (RoleTypeId)r.ReadSByte(),
                        Position = r.ReadVector3(),
                        Yaw = r.ReadFloat(),
                        Pitch = r.ReadFloat(),
                        Flags = r.ReadByte(),
                        Emotion = (EmotionPresetType)r.ReadByte()
                    };
                    if (!(pose.Position.sqrMagnitude < 1e12f && Math.Abs(pose.Yaw) < 1e6f &&
                          Math.Abs(pose.Pitch) < 1e6f)) throw new InvalidDataException("Invalid actor pose");
                    if (Area == null || (pose.Role != RoleTypeId.Spectator && pose.Role != RoleTypeId.Overwatch &&
                        pose.Role != RoleTypeId.Filmmaker && ((pose.Role != RoleTypeId.Scp079 &&
                        pose.Role != RoleTypeId.DrivableChaosCar) || pose.Flags != 0) && Area.Contains(pose.Position))) Actors.Add(id, pose);
                }
                int total = r.ReadInt();
                if (total < 0 || total > 65535 || r.Remaining < (total + 7) / 8)
                    throw new InvalidDataException("Invalid door data");
                Doors = r.ReadBytes((total + 7) / 8);
                Items.Load(r, index, take, baseline);
                if (Area != null)
                    foreach (var id in Items.Ground.Where(pair => !Area.Contains(pair.Value.Position)).Select(pair => pair.Key).ToArray())
                        Items.Ground.Remove(id);
                Index = index;
            }
        }

        public void Apply(Take take, Timeline timeline)
        {
            int index = take.IndexAt((int)timeline.Position);
            bool seek = timeline.Seeks != seeks;
            bool wrapped = timeline.Wrapped;
            bool start = presented < 0;
            if (start || wrapped) foreach (var life in lives.Values) life.Reset();
            refreshScene = seek || start || wrapped || rate != timeline.Speed;
            if (refreshScene) Actions.Reset();
            clipStart = timeline.Start;
            end = timeline.End;
            int first = take.IndexAt(timeline.Start);
            int from = start || wrapped ? first : presented + 1;
            int tail = wrapped && !start ? take.IndexAt(end) : presented;
            long crossed = (long)tail - presented + index - from + 1;
            // Never run a whole long take on Unity's main thread in a single update.
            bool skip = !timeline.Reverse && !seek && (timeline.MultipleLoops || crossed > MaxCatchUpFrames);
            if (skip) skippedTicks++;
            bool events = !timeline.Reverse && !seek && !skip;
            bool change = (rate < 0) != timeline.Reverse;
            bool running = !timeline.Paused || timeline.Finished;
            world.ResetBalls = refreshScene || skip || running != playAudio;
            playAudio = running;
            double origin = seek ? timeline.LastSeek : start ? (timeline.Reverse ? end : clipStart) : previousTime;
            if (seek || start || change) voice.Reset(origin, timeline.Speed, voice.Enabled);
            else if (rate != timeline.Speed) voice.SetSpeed(timeline.Speed);
            rate = timeline.Speed;
            if (playAudio && (timeline.Reverse || skip))
            {
                int upper = Math.Min(take.FrameCount - 1, take.IndexAt(end) + 1);
                int initial = take.IndexAt((int)origin);
                if (timeline.Reverse) initial = Math.Min(upper, initial + 1);
                if (wrapped)
                {
                    voice.Cross(take, initial, timeline.Reverse ? first : upper, timeline.Reverse ? clipStart : end);
                    voice.Play(cast, timeline.Reverse ? clipStart : end, true);
                    voice.Reset(timeline.Reverse ? end : clipStart, rate, voice.Enabled);
                    initial = timeline.Reverse ? upper : first;
                }
                voice.Cross(take, initial, timeline.Reverse ? index : Math.Min(upper, index + 1),
                    timeline.Reverse ? clipStart : end);
            }

            // Reverse reconstructs snapshots only. Forward events fire again on
            // the next crossing, never as a side effect of restoring a pose.
            if (events && wrapped)
            {
                for (int i = presented + 1; !start && i <= tail; i++)
                    Present(take, i, take.TimeAt(i), true);
                if (playAudio && !start) voice.Play(cast, end, true);
                voice.Reset(timeline.Start, rate, voice.Enabled);
            }
            if (events)
                for (int i = from; i < index; i++)
                    Present(take, i, take.TimeAt(i), take.TimeAt(i) >= timeline.Start);
            Present(take, index, timeline.Position, events && index >= from && take.TimeAt(index) >= timeline.Start);
            previousTime = timeline.Position;
            presented = index;
            seeks = timeline.Seeks;
        }

        void Present(Take take, int index, double time, bool emit)
        {
            if (index == following.Index || index + 1 == current.Index) (current, following) = (following, current);
            current.Load(take, index, baseline);
            try { recordedPlayers.Observe(index, current.Items.Sync); }
            catch (Exception ex) { recordedPlayers.Disable(ex); }
            identities.BeginFrame();
            identities.Time = current.Items.Clock;
            // Stock client countdowns only run forwards. Keep their timestamps finite.
            identities.Speed = Math.Max(Math.Abs(rate), 1e-12);
            float t = 0;
            if (index + 1 < take.FrameCount)
            {
                int gap = take.TimeAt(index + 1) - take.TimeAt(index);
                following.Load(take, index + 1, baseline);
                if (gap > 0 && gap <= 250)
                {
                    t = Mathf.Clamp01((float)((time - take.TimeAt(index)) / gap));
                }
            }

            if (Area == null) scene.Supplement(take.TimeAt(index), current.Items.Players, current.AddSpectator);
            foreach (var pair in current.Actors)
            {
                uint id = pair.Key;
                var pose = pair.Value;
                if (!lives.TryGetValue(id, out var life)) lives[id] = life = new ActorLife(this);
                current.Items.Players.TryGetValue(id, out var frame);
                bool newRole = life.Update(pose.Role, frame);
                if (life.Dead)
                {
                    identities.Suppress(id);
                    continue;
                }
                var pos = pose.Position;
                float yaw = pose.Yaw, pitch = pose.Pitch;
                // Cut on a teleport, spawn, or role change. Blend ordinary motion even in slow motion.
                if (t > 0 && following.Actors.TryGetValue(id, out var next) && next.Role == pose.Role &&
                    (next.Position - pos).sqrMagnitude < 9f)
                {
                    pos = Vector3.Lerp(pos, next.Position, t);
                    yaw = Mathf.LerpAngle(yaw, next.Yaw, t);
                    pitch = Mathf.Lerp(pitch, next.Pitch, t);
                }
                var role = pose.Role;
                var emotion = pose.Emotion;
                byte flags = pose.Flags;
                if (!cast.TryGetValue(id, out var actor) || actor.IsDestroyed)
                {
                    cast[id] = actor = Dummy.Spawn("Replay " + id);
                    life.Bind(actor);
                }
                identities.Bind(id, actor.ReferenceHub.netIdentity);
                if (actor.Role != role || newRole)
                {
                    items.Release(actor);
                    Actions.Release(actor);
                    bool died = emit && actor.IsAlive && role == RoleTypeId.Spectator &&
                        frame != null && frame.Died;
                    if (died) Actions.Deaths++;
                    actor.SetRole(role, died ? RoleChangeReason.Died : RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                }
                if (actor.RoleBase is ChaosCarRole car && flags != 0 && StageWriter.CarBody(car) is Transform body)
                {
                    body.SetPositionAndRotation(pos, Quaternion.Euler(pitch, yaw, 0));
                    continue;
                }
                if (!(actor.RoleBase is IFpcRole activeRole)) continue;
                var f = activeRole.FpcModule;
                if (!f.ModuleReady) continue;
                if (EmotionSync.GetEmotionPreset(actor.ReferenceHub) != emotion)
                    actor.ReferenceHub.ServerSetEmotionPreset(emotion);
                f.Motor.ReceivedPosition = new RelativePosition(pos);
                f.Position = pos;
                f.MouseLook.CurrentHorizontal = yaw;
                f.MouseLook.CurrentVertical = pitch;
                f.CurrentMovementState = (PlayerMovementState)(flags & 31);
                f.IsGrounded = (flags & 128) != 0;
            }
            missing.Clear();
            foreach (uint id in cast.Keys)
                if (!current.Actors.ContainsKey(id) || lives[id].Dead) missing.Add(id);
            foreach (uint id in missing)
            {
                lives[id].Unbind();
                if (!current.Actors.ContainsKey(id)) lives.Remove(id);
                items.Release(cast[id]);
                Actions.Release(cast[id]);
                if (!cast[id].IsDestroyed) cast[id].Despawn();
                cast.Remove(id);
            }
            Actions.Impacts.Enabled = LiveFire && playAudio && rate > 0;
            Actions.Impacts.Primary = Primary || Animation;
            items.FireEnabled = Actions.Impacts.Enabled && emit;
            if (current.Items.HasWorld) world.MoveToys(take, index, current.Items.World);
            if (ToyMode == ToyPlaybackMode.ReuseExisting && emit && playAudio && rate > 0)
                contacts.Play(current.Items, cast, world, items, changed, Events);
            items.Apply(current.Items, cast, identities, Events, emit);
            foreach (var pair in current.Items.Players)
                if (cast.TryGetValue(pair.Key, out var actor) && !actor.IsDestroyed) pair.Value.Apply(actor, lives[pair.Key]);
            world.DedicatedClocks = current.Items.Scene.Count != 0;
            if (current.Items.HasWorld)
            {
                world.Apply(take, index, current.Items.World, identities, emit);
                world.PlayBalls(current.Items.Balls, identities, index, (time - take.TimeAt(index)) / 1000d, playAudio ? rate : 0, Actions.Impacts.Enabled && emit);
            }
            if (Area == null && (Primary || Animation))
            {
                scene.Apply(current.Items, take.TimeAt(index), emit, refreshScene || world.ClockChanged, Events, Animation);
                if (Primary && current.Items.Scene.Count == 0) world.RestoreRecordedKnob(scene);
                Actions.Impacts.Gas(scene.Decontaminating);
                refreshScene = false;
            }
            Actions.Play(current.Items.States, cast, items, identities, Events);
            if (emit) Actions.Play(current.Items.Actions, cast, items, identities, Events,
                playAudio && rate > 0 ? world : null);
            if (emit) Events.Play(current.Items.Events, identities, items, Area == null && (Primary || Animation) ? Actions.Impacts : null, Animation && Area == null);
            world.FinishTransient();
            if (playAudio)
            {
                if (rate > 0)
                {
                    voice.Read(index, current.Items.Voice, end);
                    if (index + 1 < take.FrameCount) voice.Read(index + 1, following.Items.Voice, end);
                }
                voice.Play(cast, time, rate < 0 ? time <= clipStart : time >= end);
            }
            if (!Primary || !matchesLayout || current.Doors.Length != (doors.Length + 7) / 8) return;
            for (int i = 0; i < doors.Length; i++)
            {
                byte mask = current.Doors[i / 8];
                var door = doors[i];
                bool open = (mask & (1 << (i % 8))) != 0;
                if (door.IsDestroyed || Area?.Contains(door.Position) == false || door.IsOpened == open) continue;
                if (!changed.ContainsKey(door)) changed.Add(door, door.IsOpened);
                door.IsOpened = open;
            }
        }

        public void Dispose()
        {
            Actions.Impacts.Gas(false);
            try { world.Close(RestoreOnStop); }
            catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
            try { if (Area == null && Primary && RestoreOnStop) scene.Restore(); }
            catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
            try { voice.Dispose(); }
            catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
            try { items.Dispose(); }
            catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
            foreach (var life in lives.Values) life.Unbind();
            foreach (var actor in cast.Values)
                try { if (!actor.IsDestroyed) actor.Despawn(); }
                catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
            if (!RestoreOnStop) return;
            foreach (var pair in changed)
                try { if (!pair.Key.IsDestroyed) pair.Key.IsOpened = pair.Value; }
                catch (Exception e) { LabApi.Features.Console.Logger.Error(e.ToString()); }
        }
    }
}
