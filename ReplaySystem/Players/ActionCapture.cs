using System;
using System.Collections.Generic;
using InventorySystem.Items.ThrowableProjectiles;
using InventorySystem.Items.Usables.Scp1344;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using PlayerRoles.ChaosCar;
using PlayerRoles.FirstPersonControl.Thirdperson;
using PlayerRoles.PlayableScps.Scp953;
using PlayerRoles.Subroutines;
using PlayerStatsSystem;
using Utils;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    internal enum ActionKind : byte { Ability, Model, Persistent, Throw, Explosion, Inspect1344, OwnedExplosion, Process914, Speaker }

    internal sealed class ActionCapture
    {
        readonly NetworkWriter actors = new(), events = new(), states = new();
        readonly HashSet<Type> reported = new();
        readonly HashSet<uint> dead = new();
        [ThreadStatic] static SubroutineBase broadcast;
        public int Abilities, Models;

        public static void Death(ReferenceHub hub, DamageHandlerBase handler) => Director.Actions?.dead.Add(hub.netId);

        internal static void Begin(SubroutineBase __instance, bool __0, out SubroutineBase __state)
        {
            __state = broadcast;
            broadcast = __0 && Director.Actions != null ? __instance : null;
        }

        internal static void Finish(SubroutineBase __state) => broadcast = __state;

        internal static void WriteAbility(SubroutineBase ability, NetworkWriter writer)
        {
            // Mono may inline NetworkWriterPool.Get inside SubroutineMessage.Write.
            // This writer is the fresh body, before the first ability field.
            RpcReferences.Reset(writer);
            ability.ServerWriteRpc(writer);
            var capture = Director.Actions;
            if (capture == null || ability != broadcast || Stateful(ability) ||
                !ability.Role.TryGetOwner(out var owner)) return;
            if (Append(capture.events, ActionKind.Ability, owner, ability.SyncIndex, writer)) capture.Abilities++;
        }

        internal static void Model(NetworkWriter __0, CharacterModel __1, int __2)
        {
            var capture = Director.Actions;
            if (capture == null || __1 == null || __1.OwnerHub == null || __2 < 0 || __2 > 255) return;
            if (Append(capture.events, ActionKind.Model, __1.OwnerHub, (byte)__2, __0)) capture.Models++;
        }

        static bool Append(NetworkWriter target, ActionKind kind, ReferenceHub hub, byte slot, NetworkWriter source)
        {
            if (Director.RecordingArea?.Contains(hub) == false) return false;
            int start = target.Position;
            try
            {
                using var payload = NetworkWriterPool.Get();
                if (!Director.Events.References.Encode(source, payload)) return false;
                target.WriteByte((byte)kind);
                target.WriteUInt(hub.netId);
                target.WriteRoleType(hub.GetRoleId());
                target.WriteByte(slot);
                target.WriteArraySegmentAndSize(payload.ToArraySegment());
                return true;
            }
            catch (Exception e) { target.Position = start; Logger.Warn(e.Message); return false; }
        }

        internal static void Throw(ThrowableNetworkHandler.ThrowableItemAudioMessage __0)
        {
            var w = Director.Actions?.events;
            if (w == null || Director.RecordingArea?.OwnsItem(__0.Serial) == false) return;
            w.WriteByte((byte)ActionKind.Throw);
            w.WriteUShort(__0.Serial);
            w.WriteByte((byte)__0.Request);
        }

        // Inspecting immediately changes back to Idle in the same game call.
        internal static void Inspect1344(Scp1344StatusMessage __0)
        {
            var w = Director.Actions?.events;
            if (w == null || Director.RecordingArea?.OwnsItem(__0.Serial) == false || __0.NewState != Scp1344Status.Inspecting) return;
            w.WriteByte((byte)ActionKind.Inspect1344);
            w.WriteUShort(__0.Serial);
        }

        internal static void Process914(Scp914.Scp914Mode mode, Scp914.Scp914KnobSetting setting)
        {
            var w = Director.Actions?.events;
            if (w == null || Director.RecordingArea != null) return;
            w.WriteByte((byte)ActionKind.Process914);
            w.WriteByte((byte)mode);
            w.WriteByte((byte)setting);
        }

        [ThreadStatic] internal static uint Thrower;

        internal static void Explosion(ExplosionUtils.GrenadeExplosionMessage __0) =>
            Director.Actions?.RecordBlast(__0, Thrower);

        internal void RecordBlast(ExplosionUtils.GrenadeExplosionMessage message, uint owner)
        {
            if (Director.RecordingArea?.Contains(message.Pos.Position) == false) return;
            events.WriteByte((byte)(owner == 0 ? ActionKind.Explosion : ActionKind.OwnedExplosion));
            if (owner != 0) events.WriteUInt(owner);
            events.Write(message);
        }

        internal void RecordAction(ActionKind kind, ReferenceHub actor, byte slot, NetworkWriter body)
        {
            if (!Append(events, kind, actor, slot, body)) return;
            if (kind == ActionKind.Model) Models++; else Abilities++;
        }

        // Only pure public state writers are sampled. Attacks, sounds and other
        // one-shots stay on the event track, never fired by a manual seek.
        static bool Stateful(SubroutineBase ability) => ability.GetType().Name is
            "Scp049CallAbility" or "Scp096StateController" or "Scp096RageCycleAbility" or
            "Scp106SinkholeController" or "Scp3114Identity" or "Scp953DisguiseController" or "Scp953PounceAbility" or
            "Scp173ObserversTracker" or "Scp173BreakneckSpeedsAbility" or "Scp939FocusAbility" or
            "Scp939LungeAbility" or "Scp079CurrentCameraSync" or "ChaosCarSynchronizer" or "Scp079SpeakerAbility" or "Scp3114Dance" or "ZombieBloodlustAbility";

        readonly Dictionary<uint, uint> roles = new();
        internal static void RoleSet(ReferenceHub hub)
        {
            var capture = Director.Actions;
            if (capture == null || hub == null) return;
            capture.roles.TryGetValue(hub.netId, out uint count);
            capture.roles[hub.netId] = count + 1;
        }

        public void Add(Player p)
        {
            uint id = p.NetworkId;
            if (p.IsAlive) dead.Remove(id);
            actors.WriteUInt(id);
            roles.TryGetValue(id, out uint roleSet);
            PlayerFrame.Write(actors, p, dead.Contains(id), roleSet);
            if (!(p.RoleBase is ISubroutinedRole role)) return;
            foreach (var ability in role.SubroutineModule.AllSubroutines)
            {
                if (ability == null || !Stateful(ability)) continue;
                if (ability is Scp953DisguiseController disguise && disguise.CurrentDisguise == null) continue;
                using var w = NetworkWriterPool.Get();
                try
                {
                    if (ability is ChaosCarSynchronizer car && p.IsDummy)
                    {
                        var body = StageWriter.CarBody(car.CastRole);
                        if (body == null) continue;
                        new ChaosCarFrame(body, false, 0).Serialize(w);
                    }
                    else ability.ServerWriteRpc(w);
                    Append(states, ActionKind.Persistent, p.ReferenceHub, ability.SyncIndex, w);
                }
                catch (Exception e)
                {
                    // A pooled role may not have initialized all of its state yet.
                    if (reported.Add(ability.GetType()))
                        Logger.Warn($"Skipped {ability.GetType().Name} state: {e.Message}");
                }
            }
        }

        // A broadcast visits Send once per connection. Keep one listener's stream per
        // controller and sample interval, including repeated identical Opus frames.
        readonly Dictionary<byte, int> listeners = new();
        internal void Speaker(int connection, int channel, ArraySegment<byte> packet)
        {
            if (packet.Count < 6 || packet.Count > 517 || channel < 0 || channel > 1 ||
                BitConverter.ToUInt16(packet.Array, packet.Offset + 3) != packet.Count - 5) return;
            byte controller = packet.Array[packet.Offset + 2];
            if (Director.RecordingArea is ReplayArea area)
            {
                bool inside = false;
                foreach (var toy in LabApi.Features.Wrappers.SpeakerToy.List)
                    if (!toy.IsDestroyed && toy.ControllerId == controller && area.Contains(toy.Position)) { inside = true; break; }
                if (!inside) return;
            }
            if (listeners.TryGetValue(controller, out int first) && first != connection) return;
            listeners[controller] = connection;
            events.WriteByte((byte)ActionKind.Speaker);
            events.WriteByte((byte)channel);
            events.WriteBytes(packet.Array, packet.Offset + 2, packet.Count - 2);
        }

        internal readonly NetworkWriter Contacts = new();
        internal readonly NetworkWriter DamageLog = new();
        internal uint ShotSequence;

        // Review metadata only. The playback stage must never reapply this damage.
        public static void Damage(ReferenceHub target, DamageHandlerBase handler)
        {
            var log = Director.Actions?.DamageLog;
            if (log == null || target == null || Director.RecordingArea?.Contains(target) == false || !(handler is StandardDamageHandler hit) ||
                !(hit.TotalDamageDealt > 0) || float.IsInfinity(hit.TotalDamageDealt)) return;
            log.WriteByte(0);
            log.WriteUInt(handler is FirearmDamageHandler ? Patches.ShotCapture.CurrentId : 0);
            uint attacker = handler is AttackerDamageHandler attack ? attack.Attacker.NetId : 0u;
            if (Director.RecordingArea is ReplayArea area && (!ReferenceHub.TryGetHubNetID(attacker, out var source) ||
                !area.Contains(source))) attacker = 0;
            log.WriteUInt(attacker);
            log.WriteUInt(target.netId);
            log.WriteFloat(hit.TotalDamageDealt);
            log.WriteBool(handler is FirearmDamageHandler);
            log.WriteByte((byte)hit.Hitbox);
        }

        public void Drain(NetworkWriter w)
        {
            w.WriteDouble(NetworkTime.time);
            w.WriteArraySegmentAndSize(actors.ToArraySegment());
            w.WriteArraySegmentAndSize(states.ToArraySegment());
            w.WriteArraySegmentAndSize(events.ToArraySegment());
            w.WriteArraySegmentAndSize(Contacts.ToArraySegment());
            w.WriteArraySegmentAndSize(DamageLog.ToArraySegment());
            DamageLog.Position = 0;
            actors.Position = events.Position = states.Position = Contacts.Position = 0;
            listeners.Clear();
        }
    }
}
