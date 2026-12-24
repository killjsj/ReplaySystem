using HarmonyLib;
using LabApi.Events.Handlers;
using LabApi.Features.Console;
using Mirror;
using System;
using System.Threading;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using DisplayKit.Messages;

namespace ReplaySystem
{
    [HarmonyPatch(typeof(IdleMode), nameof(IdleMode.IdleModeActive), MethodType.Setter)]
    internal static class ReplayIdlePatch
    {
        [HarmonyPostfix]
        static void AfterChange() => Director.SetIdle(IdleMode.IdleModeActive);
    }

    public sealed class Plugin : LabApi.Loader.Features.Plugins.Plugin
    {
        public override string Name => "ReplaySystem";
        public override string Author => "ReplaySystem";
        public override string Description => "Record and replay Mirror message timelines";
        public override Version RequiredApiVersion => new Version(2, 0, 0);
        internal static Harmony Harmony { get; private set; }
        static Recorder active;

        sealed class Peer
        {
            public readonly int Id = Interlocked.Increment(ref nextPeer);
        }
        static int nextPeer;
        static ConditionalWeakTable<NetworkConnectionToClient, Peer> peers;
        static readonly HashSet<ushort> Ignored = new()
        {
            NetworkMessages.GetId<Hints.HintMessage>(),
            NetworkMessages.GetId<AddElementMessage>(), NetworkMessages.GetId<RemoveElementMessage>(),
            NetworkMessages.GetId<CanvasVisibilityMessage>(), NetworkMessages.GetId<UpdateCanvasMessage>(),
            NetworkMessages.GetId<CanvasConstructedMessage>(), NetworkMessages.GetId<ConstructCanvasMessage>(),
            NetworkMessages.GetId<DestroyCanvasMessage>()
        };

        // Lookup contains registered handlers. Outbound-only messages may have
        // no server handler, so include the stock game and Mirror types too.
        static readonly Dictionary<ushort,string> catalog = new();
        static void Index(Assembly assembly)
        {
            Type[] types;
            try { types = assembly.GetTypes(); }
            catch (ReflectionTypeLoadException error) { types = error.Types; }
            foreach (var type in types)
            {
                if (type == null || !type.IsValueType || type.ContainsGenericParameters ||
                    !typeof(NetworkMessage).IsAssignableFrom(type)) continue;
                ushort id = unchecked((ushort)Mirror.Extensions.GetStableHashCode(type.FullName));
                if (!Ignored.Contains(id)) catalog[id] = type.FullName;
            }
        }

        internal static void BeginPackets(string path, System.Diagnostics.Stopwatch clock)
        {
            var names = new Dictionary<ushort,string>(catalog);
            foreach (var pair in NetworkMessages.Lookup)
                if (!Ignored.Contains(pair.Key)) names[pair.Key] = pair.Value.FullName;
            nextPeer = 0;
            peers = new();
            active = new Recorder(path, clock, names);
            Logger.Info("Recording to " + path);
        }

        static void Restart()
        {
            Director.Stop();
            Director.Arm(true);
        }

        public override void Enable()
        {
            Index(typeof(NetworkMessage).Assembly);
            Index(typeof(ReferenceHub).Assembly);
            Director.Arm(false);
            try
            {
                Harmony = new Harmony("ReplaySystem.Capture");
                Harmony.PatchAll(typeof(Plugin).Assembly);
                PlayerStatsSystem.PlayerStats.OnAnyPlayerDied += ActionCapture.Death;
                PlayerStatsSystem.PlayerStats.OnAnyPlayerDied += ActorLife.Died;
                PlayerStatsSystem.PlayerStats.OnAnyPlayerDamaged += ActorLife.Damaged;
                PlayerStatsSystem.PlayerStats.OnAnyPlayerDamaged += ActionCapture.Damage;
                PlayerRoles.PlayerRoleManager.OnServerRoleSetFinalize += ActionCapture.RoleSet;
                PlayerEvents.InteractedDoor += ContactTrack.DoorUsed;
                PlayerEvents.InteractedToy += ContactTrack.ToyUsed;
                PlayerEvents.RequestedRaPlayerInfo += Director.RequestedRaPlayerInfo;
                PlayerEvents.SearchedToy += ContactTrack.ToySearched;
                InventorySystem.InventoryExtensions.OnItemAdded += ContactTrack.PickedUp;
                PlayerEvents.HitregApplyingDamage += PlayerImpacts.FilterShots;
                InventorySystem.Items.Usables.UsableItemsController.ServerOnUsingCompleted += RpcTrack.Completed;
                AppDomain.CurrentDomain.ProcessExit += Exit;
                Patches.CommandHintPatch.Initialize();
                StaticUnityMethods.OnLateUpdate += Director.Tick;
                ServerEvents.MapGenerating += Director.Generating;
                ServerEvents.MapGenerated += Director.Generated;
                ServerEvents.RoundRestarted += Restart;
                UnityEngine.Application.quitting += Quit;
            }
            catch { Disable(); throw; }
        }

