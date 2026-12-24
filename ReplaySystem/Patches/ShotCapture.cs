using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using InventorySystem.Items.Firearms.Attachments;
using InventorySystem.Items.Firearms.Modules;
using InventorySystem.Items.Firearms.Modules.Misc;
using InventorySystem.Items.Firearms.ShotEvents;
using Mirror;
using UnityEngine;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem.Patches
{
    // A Fire call may prescan many pellets. Keep the context until damage has been
    // applied, restoring the previous context even on exceptions or nested shots.
    [HarmonyPatch(typeof(HitscanHitregModuleBase), nameof(HitscanHitregModuleBase.Fire),
        typeof(ReferenceHub), typeof(ShotEvent))]
    internal sealed class ShotCapture
    {
        [ThreadStatic] static ShotCapture current;
        [ThreadStatic] static ShotEvent replayEvent;
        [ThreadStatic] static ShotPlayback.Shot pending;
        readonly ShotPlayback.Shot playback;
        int pellet;
        readonly ActionCapture track;
        readonly HitscanHitregModuleBase module;
        uint id;
        bool failed;
        internal static uint CurrentId => current?.id ?? 0;

        internal static void Fire(IHitregModule hitreg, ShotEvent shot, ShotPlayback.Shot rays)
        {
            var previousEvent = replayEvent;
            var previousShot = pending;
            replayEvent = shot;
            pending = rays;
            try { hitreg.Fire(null, shot); }
            finally { replayEvent = previousEvent; pending = previousShot; }
        }

        ShotCapture(ActionCapture owner, HitscanHitregModuleBase module, ShotPlayback.Shot replay)
        {
            track = owner;
            this.module = module;
            playback = replay;
        }

        [HarmonyPrefix]
        static void Prefix(HitscanHitregModuleBase __instance, ShotEvent __1, out ShotCapture __state)
        {
            __state = current;
            var replay = ReferenceEquals(__1, replayEvent) ? pending : null;
            var record = Director.Actions;
            if (record != null && Director.RecordingArea?.Contains(__instance.Firearm.Owner) == false) record = null;
            current = record == null && replay == null ? null : new ShotCapture(record, __instance, replay);
        }

        [HarmonyFinalizer]
        static void Finalizer(ShotCapture __state) => current = __state;

        // Called after the game has set LastShotEvent and randomized the ray.
        // Do not invoke Fire, RandomizeRay or a second physics query.
        void Parameters(NetworkWriter w)
        {
            var gun = module.Firearm;
            var shot = module.LastShotEvent;
            var aim = module.ForwardRay;
            uint next = ++track.ShotSequence;
            w.WriteByte(2);
            w.WriteUInt(next);
            w.WriteUInt(gun.Owner.netId);
            w.WriteInt(Director.Elapsed);
            w.WriteUShort(gun.ItemSerial);
            w.WriteInt((int)gun.ItemTypeId);
            w.WriteUInt(gun.GetCurrentAttachmentsCode());
            w.WriteUInt(module.PrimaryTarget == null || Director.RecordingArea?.Contains(module.PrimaryTarget) == false ? 0 : module.PrimaryTarget.netId);
            w.WriteInt(shot is IMultiBarreledShot barrel ? barrel.BarrelId : -1);
            w.WriteString(module.GetType().Name);
            w.WriteString(shot?.GetType().Name);
            w.WriteVector3(aim.origin);
            w.WriteVector3(aim.direction);
            w.WriteFloat(module.BaseDamage);
            w.WriteFloat(module.DisplayDamage);
            w.WriteFloat(module.BasePenetration);
            w.WriteFloat(module.DisplayPenetration);
            w.WriteFloat(module.FullDamageDistance);
            w.WriteFloat(module.DamageFalloffDistance);
            w.WriteFloat(module.BaseBulletInaccuracy);
            w.WriteFloat(module.Inaccuracy);
            w.WriteFloat(module.CurrentInaccuracy);
            w.WriteFloat(module is BuckshotHitreg buckshot ? buckshot.BuckshotScale : 0);
            w.WriteBool(module.UseHitboxMultipliers);
            id = next;
        }

        [HarmonyPatch]
        internal static class Prescan
        {
            [HarmonyTargetMethods]
            static IEnumerable<MethodBase> Targets()
            {
                yield return AccessTools.Method(typeof(HitscanHitregModuleBase), "ServerAppendPrescan");
                yield return AccessTools.Method(typeof(DisruptorHitregModule), "PrescanSingle");
            }

            static readonly AccessTools.FieldRef<DisruptorHitregModule, Ray> LastDisruptorRay =
                AccessTools.FieldRefAccess<DisruptorHitregModule, Ray>("_lastShotRay");

            [HarmonyPrefix]
            static bool Prefix(HitscanHitregModuleBase __instance, ref Ray __0, HitscanResult __1,
                out (int Obstacles, int Targets) __state)
            {
                __state = (__1.Obstacles.Count, __1.Destructibles.Count);
                var shot = current;
                if (shot?.playback == null || shot.module != __instance) return true;
                // Replace the final ray after spread and barrel offsets. A newer
                // prefab with extra pellets must not invent unrecorded hits.
                if (shot.pellet >= shot.playback.Rays.Count) return false;
                __0 = shot.playback.Rays[shot.pellet++];
                if (__instance is DisruptorHitregModule disruptor) LastDisruptorRay(disruptor) = __0;
                return true;
            }

            [HarmonyPostfix]
            static void Postfix(HitscanHitregModuleBase __instance, Ray __0, HitscanResult __1,
                (int Obstacles, int Targets) __state, bool __runOriginal)
            {
                var shot = current;
                if (!__runOriginal || shot?.track == null || shot.failed || shot.module != __instance || shot.track != Director.Actions ||
                    Director.RecordingArea?.Contains(__0.origin) == false) return;
                var w = shot.track.DamageLog;
                int offset = w.Position;
                bool first = shot.id == 0;
                try
                {
                    if (shot.id == 0) shot.Parameters(w);
                    w.WriteByte(1);
                    w.WriteUInt(shot.id);
                    w.WriteVector3(__0.origin);
                    w.WriteVector3(__0.direction);
                    var area = Director.RecordingArea;
                    int length = w.Position;
                    w.WriteUShort(0);
                    for (int i = __state.Obstacles; i < __1.Obstacles.Count; i++)
                    {
                        var point = __1.Obstacles[i].Hit.point;
                        if (area?.Contains(point) != false) w.WriteVector3(point);
                    }
                    for (int i = __state.Targets; i < __1.Destructibles.Count; i++)
                    {
                        var point = __1.Destructibles[i].Raycast.Hit.point;
                        if (area?.Contains(point) != false) w.WriteVector3(point);
                    }
                    int end = w.Position;
                    w.Position = length;
                    w.WriteUShort(checked((ushort)((end - length - 2) / 12)));
                    w.Position = end;
                }
                catch (Exception error)
                {
                    w.Position = offset;
                    if (first) shot.id = 0;
                    shot.failed = true;
                    Logger.Warn("Shot metadata skipped: " + error.Message);
                }
            }
        }
    }
}
