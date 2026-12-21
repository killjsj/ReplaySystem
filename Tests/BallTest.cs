using System;
using HarmonyLib;
using InventorySystem;
using InventorySystem.Items;
using InventorySystem.Items.Pickups;
using InventorySystem.Items.ThrowableProjectiles;
using Mirror;
using RelativePositioning;
using ReplaySystem;
using UnityEngine;

public sealed partial class ServerReplayTest
{
    Scp018Projectile ball;
    Vector3 flyby;
    static BallObserver ballViewer;
    sealed class BallObserver : NetworkConnectionToClient
    {
        public BallObserver() : base(9235) { isReady = isAuthenticated = true; }
        public int Count, Spawns;
        public uint Ball;
        double last;
        public override void Send(ArraySegment<byte> data, int channelId = 0)
        {
            using var r = NetworkReaderPool.Get(data);
            ushort type = r.ReadUShort();
            if (type == NetworkMessages.GetId<SpawnMessage>())
            {
                var spawn = r.Read<SpawnMessage>();
                if (NetworkClient.GetPrefab(spawn.assetId, out var prefab) && prefab.TryGetComponent<Scp018Projectile>(out _))
                {
                    Spawns++;
                    Ball = spawn.netId;
                    last = 0;
                }
            }
            if (type != NetworkMessages.GetId<RpcMessage>()) return;
            var rpc = r.Read<RpcMessage>();
            if (rpc.functionHash != unchecked((ushort)1041392993)) return;
            using var payload = NetworkReaderPool.Get(rpc.payload);
            using var point = NetworkReaderPool.Get(payload.ReadArraySegmentAndSize());
            if (point.Remaining != 19) return;
            double at = point.ReadDouble();
            var pos = point.ReadRelativePosition();
            float speed = point.ReadFloat();
            if (rpc.netId != Ball || at <= last || at <= NetworkTime.time || pos.WaypointId == 0 ||
                float.IsNaN(speed) || point.Remaining != 0) throw new Exception($"Invalid bounce net={rpc.netId}/{Ball} at={at} prev={last} now={NetworkTime.time} WP={pos.WaypointId} speed={speed} left={point.Remaining}");
            last = at;
            Count++;
        }
    }

    void BallTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787 || phase > 0 && elapsed > 10) throw new Exception("Ball timeout " + phase);
        if (phase == 2 && elapsed < 1.1f) flyby = ball.transform.position;
        switch (phase)
        {
            case 0:
                IdleMode.IdleModeEnabled = false;
                LabApi.Features.Wrappers.Round.IsLobbyLocked = true;
                foreach (var dir in new[] { Vector3.left, Vector3.right, Vector3.up, Vector3.down, Vector3.forward, Vector3.back })
                {
                    var wall = new GameObject("Bounce wall").AddComponent<BoxCollider>();
                    wall.transform.position = origin + dir * 2.5f;
                    wall.size = Vector3.one * 6 - new Vector3(Math.Abs(dir.x), Math.Abs(dir.y), Math.Abs(dir.z)) * 5;
                }
                ReplayApi.StartRecording(label);
                Next(1);
                break;
            case 1 when elapsed > .25:
                if (!InventoryItemLoader.TryGetItem<ThrowableItem>(ItemType.SCP018, out var source)) throw new Exception("No 018");
                ball = (Scp018Projectile)UnityEngine.Object.Instantiate(source.Projectile, origin, Quaternion.identity);
                ball.NetworkInfo = new PickupSyncInfo(ItemType.SCP018, .5f, 913, false);
                ball.Network_syncTargetTime = NetworkTime.time + 10;
                NetworkServer.Spawn(ball.gameObject);
                ((PickupStandardPhysics)ball.PhysicsModule).Rb.linearVelocity = new Vector3(17, 3, 2);
                AccessTools.Method(typeof(Scp018Projectile), "SetupModule").Invoke(ball, null);
                Log($"018 spawned {ball.netId} asset {ball.netIdentity.assetId} waypoint {new RelativePosition(origin).WaypointId}");
                Next(2);
                break;
            case 2 when elapsed > 2.6:
                NetworkServer.Destroy(ball.gameObject);
                Next(3);
                break;
            case 3 when elapsed > .25:
                ReplayApi.StopRecording();
                victim = MakeTarget(flyby);
                Next(6);
                break;
            case 6 when elapsed > .55:
                victim.Position = flyby;
                victim.IsGodModeEnabled = false;
                victim.DisableEffect<CustomPlayerEffects.SpawnProtected>();
                victim.Health = 100;
                ballViewer = new BallObserver();
                animation = ReplayApi.StartAnimation(label, liveFire: true);
                Next(4);
                break;
            case 4 when elapsed > 1.8:
                Log($"018 first pass spawns={ballViewer.Spawns} bounces={ballViewer.Count}");
                Run("status");
                Log("018 live target HP " + victim.Health + " at " + flyby);
                if (victim.IsAlive && victim.Health >= 100) throw new Exception("No 018 flyby damage");
                ReplayApi.SetLiveFire(animation, false);
                if (ballViewer.Count < 4) throw new Exception("Missing bounces");
                ballViewer.Count = 0;
                ReplayApi.Seek(animation, .65);
                ReplayApi.SetSpeed(animation, 1.5);
                Next(5);
                break;
            case 5 when elapsed > .8:
                if (ballViewer.Count < 3 || ballViewer.Spawns < 2) throw new Exception("Failed to restart bounce stream");
                ReplayApi.Stop(animation);
                Log($"PASS 018 seek spawns={ballViewer.Spawns} bounces={ballViewer.Count}");
                ballViewer = null;
                Disable();
                Application.Quit();
                break;
        }
    }
}
