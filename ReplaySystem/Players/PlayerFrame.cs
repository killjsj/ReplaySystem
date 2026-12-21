using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers.Wearables;
using PlayerStatsSystem;
using UnityEngine;

namespace ReplaySystem
{
    // The effect controller publishes intensity by index. Replaying its SyncList
    // prevents a poison or explosion effect running server damage a second time.
    internal sealed class PlayerFrame
    {
        static readonly AccessTools.FieldRef<PlayerEffectsController, SyncList<byte>> Intensities =
            AccessTools.FieldRefAccess<PlayerEffectsController, SyncList<byte>>("_syncEffectsIntensity");

        // CharacterClassManager._hub is initialized after the first dummy pose.
        // Set its backing flag and the public stat together, even on the spawn tick.
        static readonly AccessTools.FieldRef<CharacterClassManager, bool> GodMode =
            AccessTools.FieldRefAccess<CharacterClassManager, bool>("_godMode");

        public string Name;
        public bool Died;
        public uint RoleSet;
        public AdminFlags Flags;
        public float Health, Maximum, Shield, Ahp, MaxAhp, Stamina;
        public Vector3 Scale;
        public WearableElements Wearables;
        public byte[] Effects;

        public static void Write(NetworkWriter w, Player player, bool died, uint roleSet)
        {
            var hub = player.ReferenceHub;
            w.WriteString(hub.nicknameSync.Network_displayName ?? player.Nickname ?? "");
            w.WriteBool(died);
            w.WriteUInt(roleSet);
            w.WriteByte((byte)hub.playerStats.GetModule<AdminFlagsStat>().Flags);
            w.WriteFloat(player.Health);
            w.WriteFloat(player.MaxHealth);
            w.WriteFloat(player.HumeShield);
            w.WriteFloat(player.ArtificialHealth);
            w.WriteFloat(player.MaxArtificialHealth);
            w.WriteFloat(player.StaminaRemaining);
            w.WriteVector3(player.Scale);
            w.WriteByte((byte)WearableSync.GetFlags(hub));
            var values = Intensities(hub.playerEffectsController);
            w.WriteUShort(checked((ushort)values.Count));
            for (int i = 0; i < values.Count; i++)
            {
                if (values[i] == 0) continue;
                w.WriteUShort((ushort)i);
                w.WriteByte(values[i]);
            }
            w.WriteUShort(ushort.MaxValue);
        }

        static float Stat(NetworkReader r)
        {
            float value = r.ReadFloat();
            if (float.IsInfinity(value) || float.IsNaN(value)) throw new InvalidDataException("Invalid player stat");
            return value;
        }

        public PlayerFrame(NetworkReader r, bool hasFlags, bool hasRoleSet)
        {
            Name = r.ReadString();
            Died = r.ReadBool();
            if (hasRoleSet) RoleSet = r.ReadUInt();
            if (hasFlags) Flags = (AdminFlags)r.ReadByte();
            Health = Stat(r);
            Maximum = Stat(r);
            Shield = Stat(r);
            Ahp = Stat(r);
            MaxAhp = Stat(r);
            Stamina = Stat(r);
            Scale = r.ReadVector3();
            Wearables = (WearableElements)r.ReadByte();
            int count = r.ReadUShort();
            if (count > 4096 || !(Scale.sqrMagnitude < 1e8f)) throw new InvalidDataException("Invalid player snapshot");
            Effects = new byte[count];
            for (int i = r.ReadUShort(); i != ushort.MaxValue; i = r.ReadUShort())
            {
                if (i >= count) throw new InvalidDataException("Invalid status effect");
                Effects[i] = r.ReadByte();
            }
        }

        public void Apply(Dummy actor, ActorLife life)
        {
            var hub = actor.ReferenceHub;
            var admin = hub.playerStats.GetModule<AdminFlagsStat>();
            var flags = Flags & (AdminFlags.Noclip | AdminFlags.BypassMode | AdminFlags.GodMode);
            bool god = (flags & AdminFlags.GodMode) != 0;
            GodMode(hub.characterClassManager) = god;
            if (admin.Flags != flags) admin.Flags = flags;
            if (hub.nicknameSync.Network_displayName != Name) actor.DisplayName = Name;
            if (actor.IsAlive)
            {
                if (Maximum > 0 && actor.MaxHealth != Maximum) actor.MaxHealth = Maximum;
                if (actor.MaxArtificialHealth != MaxAhp) actor.MaxArtificialHealth = MaxAhp;
                life.ApplyVitals(this);
                if (Math.Abs(actor.StaminaRemaining - Stamina) > .001f) actor.StaminaRemaining = Stamina;
                if (actor.RoleBase is IFpcRole role && role.FpcModule.ModuleReady && actor.Scale != Scale)
                    actor.Scale = Scale;
            }
            var sync = Intensities(hub.playerEffectsController);
            if (sync.Count != Effects.Length) throw new InvalidDataException("Status effect layout mismatch");
            for (int i = 0; i < sync.Count; i++)
            {
                // Visibility and damage checks consult the actual effect, not the SyncList.
                var effect = hub.playerEffectsController.AllEffects[i];
                if (effect.Intensity != Effects[i] && (effect is CustomPlayerEffects.Invisible ||
                    effect is CustomPlayerEffects.Scp1344 || effect is CustomPlayerEffects.SpawnProtected))
                    effect.ServerSetState(Effects[i]);
                if (sync[i] != Effects[i]) sync[i] = Effects[i];
            }
            if (actor.RoleBase is IFpcRole && WearableSync.GetFlags(hub) != Wearables)
                hub.OverrideWearables(Wearables);
        }
    }
}