        internal static void Capture(NetworkConnection connection, ArraySegment<byte> packet, int channel, bool incoming = false)
        {
            if (Director.Idle || !(connection is NetworkConnectionToClient client) || client.connectionId == 0 || packet.Count < 2) return;
            ushort type = BitConverter.ToUInt16(packet.Array, packet.Offset);
            if (Ignored.Contains(type)) return;
            if (!incoming && client.isAuthenticated)
            {
                if (type == NetworkMessages.GetId<Respawning.NamingRules.UnitNameMessage>())
                    Director.Events?.Scene.Unit(packet);
                if (type == NetworkMessages.GetId<VoiceChat.Networking.AudioMessage>())
                    Director.Actions?.Speaker(client.connectionId, channel, packet);
                Director.Observe(packet);
            }
            var writer = active;
            if (writer == null) return;
            try
            {
                var peer = peers.GetValue(client, _ => new Peer());
                writer.RecordPacket(client.connectionId, channel, packet, incoming, peer.Id,
                    client.identity == null ? 0 : client.identity.netId);
            }
            catch (Exception error)
            {
                var failed = Interlocked.CompareExchange(ref active, null, writer);
                if (failed != writer) return;
                Logger.Error("Replay stopped: " + error);
                try { failed.Dispose(); }
                catch (Exception closeError) { Logger.Error(closeError.ToString()); }
            }
        }

        static void Exit(object sender, EventArgs args) => StopPackets();

        static void Quit() => Director.Stop();

        internal static void StopPackets()
        {
            try { Interlocked.Exchange(ref active, null)?.Dispose(); }
            catch (Exception error) { Logger.Error(error.ToString()); }
        }

        public override void Disable()
        {
            StaticUnityMethods.OnLateUpdate -= Director.Tick;
            Patches.CommandHintPatch.Unload(this);
            PlayerStatsSystem.PlayerStats.OnAnyPlayerDied -= ActionCapture.Death;
            PlayerStatsSystem.PlayerStats.OnAnyPlayerDied -= ActorLife.Died;
            PlayerStatsSystem.PlayerStats.OnAnyPlayerDamaged -= ActorLife.Damaged;
            PlayerStatsSystem.PlayerStats.OnAnyPlayerDamaged -= ActionCapture.Damage;
            PlayerRoles.PlayerRoleManager.OnServerRoleSetFinalize -= ActionCapture.RoleSet;
            PlayerEvents.InteractedDoor -= ContactTrack.DoorUsed;
            PlayerEvents.InteractedToy -= ContactTrack.ToyUsed;
            PlayerEvents.RequestedRaPlayerInfo -= Director.RequestedRaPlayerInfo;
            PlayerEvents.SearchedToy -= ContactTrack.ToySearched;
            InventorySystem.InventoryExtensions.OnItemAdded -= ContactTrack.PickedUp;
            PlayerEvents.HitregApplyingDamage -= PlayerImpacts.FilterShots;
            InventorySystem.Items.Usables.UsableItemsController.ServerOnUsingCompleted -= RpcTrack.Completed;
            Director.Stop();
            Director.ClearActions();
            ServerEvents.MapGenerating -= Director.Generating;
            ServerEvents.MapGenerated -= Director.Generated;
            ServerEvents.RoundRestarted -= Restart;
            UnityEngine.Application.quitting -= Quit;
            AppDomain.CurrentDomain.ProcessExit -= Exit;
            try { Harmony?.UnpatchAll(Harmony.Id); }
            finally { Harmony = null; StopPackets(); }
        }
    }
}
