using System;
using System.Collections.Generic;
using System.Linq;
using CustomPlayerEffects;
using Footprinting;
using HarmonyLib;
using InventorySystem;
using InventorySystem.Items;
using InventorySystem.Items.ThrowableProjectiles;
using LabApi.Events.Arguments.PlayerEvents;
using LightContainmentZoneDecontamination;
using MapGeneration;
using Mirror;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.PlayableScps.Scp079;
using PlayerRoles.PlayableScps.Subroutines;
using Scp914;
using PlayerRoles.Subroutines;
using PlayerStatsSystem;
using UnityEngine;
using Utils;

namespace ReplaySystem
{
    // Use the stock per-target routines. The full explosion and warhead methods
    // would also destroy doors, trigger pickups and change round state.
    internal sealed class PlayerImpacts
    {
        delegate bool ExplodeTarget(IDestructible target, in Footprint attacker, Vector3 position,
            ExplosionGrenade grenade, ExplosionType type);
        static readonly ExplodeTarget Explode = AccessTools.MethodDelegate<ExplodeTarget>(
            AccessTools.Method(typeof(ExplosionGrenade), "ExplodeDestructible"));
        static readonly Action<FlashbangGrenade, ReferenceHub> Flash =
            AccessTools.MethodDelegate<Action<FlashbangGrenade, ReferenceHub>>(
                AccessTools.Method(typeof(FlashbangGrenade), "ProcessPlayer"));
        static readonly AccessTools.FieldRef<FlashbangGrenade, AnimationCurve> FlashCurve =
            AccessTools.FieldRefAccess<FlashbangGrenade, AnimationCurve>("_blindingOverDistance");
        static readonly Action<Scp079LostSignalHandler, Scp2176Projectile, RoomIdentifier> Shatter =
            AccessTools.MethodDelegate<Action<Scp079LostSignalHandler, Scp2176Projectile, RoomIdentifier>>(
                AccessTools.Method(typeof(Scp079LostSignalHandler), "HandleShatter"));

        static readonly Func<Scp914Controller, Vector3> IntakeSize =
            AccessTools.MethodDelegate<Func<Scp914Controller, Vector3>>(
                AccessTools.PropertyGetter(typeof(Scp914Controller), "IntakeChamberSize"));

        public bool Enabled, Primary;
        public int Blasts, Warheads, Cycles, Swings;
        readonly HashSet<ReferenceHub> decontaminating = new();
        double nextGasCheck;

        public ReplayArea Area;
        bool Target(ReferenceHub h) => Area?.Contains(h) != false && Eligible(h);
        internal static bool Eligible(ReferenceHub h) => h != null && !h.isLocalPlayer && h.IsAlive() &&
            (!h.IsDummy || ActorLife.CanReceive(h.playerStats));

        public static void FilterShots(PlayerHitregApplyingDamageEventArgs ev)
        {
            if (ev.Player == null || !ev.Player.IsDummy || !Director.IsActor(ev.Player.ReferenceHub)) return;
            // The Particle Disruptor damages doors via the obstacle list.
            var area = Director.ActorArea(ev.Player.ReferenceHub);
            ev.HitscanResult.Obstacles.Clear();
            ev.HitscanResult.Destructibles.RemoveAll(hit =>
                !(hit.Destructible is HitboxIdentity box) || !Eligible(box.TargetHub) || area?.Contains(box.TargetHub) == false);
        }

        public void Blast(ExplosionUtils.GrenadeExplosionMessage message, ReferenceHub owner)
        {
            var type = (ItemType)message.GrenadeType;
            if (!Enabled || !InventoryItemLoader.TryGetItem<ThrowableItem>(type, out var item)) return;
            var pos = message.Pos.Position;
            if (Area?.Contains(pos) == false) return;
            if (item.Projectile is ExplosionGrenade he)
            {
                Blasts++;
                var attacker = new Footprint(owner);
                var hit = new HashSet<uint>();
                foreach (var collider in Physics.OverlapSphere(pos, he.MaxRadius, he.DetectionMask))
                {
                    if (!collider.TryGetComponent<HitboxIdentity>(out var box) || !Target(box.TargetHub) ||
                        hit.Contains(box.NetworkId)) continue;
                    if (Explode(box, in attacker, pos, he, ExplosionType.Grenade)) hit.Add(box.NetworkId);
                }
            }
            else if (item.Projectile is FlashbangGrenade prefab)
            {
                var attacker = new Footprint(owner);
                if (attacker.Role.GetTeam() == Team.SCPs) return;
                Blasts++;
                // The stock routine reads the transform and owner. Never mutate
                // the shared prefab or spawn a second networked projectile.
                var flash = UnityEngine.Object.Instantiate(prefab, pos, Quaternion.identity);
                try
                {
                    flash.PreviousOwner = attacker;
                    var curve = FlashCurve(flash);
                    float radius = curve[curve.length - 1].time;
                    foreach (var h in ReferenceHub.AllHubs.ToArray())
                    {
                        if (!Target(h) || (h.transform.position - pos).sqrMagnitude > radius * radius ||
                            owner != null && !HitboxIdentity.IsDamageable(attacker.Role, h.GetRoleId()) ||
                            h.roleManager.CurrentRole is IFlashbangImmunityRole immune && immune.FlashbangImmunity) continue;
                        Flash(flash, h);
                    }
                }
                finally { UnityEngine.Object.Destroy(flash.gameObject); }
            }
            else if (item.Projectile is Scp2176Projectile bulb && pos.TryGetRoom(out var room))
            {
                Blasts++;
                foreach (var h in ReferenceHub.AllHubs.ToArray())
                    if (Target(h) && h.roleManager.CurrentRole is Scp079Role role)
                        foreach (var ability in role.SubroutineModule.AllSubroutines)
                            if (ability is Scp079LostSignalHandler signal) Shatter(signal, bulb, room);
            }
        }

