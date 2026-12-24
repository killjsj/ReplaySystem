using System;
using System.Collections.Generic;
using HarmonyLib;
using LabApi.Features.Wrappers;
using ReplaySystem;
using InventorySystem.Items;
using MapGeneration;
using Mirror;
using VoiceChat.Networking;
using PlayerRoles;
using UnityEngine;

public sealed partial class ServerReplayTest
{
    const string SourceMix = "Mix_Spawn_shootWar_1";
    const string FixedMix = "Mix_Spawn_shootWar_2_1_fixed";
    const int MixSeed = 1896383180;
    AdminToy[] scenery;
    SpawnableCullingParent culling;
    bool bothArmed;
    static ToyConnection toyViewer;
    int secondAnimation;

    sealed class ToyConnection : NetworkConnectionToClient
    {
        public readonly HashSet<byte> Channels = new(), Heard = new();
        public readonly HashSet<uint> Assets = new();
        public readonly HashSet<uint> Terrain = new(), Parents = new();
        public int Packets;
        public Vector3 LampPosition;
        public readonly List<Vector3[]> Lines = new();
        public string Countdown;
        public bool Cleared;
        public ToyConnection() : base(9234) { isReady = isAuthenticated = true; }

        public override void Send(ArraySegment<byte> data, int channelId = 0)
        {
            using var r = NetworkReaderPool.Get(data);
            ushort type = r.ReadUShort();
            if (type == NetworkMessages.GetId<DrawableLine.DrawableLineMessage>())
            {
                r.ReadFloatNullable();
                r.ReadColorNullable();
                Lines.Add(r.ReadArray<Vector3>());
            }
            if (type == NetworkMessages.GetId<DisplayKit.Messages.ConstructCanvasMessage>())
                Countdown = System.Text.Encoding.UTF8.GetString(data.Array, data.Offset, data.Count);
            if (type == NetworkMessages.GetId<DisplayKit.Messages.DestroyCanvasMessage>()) Cleared = true;
            if (type == NetworkMessages.GetId<SpawnMessage>())
            {
                var spawn = r.Read<SpawnMessage>();
                if (!NetworkClient.GetPrefab(spawn.assetId, out var prefab)) return;
                if (prefab.TryGetComponent<AdminToys.AdminToyBase>(out _) ||
                    prefab.TryGetComponent<AdminToys.SpawnableCullingParent>(out _)) Assets.Add(spawn.assetId);
                int end = spawn.payload.Offset + spawn.payload.Count;
                if (prefab.TryGetComponent<AdminToys.PrimitiveObjectToy>(out _)) Terrain.Add(spawn.netId);
                if (prefab.TryGetComponent<AdminToys.LightSourceToy>(out _))
                {
                    LampPosition = spawn.position;
                    Parents.Add(BitConverter.ToUInt32(spawn.payload.Array, end - 4));
                }
                if (prefab.TryGetComponent<AdminToys.SpeakerToy>(out _))
                    Channels.Add(spawn.payload.Array[end - 18]);
            }
            if (type != NetworkMessages.GetId<AudioMessage>()) return;
            byte output = r.ReadByte();
            if (!Channels.Contains(output) || output == 42 || channelId != 1 ||
                r.ReadUShort() != 3 || r.ReadByte() != 248) throw new Exception("Wrong speaker audio");
            Heard.Add(output);
            Packets++;
        }
    }

