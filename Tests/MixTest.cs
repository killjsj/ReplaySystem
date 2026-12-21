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
        public ToyConnection() : base(9234) { isReady = isAuthenticated = true; }

        public override void Send(ArraySegment<byte> data, int channelId = 0)
        {
            using var r = NetworkReaderPool.Get(data);
            ushort type = r.ReadUShort();
            if (type == NetworkMessages.GetId<SpawnMessage>())
            {
                var spawn = r.Read<SpawnMessage>();
                if (!NetworkClient.GetPrefab(spawn.assetId, out var prefab)) return;
                if (prefab.TryGetComponent<AdminToys.AdminToyBase>(out _) ||
                    prefab.TryGetComponent<AdminToys.SpawnableCullingParent>(out _)) Assets.Add(spawn.assetId);
                int end = spawn.payload.Offset + spawn.payload.Count;
                if (prefab.TryGetComponent<AdminToys.PrimitiveObjectToy>(out _)) Terrain.Add(spawn.netId);
                if (prefab.TryGetComponent<AdminToys.LightSourceToy>(out _))
                    Parents.Add(BitConverter.ToUInt32(spawn.payload.Array, end - 4));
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
