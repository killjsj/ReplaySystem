using System;
using System.Collections.Generic;
using System.Linq;
using CommandSystem;
using HarmonyLib;
using Mirror;
using RemoteAdmin;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem.Patches
{
    // RA dispatch reads the live handler. Suggestions use a separate array
    // populated once by the host QueryProcessor, sometimes before LabAPI loads.
    [HarmonyPatch(typeof(QueryProcessor))]
    internal static class CommandHintPatch
    {
        static readonly System.Reflection.FieldInfo Cache = AccessTools.Field(typeof(QueryProcessor), "_commands");
        static readonly AccessTools.FieldRef<QueryProcessor, bool> Synced =
            AccessTools.FieldRefAccess<QueryProcessor, bool>("_commandsSynced");
        static readonly Action<QueryProcessor, QueryProcessor.CommandData[]> Send =
            AccessTools.MethodDelegate<Action<QueryProcessor, QueryProcessor.CommandData[]>>(
                AccessTools.Method(typeof(QueryProcessor), "TargetUpdateCommandList"));
        static readonly Func<List<ICommand>, QueryProcessor.CommandData[]> Parse =
            AccessTools.MethodDelegate<Func<List<ICommand>, QueryProcessor.CommandData[]>>(
                AccessTools.Method(typeof(QueryProcessor), "ParseCommandsToStruct"));
        static QueryProcessor.CommandData[] published;

        public static void Initialize()
        {
            // LabAPI creates a distinct parent per handler before Plugin.Enable.
            // Check the live instances, not a second tree built by Director.Create().
            foreach (var handler in new CommandHandler[] { CommandProcessor.RemoteAdminCommandHandler,
                GameCore.Console.ConsoleCommandHandler })
            {
                if (!handler.TryGetCommand("replay", out var cmd) || !(cmd is Director parent))
                {
                    Logger.Warn($"Could not register replay in {handler.GetType().Name}. Check for a command conflict.");
                    continue;
                }
                parent.LoadGeneratedCommands();
            }
            StaticUnityMethods.OnLateUpdate += Refresh;
            Refresh();
        }

        [HarmonyPatch("Start")]
        [HarmonyPostfix]
        static void AfterStart(QueryProcessor __instance)
        {
            if (__instance.isLocalPlayer) Refresh();
        }

        [HarmonyPatch("SyncCommandsToClient")]
        [HarmonyPrefix]
        static void Prefix() => Refresh();

        public static void Refresh()
        {
            if (!NetworkServer.active) return;
            var current = (QueryProcessor.CommandData[])Cache.GetValue(null);
            if (current != null && ReferenceEquals(current, published) &&
                current.Length > 0 && current[0].Command == "replay" && !current[0].Hidden) return;
            if (!CommandProcessor.RemoteAdminCommandHandler.TryGetCommand("replay", out var command) ||
                !(command is Director parent) || !parent.AllCommands.Any()) return;
            try
            {
                var commands = CommandProcessor.RemoteAdminCommandHandler.AllCommands.ToList();
                commands.Remove(parent);
                commands.Insert(0, parent);
                Publish(Parse(commands));
                StaticUnityMethods.OnLateUpdate -= Refresh;
            }
            catch (Exception e)
            {
                StaticUnityMethods.OnLateUpdate -= Refresh;
                Logger.Warn("RA command hints: " + e.Message);
            }
        }

        static bool IsReplay(QueryProcessor.CommandData entry) =>
            entry.Command == "replay" || entry.AliasOf == "replay" ||
            entry.Command?.StartsWith("replay ", StringComparison.Ordinal) == true;

        static void Publish(QueryProcessor.CommandData[] data)
        {
            Cache.SetValue(null, data);
            published = data;
            foreach (var hub in ReferenceHub.AllHubs)
            {
                if (hub == null || hub.isLocalPlayer || hub.IsDummy || hub.queryProcessor == null ||
                    !hub.serverRoles.RemoteAdmin || !Synced(hub.queryProcessor)) continue;
                try { Send(hub.queryProcessor, data); }
                catch (Exception e) { Logger.Warn("Could not update RA hints: " + e.Message); }
            }
        }

        public static void Unload(Plugin plugin)
        {
            StaticUnityMethods.OnLateUpdate -= Refresh;
            LabApi.Loader.CommandLoader.UnregisterCommands(plugin);
            if (published != null && NetworkServer.active && Cache.GetValue(null) is QueryProcessor.CommandData[] current)
                Publish(current.Where(c => !IsReplay(c)).ToArray());
            published = null;
        }
    }
}
