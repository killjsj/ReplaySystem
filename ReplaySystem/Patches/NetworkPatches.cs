using System;
using System.Reflection;
using HarmonyLib;
using InventorySystem.Items.Autosync;
using InventorySystem.Items.Keycards;
using InventorySystem.Items.Pickups;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using Mirror;

namespace ReplaySystem.Patches
{
    [HarmonyPatch(typeof(NetworkConnection))]
    internal static class NetworkConnectionPatch
    {
        [HarmonyPatch("Send", typeof(ArraySegment<byte>), typeof(int))]
        [HarmonyPrefix]
        public static void Prefix(NetworkConnection __instance, ArraySegment<byte> __0, int __1) =>
            Plugin.Capture(__instance, __0, __1);
    }

    // Mirror has already split the batch but has not consumed its message id.
    [HarmonyPatch(typeof(NetworkServer))]
    internal static class IncomingMessagePatch
    {
        [HarmonyPatch("UnpackAndInvoke")]
        [HarmonyPrefix]
        public static void Prefix(NetworkConnectionToClient __0, NetworkReader __1, int __2)
        {
            var data = __1.buffer;
            if (__1.Remaining >= 2)
                Plugin.Capture(__0, new ArraySegment<byte>(data.Array, data.Offset + __1.Position, __1.Remaining), __2, true);
        }
    }

    [HarmonyPatch(typeof(NetworkBehaviour))]
    internal static class NetworkBehaviourPatch
    {
        [HarmonyPatch("SendRPCInternal")]
        [HarmonyPrefix]
        public static void CaptureRpc(NetworkBehaviour __instance, string __0, int __1,
            NetworkWriter __2, int __3, bool __4) => RpcTrack.Capture(__instance, __0, __1, __2, __3, __4);

        [HarmonyPatch(nameof(NetworkBehaviour.ClearAllDirtyBits))]
        [HarmonyPrefix]
        public static void BeforeClear(NetworkBehaviour __instance) => WorldCapture.BeforeClear(__instance);
    }

    [HarmonyPatch]
    internal static class DestroyObjectPatch
    {
        // DestroyMode is private in Mirror. Match the identity overload.
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() => AccessTools.FirstMethod(typeof(NetworkServer), method =>
            method.Name == "DestroyObject" && method.GetParameters()[0].ParameterType == typeof(NetworkIdentity));

        [HarmonyPrefix]
        public static void Prefix(NetworkIdentity __0) => WorldCapture.BeforeDestroy(__0);
    }

    [HarmonyPatch(typeof(AutosyncRpc))]
    internal static class AutosyncRpcPatch
    {
        [HarmonyPatch("HandleSending")]
        [HarmonyPrefix]
        public static void Prefix(AutosyncRpc __instance, AutosyncMessage __0) => RpcTrack.CaptureItem(__instance, __0);
    }

    [HarmonyPatch(typeof(PickupStandardPhysics))]
    internal static class PickupPhysicsPatch
    {
        [HarmonyPatch("UpdateServer")]
        [HarmonyPrefix]
        public static bool Prefix(PickupStandardPhysics __instance) => ItemStage.UseLivePhysics(__instance);
    }

    [HarmonyPatch(typeof(SerialNumberDetail))]
    internal static class KeycardNumberPatch
    {
        // A newly spawned replay dummy has no authenticated UserId. The stock
        // card generator uses it as a dictionary key, including for scientists.
        [HarmonyPatch("GetNumberForPlayer")]
        [HarmonyPrefix]
        public static bool Prefix(ReferenceHub __0, ref ulong __result)
        {
            if (__0 == null || !ReferenceEquals(__0, ItemStage.AddingFor)) return true;
            __result = __0.netId;
            return false;
        }
    }

    [HarmonyPatch(typeof(PlayerEvents))]
    internal static class VoiceMessagePatch
    {
        [HarmonyPatch(nameof(PlayerEvents.OnSendingVoiceMessage))]
        [HarmonyPostfix]
        public static void Postfix(PlayerSendingVoiceMessageEventArgs __0) => VoiceCapture.Record(__0);
    }
}
