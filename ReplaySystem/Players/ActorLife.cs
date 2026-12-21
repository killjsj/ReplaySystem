using System;
using System.Collections.Generic;
using HarmonyLib;
using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerStatsSystem;

namespace ReplaySystem
{
    // A life belongs to one recorded player on one playback. A recorded death
    // is a role transition and never goes through the live damage handlers.
    [HarmonyPatch(typeof(PlayerStats))]
    internal sealed class ActorLife
    {
        static readonly Dictionary<PlayerStats, ActorLife> active = new();
        readonly Stage stage;
        Dummy actor;
        PlayerStats stats;
        RoleTypeId role;
        uint generation;
        bool god;
        float hp, ahp, shield, lostHp, lostAhp, lostShield;

        public bool Dead { get; private set; }
        public ActorLife(Stage stage) => this.stage = stage;

        public bool Update(RoleTypeId next, PlayerFrame frame)
        {
            uint current = frame?.RoleSet ?? 0;
            bool changed = next != role || current != generation;
            if (changed || stage.DummyMode == 0) Reset();
            role = next;
            generation = current;
            god = frame != null && (frame.Flags & AdminFlags.GodMode) != 0;
            return changed;
        }

        public void Reset()
        {
            Dead = false;
            lostHp = lostAhp = lostShield = 0;
        }

        public void Bind(Dummy dummy)
        {
            Unbind();
            actor = dummy;
            stats = actor.ReferenceHub.playerStats;
            active[stats] = this;
        }

        public void Unbind()
        {
            if (!ReferenceEquals(stats, null)) active.Remove(stats);
            stats = null;
            actor = null;
        }

        [HarmonyTargetMethods]
        static IEnumerable<System.Reflection.MethodBase> Targets()
        {
            yield return AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.DealDamage));
            yield return AccessTools.Method(typeof(PlayerStats), nameof(PlayerStats.KillPlayer));
        }

        [HarmonyPrefix]
        static bool AllowDamage(PlayerStats __instance) => CanReceive(__instance);

        public static bool CanReceive(PlayerStats stats) =>
            !active.TryGetValue(stats, out var life) ||
            (life.stage.DummyMode == 1 && !life.god && !life.Dead);

        public static void Damaged(ReferenceHub hub, DamageHandlerBase _)
        {
            if (!active.TryGetValue(hub.playerStats, out var life)) return;
            var actor = life.actor;
            life.lostHp += Math.Max(0, life.hp - actor.Health);
            life.lostAhp += Math.Max(0, life.ahp - actor.ArtificialHealth);
            life.lostShield += Math.Max(0, life.shield - actor.HumeShield);
            life.Remember();
        }

        public static void Died(ReferenceHub hub, DamageHandlerBase _)
        {
            if (!active.TryGetValue(hub.playerStats, out var life)) return;
            life.Dead = true;
            // The stock death path drops the inventory immediately after this event.
            // Keep the copies out of the live pickup pool.
            life.actor.ClearInventory();
        }

        void Remember()
        {
            hp = actor.Health;
            ahp = actor.ArtificialHealth;
            shield = actor.HumeShield;
        }

        public void ApplyVitals(PlayerFrame frame)
        {
            float health = lostHp > 0 ? Math.Max(1, frame.Health - lostHp) : frame.Health;
            float artificial = Math.Max(0, frame.Ahp - lostAhp);
            float hume = Math.Max(0, frame.Shield - lostShield);
            if (actor.Health != health) actor.Health = health;
            if (Math.Abs(actor.ArtificialHealth - artificial) > .01f) actor.ArtificialHealth = artificial;
            if (Math.Abs(actor.HumeShield - hume) > .01f) actor.HumeShield = hume;
            Remember();
        }
    }
}
