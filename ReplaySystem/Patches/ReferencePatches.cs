using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using InventorySystem.Items.Identifiers;
using InventorySystem.Items.Pickups;
using Mirror;
using PlayerRoles.Subroutines;
using Utils.Networking;

namespace ReplaySystem.Patches
{
    [HarmonyPatch(typeof(NetworkWriterExtensions))]
    internal static class NetworkReferencePatch
    {
        [HarmonyPatch(nameof(NetworkWriterExtensions.WriteNetworkIdentity))]
        [HarmonyPrefix]
        public static void Identity(NetworkWriter __0) => RpcReferences.Identity(__0);

        [HarmonyPatch(nameof(NetworkWriterExtensions.WriteTransform))]
        [HarmonyPrefix]
        public static void Transform(NetworkWriter __0) => RpcReferences.Identity(__0);

        [HarmonyPatch(nameof(NetworkWriterExtensions.WriteGameObject))]
        [HarmonyPrefix]
        public static void GameObject(NetworkWriter __0) => RpcReferences.Identity(__0);

        [HarmonyPatch(nameof(NetworkWriterExtensions.WriteNetworkBehaviour))]
        [HarmonyPrefix]
        public static void Behaviour(NetworkWriter __0) => RpcReferences.Behaviour(__0);
    }

    [HarmonyPatch]
    internal static class PlayerReferencePatch
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(ReferenceHubReaderWriter), nameof(ReferenceHubReaderWriter.WriteReferenceHub));
            yield return AccessTools.Method(typeof(RecyclablePlayerIdReaderWriter), nameof(RecyclablePlayerIdReaderWriter.WriteRecyclablePlayerId));
        }

        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __0) => RpcReferences.Player(__0);
    }

    [HarmonyPatch(typeof(PickupSyncInfoSerializer))]
    internal static class PickupReferencePatch
    {
        [HarmonyPatch(nameof(PickupSyncInfoSerializer.WritePickupSyncInfo))]
        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __0) => RpcReferences.Pickup(__0);
    }

    [HarmonyPatch]
    internal static class ItemReferencePatch
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod()
        {
            var generated = typeof(ItemIdentifier).Assembly.GetType("Mirror.GeneratedNetworkCode", true);
            return AccessTools.Method(generated, "_Write_" + typeof(ItemIdentifier).FullName);
        }

        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __0) => RpcReferences.Item(__0);
    }

    [HarmonyPatch(typeof(AbilityCooldown))]
    internal static class CooldownPatch
    {
        [HarmonyPatch(nameof(AbilityCooldown.WriteCooldown))]
        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __0) => RpcReferences.Cooldown(__0);
    }

    [HarmonyPatch(typeof(NetworkWriter))]
    internal static class WriterResetPatch
    {
        [HarmonyPatch(nameof(NetworkWriter.Reset))]
        [HarmonyPrefix]
        public static void Prefix(NetworkWriter __instance) => RpcReferences.Reset(__instance);
    }

    // Some Mono versions inline Reset. Also clear marks when taking a pooled writer.
    [HarmonyPatch(typeof(NetworkWriterPool))]
    internal static class WriterPoolPatch
    {
        [HarmonyPatch(nameof(NetworkWriterPool.Get))]
        [HarmonyPostfix]
        public static void Postfix(NetworkWriterPooled __result) => RpcReferences.Reset(__result);
    }
}