    Vector3 expectedLamp;
    void ToyModeTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787 || elapsed > 20 && phase != 0) throw new Exception("Toy test timeout " + phase);
        void Start(ToyPlaybackMode mode, bool clip = false)
        {
            if (phase > 4) ReplayApi.Stop(animation);
            toyViewer = new ToyConnection();
            animation = ReplayApi.StartAnimation(label, liveFire: false, toyMode: mode,
                startSeconds: clip ? 1 : 0, speed: clip ? 0 : 1);
            Next(phase + 1);
        }
        void Check(bool ok)
        {
            Log($"Mode step {phase} assets={toyViewer.Assets.Count} speakers={toyViewer.Channels.Count} packets={toyViewer.Packets} lamp={toyViewer.LampPosition}/{expectedLamp} parents={string.Join(",", toyViewer.Parents)}");
            if (!ok || !HasActor(actorKey)) throw new Exception("Toy mode " + phase);
        }
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                platform = PrimitiveObjectToy.Create(SetStart);
                caption = TextToy.Create(SetStart);
                var old = SpeakerToy.Create(SetStart);
                old.ControllerId = 42;
                var hidden = CapybaraToy.Create(SetStart);
                hidden.Base.netIdentity.visible = Visibility.ForceHidden;
                scenery = new AdminToy[] { old, null, hidden };
                gunner = MakeTarget(origin);
                actorKey = gunner.NetworkId;
                Next(1);
                break;
            case 1 when elapsed > .5:
                ReplayApi.StartRecording(label);
                Next(2);
                break;
            case 2 when elapsed > .45:
                scenery[2].Base.netIdentity.visible = Visibility.Default;
                lamp = LightSourceToy.Create(Vector3.up, platform.Transform);
                var added = SpeakerToy.Create(SetStart + Vector3.forward);
                added.ControllerId = 43;
                scenery[1] = added;
                Next(3);
                break;
            case 3 when elapsed > .45:
                var receiver = new NetworkConnectionToClient(232) { isReady = true, isAuthenticated = true };
                foreach (byte ctrl in new byte[] { 42, 43 })
                    receiver.Send(new AudioMessage(ctrl, new byte[] { 248, 255, 254 }, 3), 1);
                Next(4);
                break;
            case 4 when elapsed > 1.1:
                ReplayApi.StopRecording();
                gunner.Despawn();
                expectedLamp = lamp.Transform.position;
                lamp.Destroy();
                caption.Destroy();
                foreach (var toy in scenery) toy.Destroy();
                Start(ToyPlaybackMode.NewOnly);
                break;
            case 5 when elapsed > 1.35:
            case 9 when elapsed > .4:
                Check(toyViewer.Assets.Count == 2 && toyViewer.Parents.Contains(0) &&
                    toyViewer.LampPosition == expectedLamp && toyViewer.Channels.Count == 1 &&
                    toyViewer.Packets == (phase == 5 ? 1 : 0));
                if (phase == 5) { Start(ToyPlaybackMode.Ignore); break; }
                Run("stop");
                toyViewer = null;
                Log("PASS toy modes " + label);
                TestActionList();
                Next(10);
                break;
            case 10 when elapsed > .9:
                var ids = ReplayApi.GetPlaybackIds();
                if (ids.Length != 2 || ReplayApi.RecordingName != label + "_Out" ||
                    !ReplayApi.TryGetPlayback(ids[0], out var firstPlay) ||
                    !ReplayApi.TryGetPlayback(ids[1], out var secondPlay) ||
                    firstPlay.PositionSeconds != secondPlay.PositionSeconds || firstPlay.PositionSeconds <= 0)
                    throw new Exception("Mismatched simultaneous start: " + Run("active"));
                Run("stop");
                Run($"play {label}.take {label}_Out.take 0 delay 0.2");
                Next(11);
                break;
            case 11 when elapsed > .55:
                if (ReplayApi.GetPlaybackIds().Length != 2 || ReplayApi.IsRecording)
                    throw new Exception("Direct multi play failed");
                Run("stop");
                Run("record " + label + "_Delay delay 0.2");
                IdleMode.IdleModeEnabled = true;
                IdleMode.PauseIdleMode = false;
                IdleMode.SetIdleMode(true);
                Next(12);
                break;
            case 12 when elapsed > .5:
                if (!Run("active").Contains("Starting in") || ReplayApi.RecordingName != null)
                    throw new Exception("Delay advanced in idle");
                IdleMode.SetIdleMode(false);
                IdleMode.IdleModeEnabled = false;
                Next(13);
                break;
            case 13 when elapsed > .5:
                if (ReplayApi.RecordingName != label + "_Delay") throw new Exception("Delayed record failed");
                Run("stop");
                Log("PASS action list, countdown, simultaneous playback and recording " + label);
                Disable();
                Application.Quit();
                break;
            case 6 when elapsed > 1.35:
                Check(toyViewer.Assets.Count == 0 && toyViewer.Packets == 0);
                Start(ToyPlaybackMode.All, true);
                break;
            case 7 when elapsed > .4:
                Check(toyViewer.Assets.Count == 5 && toyViewer.Terrain.IsSubsetOf(toyViewer.Parents) &&
                    toyViewer.Channels.Count == 2);
                Start(ToyPlaybackMode.ReuseExisting, true);
                break;
            case 8 when elapsed > .4:
                Check(Run("status").Contains("reusedToys=1") && toyViewer.Channels.Count == 2 &&
                    toyViewer.Parents.Contains(platform.Base.netId));
                Start(ToyPlaybackMode.NewOnly, true);
                break;
        }
    }

    void TestActionList()
    {
        string src = label + ".take";
        Run($"play {src} missing_file.take", false);
        Run("actlist add play " + src + " tracers on livefire off");
        Run("actlist add record " + label + "_Unused");
        Run("actlist remove 2");
        Run("actlist add play " + src);
        Run("actlist add record " + label + "_Out");
        Run("actlist add record Duplicate", false);
        Run("actlist remove 0", false);
        var listing = Run("actlist list");
        if (!listing.Contains("3. record " + label + "_Out") || !listing.Contains("tracers on livefire off"))
            throw new Exception("Action list");
        Run("delay NaN play " + src, false);
        var probe = new ToyConnection();
        NetworkServer.connections.Add(probe.connectionId, probe);
        try
        {
            Run("delay 3 play " + src);
            Run("stop delay");
            if (probe.Countdown?.Contains("3 秒后开始播放") != true || !probe.Cleared)
                throw new Exception("DisplayKit countdown was not sent/removed");
        }
        finally { NetworkServer.connections.Remove(probe.connectionId); }
        Run("actlist start delay 0.45");
        Run("actlist clear");
        if (!Run("active").Contains("Starting in") || ReplayApi.IsRecording || ReplayApi.GetPlaybackIds().Length != 0)
            throw new Exception("Premature start");
    }

    static Dummy MixActor(uint recorded)
    {
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var stage = AccessTools.Field(playback.GetType(), "Stage").GetValue(playback);
        return ((Dictionary<uint, Dummy>)AccessTools.Field(stage.GetType(), "cast").GetValue(stage))[recorded];
    }

    void MixTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787) throw new Exception("Test server only");
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                if (SeedSynchronizer.Seed == MixSeed) throw new Exception("Need a different initial seed");
                var pos = new Vector3(10, 200, 10);
                culling = SpawnableCullingParent.Create(pos, Vector3.one * 10);
                var terrain = PrimitiveObjectToy.Create(pos, culling.Transform);
                scenery = new AdminToy[]
                {
                    terrain, LightSourceToy.Create(pos, terrain.Transform), TextToy.Create(pos),
                    CameraToy.Create(pos), WaypointToy.Create(pos), SpeakerToy.Create(pos),
                    InteractableToy.Create(pos), CapybaraToy.Create(pos), ShootingTargetToy.Create(pos)
                };
                ((SpeakerToy)scenery[5]).ControllerId = 42;
                Run("record " + label);
                Next(10);
                break;
            case 10 when elapsed > .25:
                var audio = new AudioMessage(42, new byte[] { 248, 255, 254 }, 3);
                foreach (int id in new[] { 231, 232 })
                {
                    var receiver = new NetworkConnectionToClient(id) { isReady = true, isAuthenticated = true };
                    receiver.Send(audio, 1);
                    receiver.Send(audio, 1);
                }
                Next(1);
                break;
            case 1 when elapsed > 2.5:
                Run("stop record");
                for (int i = scenery.Length - 1; i >= 0; --i) scenery[i].Destroy();
                culling.Destroy();
                toyViewer = new ToyConnection();
                animation = ReplayApi.StartAnimation(label, liveFire: false, resetSeed: true);
                secondAnimation = ReplayApi.StartAnimation(label, liveFire: false);
                Next(2);
                break;
            case 2 when toyViewer.Packets >= 4 || !ReplayApi.IsPlaying(secondAnimation) || elapsed > 10:
                var toy = Run("status");
                Log($"Toy assets={toyViewer.Assets.Count} channels={toyViewer.Channels.Count} streams={toyViewer.Heard.Count} packets={toyViewer.Packets}");
                if (!toy.Contains("nativeWorld=0 ") || toyViewer.Assets.Count < 10 || toyViewer.Channels.Count != 2 ||
                    toyViewer.Terrain.Count < 2 || !toyViewer.Terrain.IsSubsetOf(toyViewer.Parents) ||
                    toyViewer.Heard.Count != 2 || toyViewer.Packets != 4) throw new Exception("Failed toy playback");
                ReplayApi.Stop(secondAnimation);
                ReplayApi.Stop(animation);
                toyViewer = null;
                Run("record " + label + "_Cast");
                animation = ReplayApi.StartAnimation(SourceMix, startSeconds: 26, endSeconds: 44, speed: 2);
                Next(3);
                break;
            case 3 when PlaybackMilliseconds() > 26300:
                var actor = MixActor(799);
                for (int i = 0; i < 8; i++) actor.AddItem(ItemType.Medkit);
                if (actor.Inventory.UserInventory.Items.Count != 8) throw new Exception("Failed to fill dummy inventory");
                Next(4);
                break;
            case 4 when PlaybackMilliseconds() > 40100:
                var shooter = MixActor(799);
                if (shooter.CurrentItem?.Type != ItemType.GunLogicer || shooter.Inventory.UserInventory.Items.Count != 5 ||
                    Run("status").Contains("fired=0 ")) throw new Exception("Untracked items blocked gun");
                Log("PASS cross-seed animation, all nine first-frame toys + culling parent, cleared 8 extra slots, Logicer equipped");
                Run("stop");
                Next(5);
                animation = ReplayApi.StartAnimation(FixedMix, startSeconds: 32, endSeconds: 101,
                    speed: 0, liveFire: true, resetSeed: true, toyMode: ToyPlaybackMode.ReuseExisting, dummyMode: 1);
                break;
            case 5 when SeedSynchronizer.Seed == MixSeed && elapsed > 1 &&
                AccessTools.Field(typeof(Director), "focus").GetValue(null) != null:
                Round.IsLobbyLocked = true;
                string queuedStatus = Run("status");
                if (!ReplayApi.IsPlaying(animation) || !queuedStatus.Contains(FixedMix + " primary=False") ||
                    !queuedStatus.Contains("dummyMode=1 toyMode=ReuseExisting"))
                    throw new Exception("Missing queued animation");
                Run("speed 4");
                Next(6);
                break;
            case 6:
                if (!ReplayApi.IsPlaying(animation)) throw new Exception("Mix finished early");
                var time = PlaybackMilliseconds();
                if (!bothArmed && time > 44000)
                {
                    var a = MixActor(890);
                    var b = MixActor(799);
                    Log($"Mixed weapons {a.CurrentItem?.Type} and {b.CurrentItem?.Type}");
                    if (a.CurrentItem?.Type != ItemType.GunLogicer || b.CurrentItem == null) throw new Exception("Empty hand");
                    bothArmed = true;
                }
                if (time < 98200) break;
                var status = Run("status");
                if (!bothArmed || !status.Contains("shots=396 ") || !status.Contains("fired=396 ") ||
                    !status.Contains("gunSounds=396 ")) throw new Exception("Mixed firing counts");
                Log("PASS resetSeed round restart, automatic resume and 396 equipped shots");
                Run("stop");
                Disable();
                Application.Quit();
                break;
        }
    }
}