        public void Process914(Scp914Mode mode, Scp914KnobSetting setting)
        {
            if (Area != null) return;
            var machine = Scp914Controller.Singleton;
            if (!Enabled || !Primary || machine == null) return;
            Cycles++;
            var inside = Physics.OverlapBox(machine.IntakeChamber.position, IntakeSize(machine));
            var players = inside.Where(c => ReferenceHub.TryGetHub(c.transform.root.gameObject, out var h) && Target(h));
            Scp914Upgrader.Upgrade(players.ToArray(), mode, setting);
        }

        public void Melee(ReferenceHub actor, SubroutineBase ability)
        {
            switch (ability)
            {
                case PlayerRoles.PlayableScps.Scp049.Zombies.ZombieAttackAbility zombie: Swing(actor, zombie); break;
                case PlayerRoles.PlayableScps.Scp939.Scp939ClawAbility claw: Swing(actor, claw); break;
                case PlayerRoles.PlayableScps.Scp953.Scp953SlashAbility slash: Swing(actor, slash); break;
                case PlayerRoles.PlayableScps.Scp3114.Scp3114Slap slap: Swing(actor, slap); break;
                case PlayerRoles.PlayableScps.Scp1507.Scp1507AttackAbility peck: Swing(actor, peck); break;
            }
        }

        void Swing<T>(ReferenceHub actor, ScpAttackAbilityBase<T> ability)
            where T : PlayerRoleBase, IFpcRole, ISubroutinedRole
        {
            Swings++;
            ((IFpcRole)actor.roleManager.CurrentRole).FpcModule.MouseLook.UpdateRotation();
            var targets = Attack<T>.Detected(ability);
            targets.Clear();
            try
            {
                foreach (var hit in ScpAttackAbilityBase<T>.DetectDestructibles(actor, ability.DetectionOffset, ability.DetectionRadius))
                    if (hit is HitboxIdentity box && Target(box.TargetHub) && HitboxIdentity.IsEnemy(actor, box.TargetHub))
                        targets.Add(box.TargetHub);
                // Preserve the role's single vs multi-target selection, skipping DamageDestructible.
                Attack<T>.Damage(ability);
            }
            finally { targets.Clear(); }
        }

        static class Attack<T> where T : PlayerRoleBase, IFpcRole, ISubroutinedRole
        {
            internal static readonly AccessTools.FieldRef<ScpAttackAbilityBase<T>, HashSet<ReferenceHub>> Detected =
                AccessTools.FieldRefAccess<ScpAttackAbilityBase<T>, HashSet<ReferenceHub>>("DetectedPlayers");
            internal static readonly Action<ScpAttackAbilityBase<T>> Damage =
                AccessTools.MethodDelegate<Action<ScpAttackAbilityBase<T>>>(
                    AccessTools.Method(typeof(ScpAttackAbilityBase<T>), "DamagePlayers"));
        }

        public void Warhead()
        {
            if (Area != null) return;
            if (!Enabled) return;
            Warheads++;
            foreach (var h in ReferenceHub.AllHubs.ToArray())
            {
                if (!Target(h)) continue;
                var role = h.roleManager.CurrentRole;
                if (role is IWarheadImmuneRole immune && immune.IsImmuneToWarhead()) continue;
                if (role is PlayerRoles.FirstPersonControl.IFpcRole fpc &&
                    !AlphaWarheadController.CanBeDetonated(fpc.FpcModule.Position)) continue;
                h.playerStats.DealDamage(new WarheadDamageHandler());
            }
        }

        public void Gas(bool active)
        {
            if (!active || !Enabled)
            {
                if (decontaminating.Count == 0) return;
                foreach (var h in decontaminating) Clear(h);
                decontaminating.Clear();
                nextGasCheck = 0;
                return;
            }
            if (NetworkTime.time < nextGasCheck) return;
            nextGasCheck = NetworkTime.time + .5;
            foreach (var h in decontaminating.ToArray())
                if (!Target(h) || h.GetLastKnownZone() != FacilityZone.LightContainment)
                {
                    Clear(h);
                    decontaminating.Remove(h);
                }
            foreach (var h in ReferenceHub.AllHubs.ToArray())
                if (Target(h) && h.GetLastKnownZone() == FacilityZone.LightContainment &&
                    !h.playerEffectsController.GetEffect<Decontaminating>().IsEnabled)
                {
                    h.playerEffectsController.EnableEffect<Decontaminating>();
                    decontaminating.Add(h);
                }
        }

        static void Clear(ReferenceHub h)
        {
            if (h == null || DecontaminationController.Singleton != null && DecontaminationController.Singleton.IsDecontaminating) return;
            h.playerEffectsController.DisableEffect<Decontaminating>();
        }
    }
}
