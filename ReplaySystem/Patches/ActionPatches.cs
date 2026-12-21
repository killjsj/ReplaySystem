using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using InventorySystem.Items.ThrowableProjectiles;
using InventorySystem.Items.Usables.Scp1344;
using Mirror;
using InventorySystem.Items.Usables;
using PlayerRoles.FirstPersonControl.Thirdperson;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers.Wearables;
using PlayerRoles.PlayableScps.Scp953;
using PlayerRoles.Subroutines;
using PlayerRoles.ChaosCar;
using Utils;
using Utils.Networking;

namespace ReplaySystem.Patches
{
    // An emulated driver is controllable, but has no local input or camera.
    // Do not run the first-person teleport loop on a server dummy.
    [HarmonyPatch(typeof(ChaosCarPositionOverrideReceiver), "FixedUpdate")]
    internal static class DummyCarPatch
    {
        [HarmonyPrefix]
        static bool Prefix(ChaosCarPositionOverrideReceiver __instance) =>
            __instance.Owner == null || !__instance.Owner.IsDummy;
    }

    // Joining actors have no receiving client. The stock join path also appends to a shared
    // payload writer without resetting it, which can overflow during a large seek.
    [HarmonyPatch(typeof(WearableSync), "OnHubAdded")]
    internal static class ActorWearableJoinPatch
    {
        [HarmonyPrefix]
        public static bool Prefix(ReferenceHub __0) => !Director.IsActor(__0);
    }

