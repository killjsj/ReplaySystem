using System;
using System.Collections.Generic;
using CustomPlayerEffects;
using HarmonyLib;
using InventorySystem.Items;
using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerStatsSystem;
using ReplaySystem;
using UnityEngine;

public sealed partial class ServerReplayTest
{
    PrimitiveObjectToy platform;
    LightSourceToy lamp;
    TextToy caption;
    uint actorKey;
    float wounded;
    static readonly Vector3 SetStart = new Vector3(700, 200, 600);
    static readonly Vector3 SetEnd = SetStart + Vector3.forward * 4;

    static bool HasActor(uint key)
    {
        var play = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var stage = AccessTools.Field(play.GetType(), "Stage").GetValue(play);
        return ((Dictionary<uint, Dummy>)AccessTools.Field(stage.GetType(), "cast").GetValue(stage)).ContainsKey(key);
    }

    void ActorTest(float elapsed)
    {
        if (ServerStatic.ServerPort != 17787) throw new Exception("Test server only");
        if (elapsed > 20 && phase > 0) throw new Exception("Actor test timeout " + phase);
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                platform = PrimitiveObjectToy.Create(SetStart);
                lamp = LightSourceToy.Create(Vector3.up, platform.Transform);
                caption = TextToy.Create(SetStart + Vector3.right);
                gunner = MakeTarget(origin);
                actorKey = gunner.NetworkId;
                Next(1);
                break;
            case 1 when elapsed > .6:
                gunner.DisableEffect<SpawnProtected>();
                gunner.IsGodModeEnabled = true;
                Run("record " + label);
                Next(2);
                break;
            case 2 when elapsed > 1.1:
                platform.Position = SetEnd;
                gunner.IsGodModeEnabled = false;
                gunner.CurrentItem = gunner.AddItem(ItemType.GunCOM15);
                Next(3);
                break;
            case 3 when elapsed > 2:
                gunner.SetRole(RoleTypeId.ClassD, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                gunner.DisableEffect<SpawnProtected>();
                Next(4);
                break;
            case 4 when elapsed > 1.6:
                Run("stop record");
                gunner.Despawn();
                lamp.Destroy();
                platform.Destroy();
                caption.Destroy();
                platform = PrimitiveObjectToy.Create(SetStart);
                lamp = LightSourceToy.Create(Vector3.up, platform.Transform);
                Next(5);
                break;
            case 5 when elapsed > .35:
                animation = ReplayApi.StartAnimation(label, speed: 0, dummyMode: 1,
                    toyMode: ToyPlaybackMode.ReuseExisting);
                Next(6);
                break;
            case 6 when elapsed > .4:
                var status = Run("status");
                var target = MixActor(actorKey);
                if (!status.Contains("reusedToys=2 ") || !status.Contains("nativeWorld=2 ") ||
                    !status.Contains("virtualWorld=1 ")) throw new Exception("Toy binding");
                if (!target.IsGodModeEnabled || target.Damage(500, "God test") ||
                    target.ReferenceHub.playerStats.KillPlayer(new CustomReasonDamageHandler("God direct")))
                    throw new Exception("GodMode");
                Run("seek 2");
                Next(7);
                break;
            case 7 when elapsed > .3:
                var dummy = MixActor(actorKey);
                if (dummy.IsGodModeEnabled || platform.Position != SetEnd || dummy.CurrentItem?.Type != ItemType.GunCOM15)
                    throw new Exception("Wrong recorded frame or platform");
                Run("dummymode 0");
                if (dummy.Damage(999, "Protected") || dummy.ReferenceHub.playerStats.KillPlayer(
                    new CustomReasonDamageHandler("Protected direct"))) throw new Exception("Mode 0");
                Run("dummymode 1");
                if (!dummy.Damage(35, "Wound") || dummy.Health > 66) throw new Exception("Mode 1 damage");
                wounded = dummy.Health;
                Next(8);
                break;
            case 8 when elapsed > .3:
                var damaged = MixActor(actorKey);
                if (damaged.Health != wounded) throw new Exception("Damage reverted");
                if (!damaged.Damage(999, "Eliminate")) throw new Exception("Kill denied");
                Run("resume");
                Next(9);
                break;
            case 9 when PlaybackMilliseconds() > 2600:
                if (HasActor(actorKey)) throw new Exception("Dead actor resumed early");
                Next(10);
                break;
            case 10 when PlaybackMilliseconds() > 4000:
                var respawned = MixActor(actorKey);
                if (!respawned.IsAlive || respawned.Role != RoleTypeId.ClassD || respawned.Health < 99)
                    throw new Exception("Same-role reset failed");
                ReplayApi.Stop(animation);
                if (platform.IsDestroyed || lamp.IsDestroyed || platform.Position != SetStart)
                    throw new Exception("Toy restore failed");
                animation = ReplayApi.StartAnimation(label, restore: false, startSeconds: 2, speed: 0,
                    toyMode: ToyPlaybackMode.ReuseExisting);
                Next(11);
                break;
            case 11 when elapsed > .3:
                if (MixActor(actorKey).Damage(999, "Default")) throw new Exception("Default mode");
                ReplayApi.Stop(animation);
                if (platform.IsDestroyed || lamp.IsDestroyed || platform.Position != SetEnd)
                    throw new Exception("Final pose lost");
                Log("PASS toy reuse, moving parent, fallback, restore on/off, GodMode, protected, damage, kill, same-role return");
                animation = ReplayApi.StartAnimation(FixedMix, startSeconds: 44, speed: 0, dummyMode: 1);
                Next(12);
                break;
            case 12 when elapsed > .5:
                foreach (var id in new uint[] { 890, 799 })
                {
                    var mixed = MixActor(id);
                    Log($"Mix {id} god={mixed.IsGodModeEnabled} weapon={mixed.CurrentItem?.Type}");
                    if (mixed.Damage(999, "Mix kill") == mixed.IsGodModeEnabled) throw new Exception("Mix GodMode mismatch");
                }
                Run("resume");
                Next(13);
                break;
            case 13 when PlaybackMilliseconds() > 45100:
                if (!HasActor(890)) throw new Exception("Mix GodMode ignored");
                ReplayApi.Stop(animation);
                Log("PASS Mix_Spawn_shootWar_2_1_fixed GodMode");
                Disable();
                Application.Quit();
                break;
        }
    }
}
