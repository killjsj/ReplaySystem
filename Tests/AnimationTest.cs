using System;
using System.Linq;
using CustomPlayerEffects;
using HarmonyLib;
using InventorySystem.Items;
using InventorySystem;
using ThrowableItem = InventorySystem.Items.ThrowableProjectiles.ThrowableItem;
using InventorySystem.Items.Pickups;
using InventorySystem.Items.ThrowableProjectiles;
using Mirror;
using LightContainmentZoneDecontamination;
using InventorySystem.Items.Firearms;
using InventorySystem.Items.Firearms.Modules;
using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.Visibility;
using ReplaySystem;
using Scp914;
using Subtitles;
using UnityEngine;
using Utils.Networking;

public sealed partial class ServerReplayTest
{
    int animation, finishedId;
    Dummy flashTarget, heTarget, zombie, clawTarget, intakeTarget;
    Vector3 intakeStart;
    DecontaminationStatus originalDecon;
    Dummy gasTarget;
    int hazardEnd;
    static Ray? observedRay;
    static System.Collections.Generic.List<Ray> pellets;

    [HarmonyPatch(typeof(HitscanHitregModuleBase), "ServerAppendPrescan")]
    static class TraceProbe
    {
        [HarmonyPostfix]
        static void ReadRay(Ray __0)
        {
            observedRay = __0;
            pellets?.Add(__0);
        }
    }

    Ray[] pattern;
    void PelletTest(float elapsed)
    {
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                gunner = Dummy.Spawn("Pellets");
                gunner.SetRole(RoleTypeId.FacilityGuard, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                Next(1);
                break;
            case 1 when elapsed > .55:
                gunner.Position = origin;
                gunner.IsNoclipEnabled = true;
                gunner.CurrentItem = gunner.AddItem(ItemType.GunShotgun);
                pistol = (Firearm)gunner.CurrentItem.Base;
                Run("record " + label);
                Next(2);
                break;
            case 2 when elapsed > .7:
                pellets = new();
                var module = pistol.AllSubcomponents.OfType<PumpActionModule>().Single();
                module.AmmoStored = 1;
                module.SyncCocked = 1;
                AccessTools.Method(module.GetType(), "ServerProcessShot").Invoke(module, new object[] { null });
                pattern = pellets.ToArray();
                if (pattern.Length < 2) throw new Exception("Missing pellets");
                pellets.Clear();
                Next(3);
                break;
            case 3 when elapsed > 1:
                Run("stop");
                gunner.Despawn();
                toyViewer = new ToyConnection();
                Run($"actlist add play {label} tracers on livefire on");
                Run($"actlist add play {label} tracers off livefire off");
                Run("actlist start");
                Next(4);
                break;
            case 4 when elapsed > 1.15:
                if (pellets.Count != pattern.Length || toyViewer.Lines.Count != pattern.Length)
                    throw new Exception($"Expected {pattern.Length} pellets, got {pellets.Count} rays / {toyViewer.Lines.Count} lines");
                for (int i = 0; i < pattern.Length; i++)
                    if (pellets[i].origin != pattern[i].origin || pellets[i].direction != pattern[i].direction)
                        throw new Exception("Changed pellet " + i);
                Log($"PASS {pattern.Length} exact shotgun pellets, independent concurrent tracers and livefire");
                Run("stop");
                toyViewer = null;
                Disable();
                Application.Quit();
                break;
        }
    }

    Ray originalRay;
    void CheckTrace()
    {
        if (toyViewer.Lines.Count != 1 || toyViewer.Lines[0].Length != 2) throw new Exception("Expected one tracer");
        var line = toyViewer.Lines[0];
        if (line[0] != originalRay.origin || (line[1] - line[0]).normalized != originalRay.direction)
            throw new Exception("Tracer deviated from the original shot");
        toyViewer = null;
    }

    void RecordGrenade(ItemType type, Vector3 position)
    {
        if (!InventoryItemLoader.TryGetItem<ThrowableItem>(type, out var item)) throw new Exception("No grenade");
        var grenade = (EffectGrenade)UnityEngine.Object.Instantiate(item.Projectile, position, Quaternion.identity);
        grenade.NetworkInfo = new PickupSyncInfo(type, .5f);
        grenade.PreviousOwner = new Footprinting.Footprint(gunner.ReferenceHub);
        NetworkServer.Spawn(grenade.gameObject);
        grenade.ServerFuseEnd();
    }