    [HarmonyPatch(typeof(Scp914.Scp914Upgrader), nameof(Scp914.Scp914Upgrader.Upgrade))]
    internal static class UpgradePlayersPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Scp914.Scp914Mode __1, Scp914.Scp914KnobSetting __2) =>
            ActionCapture.Process914(__1, __2);
    }

    [HarmonyPatch(typeof(SubroutineBase))]
    internal static class SubroutineBroadcastPatch
    {
        [HarmonyPatch("ServerSendRpc", typeof(bool))]
        [HarmonyPrefix]
        public static bool Prefix(SubroutineBase __instance, bool __0, out SubroutineBase __state)
        {
            ActionCapture.Begin(__instance, __0, out __state);
            return !__0 || !Director.Replaying(__instance);
        }

        [HarmonyPatch("ServerSendRpc", typeof(bool))]
        [HarmonyFinalizer]
        public static void Finalizer(SubroutineBase __state) => ActionCapture.Finish(__state);
    }

    [HarmonyPatch(typeof(SubroutineMessage))]
    internal static class SubroutineMessagePatch
    {
        // Observe the original writer once. Some abilities dequeue events during serialization.
        [HarmonyPatch(nameof(SubroutineMessage.Write))]
        [HarmonyTranspiler]
        public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions) =>
            Transpilers.MethodReplacer(instructions,
                AccessTools.Method(typeof(SubroutineBase), nameof(SubroutineBase.ServerWriteRpc)),
                AccessTools.Method(typeof(ActionCapture), nameof(ActionCapture.WriteAbility)));
    }

    [HarmonyPatch(typeof(SubroutineBase))]
    internal static class SubroutineTargetPatch
    {
        // ReferenceHub.Start may run after the replay has already closed.
        // The stock writer cannot serialize an unassigned disguise.
        [HarmonyPatch("ServerSendRpc", typeof(ReferenceHub))]
        [HarmonyPrefix]
        public static bool Prefix(SubroutineBase __instance) =>
            !Director.Replaying(__instance) &&
                (!(__instance is Scp953DisguiseController disguise) || disguise.CurrentDisguise != null);
    }

    [HarmonyPatch(typeof(SubcontrollerRpcHandler.SubcontrollerRpcMessage))]
    internal static class ModelMessagePatch
    {
        [HarmonyPatch(MethodType.Constructor, typeof(NetworkWriter), typeof(CharacterModel), typeof(int))]
        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __0, CharacterModel __1, int __2) => ActionCapture.Model(__0, __1, __2);
    }

    [HarmonyPatch(typeof(InventorySystem.Items.Firearms.Modules.AudioModule))]
    internal static class GunAudioPatch
    {
        [HarmonyPatch("ServerSendToNearbyPlayers")]
        [HarmonyPrefix]
        public static void Prefix(InventorySystem.Items.Firearms.Modules.AudioModule __instance, int __0,
            AudioPooling.MixerChannel __1, float __2, float __3)
        {
            if (__1 == AudioPooling.MixerChannel.Weapons)
                Director.Events?.GunSound(__instance, __0, __2, __3);
        }
    }

    [HarmonyPatch(typeof(PlayerRoles.Spectating.SpectatorRole))]
    internal static class ReplaySpectatorPatch
    {
        [HarmonyPatch("ReadyToRespawn", MethodType.Getter)]
        [HarmonyPostfix]
        public static void Postfix(PlayerRoles.Spectating.SpectatorRole __instance, ref bool __result)
        {
            if (__result && __instance.TryGetOwner(out var owner) && owner.IsDummy && Director.IsActor(owner))
                __result = false;
        }
    }

    [HarmonyPatch]
    internal static class WarheadSubtitlesPatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<Subtitles.SubtitleMessage>();

        [HarmonyPrefix]
        public static void Prefix(Subtitles.SubtitleMessage __0)
        {
            if (Director.Events != null && __0.SubtitleParts?.Length == 1 &&
                SceneCapture.Warhead(__0.SubtitleParts[0].Subtitle))
                Director.Events.Scene.Record(__0);
        }
    }

    [HarmonyPatch]
    internal static class CassiePatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<Cassie.CassieTtsPayload>();

        [HarmonyPrefix]
        public static bool Prefix(Cassie.CassieTtsPayload __0)
        {
            // Let the live queue and its callbacks run. A live deployment must
            // not replace the take's recorded unit, faction and subtitles.
            var current = Cassie.CassieAnnouncementDispatcher.CurrentAnnouncement;
            if (Director.Playing && current is Cassie.CassieWaveAnnouncement &&
                current.Payload.Content == __0.Content) return false;
            Director.Events?.Scene.Record(__0);
            return true;
        }
    }

    [HarmonyPatch]
    internal static class WavePatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<Respawning.WaveUpdateMessage>();

        [HarmonyPrefix]
        public static void Prefix(Respawning.WaveUpdateMessage __0)
        {
            if (__0.IsTrigger || __0.IsSpawn || __0.IsMax) Director.Events?.Scene.Record(__0);
        }
    }

    [HarmonyPatch]
    internal static class DeconPatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<LightContainmentZoneDecontamination.DecontaminationAnnouncementMessage>();

        [HarmonyPrefix]
        public static void Prefix(LightContainmentZoneDecontamination.DecontaminationAnnouncementMessage __0) =>
            Director.Events?.Scene.Record(__0);
    }

    internal static class PublicMessage
    {
        public static MethodInfo Send<T>() where T : struct, NetworkMessage =>
            AccessTools.Method(typeof(NetworkUtils), nameof(NetworkUtils.SendToAuthenticated)).MakeGenericMethod(typeof(T));
    }

    [HarmonyPatch]
    internal static class ItemUsePatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<StatusMessage>();

        [HarmonyPrefix]
        public static void Prefix(StatusMessage __0) => Director.Events?.Use(
            __0.Status == StatusMessage.StatusType.Start ? RpcTrack.Interaction.Start : RpcTrack.Interaction.Cancel, __0.ItemSerial);
    }

    [HarmonyPatch]
    internal static class ThrowableAudioPatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<ThrowableNetworkHandler.ThrowableItemAudioMessage>();

        [HarmonyPrefix]
        public static void Prefix(ThrowableNetworkHandler.ThrowableItemAudioMessage __0) => ActionCapture.Throw(__0);
    }

    [HarmonyPatch]
    internal static class Scp1344InspectPatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<Scp1344StatusMessage>();

        [HarmonyPrefix]
        public static void Prefix(Scp1344StatusMessage __0) => ActionCapture.Inspect1344(__0);
    }

    [HarmonyPatch(typeof(EffectGrenade), nameof(EffectGrenade.ServerFuseEnd))]
    internal static class GrenadeOwnerPatch
    {
        [HarmonyPrefix]
        public static void Prefix(EffectGrenade __instance, out uint __state)
        {
            __state = ActionCapture.Thrower;
            ActionCapture.Thrower = __instance.PreviousOwner.NetId;
        }

        [HarmonyFinalizer]
        public static void Finalizer(uint __state) => ActionCapture.Thrower = __state;
    }

    [HarmonyPatch(typeof(ExplosionUtils), nameof(ExplosionUtils.ServerExplode),
        typeof(UnityEngine.Vector3), typeof(Footprinting.Footprint), typeof(ExplosionType))]
    internal static class DirectExplosionOwnerPatch
    {
        [HarmonyPrefix]
        public static void Prefix(Footprinting.Footprint __1, out uint __state)
        {
            __state = ActionCapture.Thrower;
            ActionCapture.Thrower = __1.NetId;
        }

        [HarmonyFinalizer]
        public static void Finalizer(uint __state) => ActionCapture.Thrower = __state;
    }

    [HarmonyPatch]
    internal static class GrenadeExplosionPatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => PublicMessage.Send<ExplosionUtils.GrenadeExplosionMessage>();

        [HarmonyPrefix]
        public static void Prefix(ExplosionUtils.GrenadeExplosionMessage __0) => ActionCapture.Explosion(__0);
    }
}
