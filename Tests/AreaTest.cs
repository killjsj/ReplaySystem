using System;
using System.IO;
using System.Linq;
using System.Text;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Features.Wrappers;
using PlayerRoles;
using ReplaySystem;
using UnityEngine;

public sealed partial class ServerReplayTest
{
    uint outsideKey;
    int recordedPid;
    int frozenAt;
    void AreaTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787 || phase > 0 && elapsed > 15) throw new Exception("Area test timeout " + phase);
        const string box = " area 16 90 14 8 40 6";
        var outside = origin + Vector3.right * 10;
        switch (phase)
        {
            case 0:
                IdleMode.IdleModeEnabled = false;
                Round.IsLobbyLocked = true;
                gunner = MakeTarget(origin);
                actorKey = gunner.NetworkId;
                victim = MakeTarget(outside);
                outsideKey = victim.NetworkId;
                platform = PrimitiveObjectToy.Create(origin);
                caption = TextToy.Create(outside);
                Next(1);
                break;
            case 1 when elapsed > .8:
                gunner.Position = origin;
                victim.Position = outside;
                Run("record " + label + " area 0 0 0 0 0 0", false);
                recordedPid = gunner.ReferenceHub.PlayerId;
                Run("record " + label + box + " area 28 40 6 36 90 14");
                Next(2);
                break;
            case 2 when elapsed > 1.1:
                gunner.Position = outside;
                victim.Position = origin;
                Next(3);
                break;
            case 3 when elapsed > 1.1:
                Run("stop record");
                string file = Path.Combine(LabApi.Loader.Features.Paths.PathManager.Configs.FullName, "ReplaySystem", "Replays", label);
                using (var take = new Take(file + ".take"))
                {
                    if (take.Region == null || take.Region.Length != 12 || take.Region[0] != 8 || File.Exists(file + ".npr"))
                        throw new Exception("Bad area metadata");
                    var initial = take.Read(0);
                    if (take.TimeAt(0) != 0 || BitConverter.ToUInt16(initial, 0) != 1 || BitConverter.ToUInt32(initial, 2) != actorKey)
                        throw new Exception("Missing in-area actor at 0 ms");
                    foreach (var key in new[] { actorKey, outsideKey })
                    {
                        var bytes = take.Read(take.IndexAt(key == actorKey ? 550 : 1650));
                        if (BitConverter.ToUInt16(bytes, 0) != 1 || BitConverter.ToUInt32(bytes, 2) != key)
                            throw new Exception("Outside actor in recording");
                    }
                }
                IdleMode.IdleModeEnabled = false;
                gunner.Despawn();
                victim.Despawn();
                Run("play " + label + " area 100 100 100 110 110 110", false);
                Run("play " + label + " 0.4");
                Next(4);
                break;
            case 4 when PlaybackMilliseconds() >= 600:
                if (!HasActor(actorKey) || HasActor(outsideKey)) throw new Exception("Initial cast");
                var actor = Player.List.Single(ReplayApi.IsReplayActor);
                if (!ReplayApi.TryGetActorInfo(actor, out var info) || info.PlayerId != recordedPid || info.NetId != actorKey ||
                    info.Health == null || info.Role != RoleTypeId.ClassD) throw new Exception("Actor info: " + info?.PlayerId);
                var query = new PlayerRequestedRaPlayerInfoEventArgs(new RemoteAdmin.PlayerCommandSender(actor.ReferenceHub), actor.ReferenceHub,
                    false, false, new StringBuilder("Dummy"), new StringBuilder("live"), new StringBuilder("live"), new StringBuilder("live"));
                LabApi.Events.Handlers.PlayerEvents.OnRequestedRaPlayerInfo(query);
                if (query.PlayerIdBuilder.ToString() != recordedPid.ToString() || query.UserIdBuilder.Length != 0 ||
                    query.IpBuilder.Length != 0 || !query.InfoBuilder.ToString().StartsWith("$1 ") ||
                    query.InfoBuilder.ToString().Contains("Position:")) throw new Exception("RA recorded identity " + query.InfoBuilder);
                Log("PASS RA identity and permissions");
                Next(5);
                break;
            case 5 when PlaybackMilliseconds() >= 1550:
                if (HasActor(actorKey) || !HasActor(outsideKey)) throw new Exception("Cast did not cross area boundary");
                Run("stop");
                Run("play " + label + " area 8 40 6 10 90 14");
                Next(6);
                break;
            case 6 when elapsed > .45:
                if (HasActor(actorKey) || HasActor(outsideKey)) throw new Exception("Playback clip");
                Run("stop");
                gunner = Dummy.Spawn("Driver");
                victim = Dummy.Spawn("Camera");
                gunner.SetRole(RoleTypeId.DrivableChaosCar, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.All);
                victim.SetRole(RoleTypeId.Scp079, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.All);
                Next(7);
                break;
            case 7 when elapsed > 1:
                ReplayApi.StartRecording(label + "_Roles");
                Next(8);
                break;
            case 8 when elapsed > .7:
                Run("stop");
                gunner.Despawn();
                victim.Despawn();
                ReplayApi.StartAnimation(label + "_Roles", Vector3.one * -5000, Vector3.one * 5000);
                animation = ReplayApi.StartAnimation(label, new ReplayOptions {
                    Areas = new[] { new Bounds(origin, Vector3.one * 6), new Bounds(origin + Vector3.right * 20, Vector3.one * 6) },
                    Speed = 0, LiveFire = false, DummyMode = DummyPlaybackMode.Damageable
                });
                if (!ReplayApi.TryGetPlayback(animation, out var status) || !status.Paused || status.Areas.Length != 2 ||
                    status.LiveFire || status.DummyMode != DummyPlaybackMode.Damageable || !ReplayApi.Seek(animation, .25) ||
                    !ReplayApi.SetSpeed(animation, 1) || !ReplayApi.SetLoop(animation, true) || !ReplayApi.Pause(animation))
                    throw new Exception("Playback API");
                ReplayApi.StartRecording(label + "_Idle", status.Areas);
                IdleMode.IdleModeEnabled = true;
                IdleMode.PauseIdleMode = false;
                IdleMode.SetIdleMode(true);
                if (!ReplayApi.IsIdle || ReplayApi.IsRecording) throw new Exception("Idle enter");
                frozenAt = ReplayApi.GetPlaybackIds().First(id => id != animation);
                Next(9);
                break;
            case 9 when elapsed > .4:
                if (!ReplayApi.TryGetPlayback(frozenAt, out var frozen) || frozen.PositionSeconds != 0)
                    throw new Exception("Playback advanced during idle");
                IdleMode.SetIdleMode(false);
                if (ReplayApi.IsIdle || !ReplayApi.IsRecording || !ReplayApi.TryGetPlayback(animation, out var paused) ||
                    !paused.Paused || !ReplayApi.Resume(animation)) throw new Exception("Idle resume");
                Next(10);
                break;
            case 10 when elapsed > .35:
                if (!ReplayApi.TryGetPlayback(animation, out var resumed) || resumed.PositionSeconds <= .25)
                    throw new Exception("Playback failed to resume");
                Run("stop");
                Log("PASS multi-area, controls and idle");
                Log("PASS area " + label);
                Disable();
                Application.Quit();
                break;
        }
    }
}