    Dummy MakeTarget(Vector3 position)
    {
        var target = Dummy.Spawn("Grenade target");
        target.SetRole(RoleTypeId.ClassD, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
        target.Position = position;
        return target;
    }
    bool invisible, inspected;
    readonly Vector3 origin = new Vector3(12, 70, 10);
    void TraceShot(ReferenceHub shooter, InventorySystem.Items.Firearms.Modules.Misc.HitscanResult result)
    {
        var cam = shooter.PlayerCameraReference;
        Log($"Shot origin={cam.position} forward={cam.forward} target={victim.Position} hits={result.Destructibles.Count} damage={result.DamagedDestructibles.Count} walls={result.Obstacles.Count} protection={SpawnProtected.CheckPlayer(shooter)}/{SpawnProtected.CheckPlayer(victim.ReferenceHub)}");
    }

    void AnimationTest(float elapsed)
    {
        var machine = Scp914Controller.Singleton;
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                if (Environment.GetEnvironmentVariable("REPLAY_SHOT_ONLY") == "1") goto case 11;
                Run("play test_1 40 49 2");
                Run("rpclog off");
                Next(1);
                break;
            case 1 when PlaybackMilliseconds() >= 46500:
                var burst = Run("status");
                if (!burst.Contains("fired=60 ") || !burst.Contains("skippedTicks=0 ") ||
                    burst.Split('\n').Count(line => line.Contains("shots=60 ")) != 2)
                    throw new Exception("Lost replay or mixed shots");
                Run("play test_1 95 112 4");
                Next(2);
                break;
            case 2 when PlaybackMilliseconds() >= 109000:
                if (!Run("status").Contains("subtitles=3 ")) throw new Exception("Warhead subtitles");
                Run("play test_1 184 190 2");
                Next(12);
                break;
            case 12 when PlaybackMilliseconds() >= 187000:
                if (!Run("status").Contains("explosions=1 ")) throw new Exception("SCP-2176 event");
                Run("play test_1 223 232 1");
                Run("livefire off");
                Run("rpclog off");
                Next(3);
                break;
            case 3:
                if (!inspected && PlaybackMilliseconds() >= 225000)
                {
                    inspected = true;
                    var player = Player.List.Single(p => p.IsDummy && !p.IsDestroyed && p.Role == RoleTypeId.Tutorial);
                    var viewer = Player.List.First(p => p.IsDummy && !p.IsDestroyed && p.Role == RoleTypeId.NtfPrivate);
                    var controller = ((ICustomVisibilityRole)player.RoleBase).VisibilityController;
                    var flags = controller.GetActiveFlags(viewer.ReferenceHub);
                    Log($"SCP-268 visibility flags {flags}");
                    if ((flags & InvisibilityFlags.Scp268) == 0) throw new Exception("No SCP-268 visibility flag");
                }
                if (!invisible && Player.List.Any(p => p.IsDummy && !p.IsDestroyed && p.ReferenceHub.playerEffectsController.GetEffect<Invisible>().IsEnabled))
                {
                    invisible = true;
                    Log("Invisible at " + PlaybackMilliseconds());
                }
                if (PlaybackMilliseconds() < 229500) break;
                if (!invisible || !inspected || Player.List.Any(p => p.IsDummy && !p.IsDestroyed &&
                    p.ReferenceHub.playerEffectsController.GetEffect<Invisible>().IsEnabled))
                    throw new Exception("SCP-268 duration");
                goto case 11;
            case 11:
                Run("stop");
                var floor = new GameObject("Animation test platform").AddComponent<BoxCollider>();
                floor.transform.position = origin + Vector3.down * 1.5f;
                floor.size = new Vector3(70, 1, 12);
                gunner = Dummy.Spawn("Shooter");
                gunner.SetRole(RoleTypeId.FacilityGuard, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                zombie = Dummy.Spawn("Claw");
                zombie.SetRole(RoleTypeId.Scp0492, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                Next(4);
                break;
            case 4 when elapsed > .6:
                zombie.Position = origin + Vector3.right * 10;
                var clawLook = ((IFpcRole)zombie.RoleBase).FpcModule.MouseLook;
                clawLook.CurrentHorizontal = 0;
                clawLook.CurrentVertical = -8;
                gunner.Position = origin;
                gunner.DisableEffect<SpawnProtected>();
                var look = ((IFpcRole)gunner.RoleBase).FpcModule.MouseLook;
                look.CurrentHorizontal = 0;
                look.CurrentVertical = -6;
                gunner.CurrentItem = gunner.AddItem(ItemType.GunCOM15);
                pistol = (Firearm)gunner.CurrentItem.Base;
                machine.Network_knobSetting = Scp914KnobSetting.VeryFine;
                anchor = Pickup.Create(ItemType.Medkit, origin + Vector3.left * 5);
                anchor.Rigidbody.isKinematic = true;
                Run("record " + label);
                Next(5);
                break;
            case 5 when elapsed > 1:
                new SubtitleMessage(new SubtitlePart(SubtitleType.AlphaWarheadCancelled, null)).SendToAuthenticated();
                var module = pistol.AllSubcomponents.OfType<AutomaticActionModule>().Single();
                module.AmmoStored = 1;
                AccessTools.Method(module.GetType(), "ServerShoot").Invoke(module, new object[] { null });
                originalRay = observedRay ?? throw new Exception("No original ray");
                observedRay = null;
                RecordGrenade(ItemType.GrenadeFlash, origin + Vector3.right * 25 + Vector3.forward * 2);
                RecordGrenade(ItemType.GrenadeHE, origin - Vector3.right * 25 + Vector3.forward * 4);
                Scp914Upgrader.Upgrade(Array.Empty<Collider>(), Scp914Mode.DroppedAndPlayerTeleport, machine.KnobSetting);
                var attack = ((PlayerRoles.Subroutines.ISubroutinedRole)zombie.RoleBase).SubroutineModule.AllSubroutines
                    .OfType<PlayerRoles.PlayableScps.Scp049.Zombies.ZombieAttackAbility>().Single();
                AccessTools.Method(attack.GetType(), "ServerSendRpc", new[] { typeof(bool) }).Invoke(attack, new object[] { true });
                dropped = Pickup.Create(ItemType.Painkillers, origin + Vector3.left * 7);
                dropped.Rigidbody.isKinematic = true;
                Next(6);
                break;
            case 6 when elapsed > .8:
                Run("stop");
                dropped.Destroy();
                anchor.Position = origin + Vector3.left * 9;
                gunner.Despawn();
                zombie.Despawn();
                clawTarget = MakeTarget(origin + Vector3.right * 10 + Vector3.forward * 1.2f);
                intakeTarget = MakeTarget(machine.IntakeChamber.position);
                flashTarget = MakeTarget(origin + Vector3.right * 25);
                heTarget = MakeTarget(origin - Vector3.right * 25);
                victim = Dummy.Spawn("Target");
                victim.SetRole(RoleTypeId.ClassD, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                Next(7);
                break;
            case 7 when elapsed > .7:
                victim.Position = origin + Vector3.forward * 2;
                heTarget.Position = origin - Vector3.right * 25;
                flashTarget.Position = origin + Vector3.right * 25;
                clawTarget.Position = origin + Vector3.right * 10 + Vector3.forward * 1.2f;
                intakeStart = intakeTarget.Position = machine.IntakeChamber.position;
                foreach (var target in new[] { victim, flashTarget, heTarget, clawTarget, intakeTarget })
                {
                    target.IsGodModeEnabled = false;
                    target.DisableEffect<SpawnProtected>();
                }
                victim.Health = 100;
                machine.Network_knobSetting = Scp914KnobSetting.Fine;
                HitscanHitregModuleBase.ServerAnyPlayerFired += TraceShot;
                late = Pickup.Create(ItemType.Medkit, origin + Vector3.left * 11);
                late.Rigidbody.isKinematic = true;
                scene = Live();
                Run("record " + label + "_Mix");
                animation = ReplayApi.Play(label, restore: false, onCompleted: id => finishedId = id);
                toyViewer = new ToyConnection();
                Run("@" + animation + " tracers on");
                Next(8);
                break;
            case 8 when PlaybackMilliseconds() >= 1350:
                var running = Run("status");
                CheckTrace();
                if (!observedRay.HasValue || originalRay.origin != observedRay.Value.origin ||
                    originalRay.direction != observedRay.Value.direction || !running.Contains("replayedRays=1 "))
                    throw new Exception("Hit test ray changed");
                Log("PASS exact hit test ray and tracer");
                if (!running.Contains("subtitles=1 ") || !running.Contains("Recording " + label + "_Mix") ||
                    !running.Contains("nativePickups=0 copies=1 ") || !running.Contains("animation=True"))
                    throw new Exception("Unexpected mixed scene");
                if (new[] { anchor, late }.Any(p => p.IsDestroyed || p.IsLocked || p.NetworkIdentity.visible == Visibility.ForceHidden) ||
                    !Live().Except(scene).Any(p => p.Type == ItemType.Painkillers) ||
                    machine.KnobSetting != Scp914KnobSetting.Fine) throw new Exception("Live scene taken over");
                HitscanHitregModuleBase.ServerAnyPlayerFired -= TraceShot;
                Log("Live target HP " + victim.Health);
                if (victim.Health >= 100) throw new Exception("No live damage");
                Log($"Claw HP {clawTarget.Health} 914 from {intakeStart} to {intakeTarget.Position} expected {machine.OutputChamber.position}");
                if (clawTarget.Health >= 100) throw new Exception("No claw damage");
                if (Vector3.Distance(intakeTarget.Position, machine.OutputChamber.position) > 2)
                    throw new Exception("914 transfer");
                var flashed = flashTarget.ReferenceHub.playerEffectsController.GetEffect<Flashed>().IsEnabled;
                var deaf = flashTarget.ReferenceHub.playerEffectsController.GetEffect<Deafened>().IsEnabled;
                Log($"Flash {flashed} deaf {deaf} HE alive={heTarget.IsAlive} hp={heTarget.Health} at {heTarget.Position} flash at {flashTarget.Position}");
                if (!flashed && !deaf || heTarget.IsAlive && heTarget.Health >= 100)
                    throw new Exception("Missing grenade impact");
                Next(9);
                break;
            case 9 when !ReplayApi.IsPlaying(animation):
                if (finishedId != animation || machine.KnobSetting != Scp914KnobSetting.Fine ||
                    Live().Except(scene).Any(p => p.Type == ItemType.Painkillers) ||
                    Player.List.Any(p => p.IsDummy && !p.IsDestroyed && p.Role == RoleTypeId.FacilityGuard))
                    throw new Exception("Animation cleanup");
                string mix = Run("status");
                if (!mix.Contains("Recording " + label + "_Mix") || !mix.Contains("shots=1 ") || !mix.Contains("gunSounds=1 "))
                    throw new Exception("Missing mixed recording");
                Run("stop record");
                animation = ReplayApi.Play(label + "_Mix", liveFire: false);
                toyViewer = new ToyConnection();
                ReplayApi.SetTracers(animation, true);
                observedRay = null;
                Next(20);
                break;
            case 20 when PlaybackMilliseconds() >= 1450:
                var replayed = Run("status");
                CheckTrace();
                if (observedRay.HasValue || !replayed.Contains("replayedRays=0 ")) throw new Exception("Visual trace fired a shot");
                Log("PASS mixed trace with livefire off");
                if (!replayed.Contains("shots=1 ") || !replayed.Contains("subtitles=1 ") ||
                    !replayed.Contains("explosions=2 ") || !replayed.Contains("gunSounds=1 ") ||
                    !Player.List.Any(p => !p.IsDestroyed && p.Role == RoleTypeId.FacilityGuard))
                    throw new Exception("Mixed playback failed");
                Run("pause");
                var fullScene = Run("play " + label + " 0");
                if (!fullScene.Contains("primary=True")) throw new Exception("Animation blocked full scene");
                Run("stop " + fullScene.Split(' ')[0]);
                if (!Run("@" + animation).Contains("primary=False")) throw new Exception("Animation promoted");
                Run("record " + label + "_After");
                Run("stop play");
                if (ReplayApi.IsPlaying(animation) || !Run("status").Contains("Recording " + label + "_After"))
                    throw new Exception("Playback stop interrupted recording");
                Run("stop record");
                Log("PASS combined recording, animation pickups, primary selection and roundtrip");
                machine.Network_knobSetting = Scp914KnobSetting.Fine;
                victim.Health = 100;
                clawTarget.Health = 100;
                intakeTarget.Position = intakeStart;
                animation = ReplayApi.Play(label, restore: true, liveFire: false, animationMode: false);
                Run("record " + label + "_Second");
                if (!ReplayApi.IsPlaying(animation)) throw new Exception("Record stopped playback");
                Run("play " + label + "_Second", false);
                Next(21);
                break;
            case 21 when PlaybackMilliseconds() > 350:
                Run("stop record");
                if (!ReplayApi.IsPlaying(animation) || machine.KnobSetting != Scp914KnobSetting.VeryFine)
                    throw new Exception("Full scene playback lost");
                Next(10);
                break;
            case 10 when !ReplayApi.IsPlaying(animation):
                if (machine.KnobSetting != Scp914KnobSetting.Fine || victim.Health < 100 || clawTarget.Health < 100 ||
                    Vector3.Distance(intakeTarget.Position, intakeStart) > 2)
                    throw new Exception("Restore or fire toggle");
                victim.Position = origin + Vector3.forward * 2;
                toyViewer = new ToyConnection();
                Run("play " + label + " area 10 40 9 14 90 11 tracers on livefire on");
                Next(30);
                break;
            case 30 when PlaybackMilliseconds() > 1350:
                if (toyViewer.Lines.Count != 1 || Mathf.Abs(toyViewer.Lines[0][1].z - 11) > .001f)
                    throw new Exception("Tracer escaped playback area");
                toyViewer = null;
                if (victim.Health < 100 || !Run("status").Contains("fired=1 "))
                    throw new Exception("Shot not fired or reached an outside player");
                Run("stop play");
                Run("play " + label + " area 10 40 9 14 90 14");
                Next(31);
                break;
            case 31 when PlaybackMilliseconds() > 1350:
                if (victim.Health >= 100 || machine.KnobSetting != Scp914KnobSetting.Fine)
                    throw new Exception("Inside player not hit or area changed machine");
                Run("stop play");
                Log("PASS regional player damage and scene filter");
                // Record only a scene value and a visual RPC on the isolated server.
                // Do not run the game's full decontamination or detonation logic.
                victim.Despawn();
                clawTarget.Despawn();
                flashTarget.Despawn();
                intakeTarget.Despawn();
                if (!heTarget.IsDestroyed) heTarget.Despawn();
                Next(13);
                break;
            case 13 when elapsed > .4:
                originalDecon = DecontaminationController.Singleton.DecontaminationOverride;
                AccessTools.Field(typeof(DecontaminationController), "_decontaminationOverride")
                    .SetValue(DecontaminationController.Singleton, DecontaminationStatus.Decontaminating);
                Run("record " + label + "_Hazards");
                Next(14);
                break;
            case 14 when elapsed > 1.3:
                AlphaWarheadController.Singleton.RpcDetonate(true);
                Next(15);
                break;
            case 15 when elapsed > .75:
                Run("stop");
                AccessTools.Field(typeof(DecontaminationController), "_decontaminationOverride")
                    .SetValue(DecontaminationController.Singleton, originalDecon);
                gasTarget = MakeTarget(machine.OutputChamber.position);
                Next(16);
                break;
            case 16 when elapsed > 1:
                gasTarget.IsGodModeEnabled = false;
                gasTarget.DisableEffect<SpawnProtected>();
                gasTarget.Position = machine.OutputChamber.position;
                animation = ReplayApi.Play(label + "_Hazards");
                var active = AccessTools.Field(typeof(Director), "focus").GetValue(null);
                hazardEnd = ((Timeline)AccessTools.Field(active.GetType(), "Timeline").GetValue(active)).End;
                Next(17);
                break;
            case 17 when PlaybackMilliseconds() > 600:
                if (!gasTarget.ReferenceHub.playerEffectsController.GetEffect<Decontaminating>().IsEnabled)
                    throw new Exception("Missing decontamination effect");
                Run("pause");
                Next(18);
                break;
            case 18 when elapsed > .25:
                if (gasTarget.ReferenceHub.playerEffectsController.GetEffect<Decontaminating>().IsEnabled)
                    throw new Exception("Paused decontamination effect");
                Run("resume");
                Next(19);
                break;
            case 19 when PlaybackMilliseconds() > hazardEnd - 300:
                Log($"Warhead live target alive={gasTarget.IsAlive} hp={gasTarget.Health} map={AlphaWarheadController.Singleton.AlreadyDetonated} decon={DecontaminationController.Singleton.DecontaminationOverride}");
                if (!Run("status").Contains("warheads=1 ") || gasTarget.IsAlive ||
                    AlphaWarheadController.Singleton.AlreadyDetonated ||
                    DecontaminationController.Singleton.DecontaminationOverride != originalDecon)
                    throw new Exception("Warhead damage or live map state");
                if (!ReplayApi.Stop(animation) || ReplayApi.IsPlaying(animation))
                    throw new Exception("Failed to stop animation");
                Log("PASS player-only gas, pause, detonation and live controller state");
                Log("PASS animation " + label);
                Disable();
                Application.Quit();
                break;
        }
    }
}
