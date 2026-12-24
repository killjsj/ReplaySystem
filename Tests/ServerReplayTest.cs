// LabApi test plugin, compiled separately and only enabled in an isolated test server.
using System;
using System.IO;
using System.Reflection;
using System.Collections.Generic;
using HarmonyLib;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using VoiceChat;
using VoiceChat.Networking;
using VoiceChat.Codec;
using VoiceChat.Codec.Enums;
using System.Linq;
using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerRoles.Subroutines;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers;
using InventorySystem.Items.Usables.Scp1344;
using PlayerRoles.PlayableScps.Scp096;
using InventorySystem.Items.ThrowableProjectiles;
using Usage = InventorySystem.Items.Usables.StatusMessage;
using Utils;
using PlayerRoles.FirstPersonControl.Spawnpoints.SpawnSequences.NtfHelicopter;
using MapGeneration;
using ReplaySystem;
using Mirror;
using InventorySystem.Items;
using InventorySystem.Items.Identifiers;
using InventorySystem.Items.Pickups;
using Utils.Networking;
using UnityEngine;

public sealed partial class ServerReplayTest : LabApi.Loader.Features.Plugins.Plugin
{
    public override string Name => "CinemaTest";
    public override string Author => "Test";
    public override string Description => "Local server integration test";
    public override Version RequiredApiVersion => new Version(2, 0, 0);

    string label;
    bool load;
    int phase, rpcCount, priorActions, priorSpeech;
    float start;
    uint recorded, received;
    Dummy original, scp, victim, gunner, joined;
    static int timerPackets, deconPackets, announcements, warheadPackets;
    readonly List<Dummy> otherScps = new();
    static readonly RoleTypeId[] skillRoles = { RoleTypeId.Scp049, RoleTypeId.Scp0492, RoleTypeId.Scp079,
        RoleTypeId.Scp106, RoleTypeId.Scp173, RoleTypeId.Scp3114, RoleTypeId.Scp939, RoleTypeId.Scp953 };
    static readonly Dictionary<string, int> skillCounts = new();
    static readonly HashSet<RoleTypeId> skillSources = new();
    Item medicine, grenade, goggles;
    InventorySystem.Items.Firearms.Firearm pistol;
    static readonly List<ushort> shots = new();
    static bool mixing;
    string first, second, other;
    uint secondActor;
    static int impacts, eyewear;
    static ushort victimSerial;
    static uint ragdollAsset, grenadeAsset;
    static int projectiles;
    TimeGrenade projectile;
    static ushort currentMedicine;
    static int attacks, states, throws, blasts, starts, cancels, bodies;
    static Scp096RageState rage;
    static void CheckPlayer(bool early)
    {
        var actor = Actor();
        var controller = actor.ReferenceHub.playerEffectsController;
        int slot = Array.FindIndex(controller.AllEffects, e => e is CustomPlayerEffects.MovementBoost);
        var sync = (SyncList<byte>)AccessTools.Field(typeof(PlayerEffectsController), "_syncEffectsIntensity").GetValue(controller);
        Log($"Actor hp={actor.Health} name={actor.DisplayName} boost={sync[slot]} states={states} rage={rage}, attacks={attacks} throws={throws} blasts={blasts} starts={starts} cancels={cancels} bodies={bodies}");
        if (!actor.Inventory.UserInventory.Items.TryGetValue(currentMedicine, out var item) || item.ItemTypeId != ItemType.Medkit)
            throw new Exception("Wrong usable serial");
        if (actor.ReferenceHub.nicknameSync.Network_displayName != "Performer" || actor.Health != (early ? 83 : 60) || sync[slot] != (early ? 5 : 0))
            throw new Exception("Actor stats mismatch");
        if (states == 0 || (early && rage != Scp096RageState.Docile)) throw new Exception("Missing SCP state");
    }
    Pickup dropped;
    Item held;
    bool reclaimed;
    Pickup[] scene, copies;
    Pickup late, anchor;
    uint actorId;
    static int voicePackets, samples;
    static readonly float[] decoded = new float[5760];
    static OpusDecoder decoder;
    static Dummy listener;
    static Func<ReferenceHub, NetworkConnectionToClient, VoiceMessage, bool> deliver;
    static TestConnection sink;
    static TextToy prop, decodedToy, retained;
    static uint virtualId, dictionaryId, flashId;
    static int flashes, parentCalls;
    static int deployCalls;
    const ushort DeployHash = unchecked((ushort)-564248498);
    const ushort ParentHash = unchecked((ushort)-342419096);
    byte[] referenceProbe;
    static PrimitiveObjectToy flashModel;
    static InteractableToy interactive, replica;
    static void ReadDictionary(ArraySegment<byte> payload, bool initial)
    {
        using var r = NetworkReaderPool.Get(payload);
        if (Compression.DecompressVarUInt(r) != 1) throw new Exception("Wrong dictionary mask");
        int size = r.ReadByte(), start = r.Position;
        replica.Base.OnDeserialize(r, initial);
        if (r.Remaining != 0 || (byte)(r.Position - start) != size) throw new Exception("Bad dictionary frame");
    }
    static int spawns, updates, destroys, hides;
    static bool nativeUpdated;

    // Expose a loopback observer only during world presentation.
    static void ObserveWorld()
    {
        if (ballViewer != null) NetworkServer.connections.Add(ballViewer.connectionId, ballViewer);
        if (toyViewer != null) NetworkServer.connections.Add(toyViewer.connectionId, toyViewer);
        if (sink == null) return;
        NetworkServer.connections.Add(sink.connectionId, sink);
        retained.Base.netIdentity.observers[sink.connectionId] = sink;
        AlphaWarheadController.Singleton.netIdentity.observers[sink.connectionId] = sink;
    }

    static void EndObservation()
    {
        if (ballViewer != null) NetworkServer.connections.Remove(ballViewer.connectionId);
        if (toyViewer != null) NetworkServer.connections.Remove(toyViewer.connectionId);
        if (sink == null) return;
        NetworkServer.connections.Remove(sink.connectionId);
        retained.Base.netIdentity.observers.Remove(sink.connectionId);
        AlphaWarheadController.Singleton.netIdentity.observers.Remove(sink.connectionId);
    }

    static void ReadToy(ArraySegment<byte> payload, bool initial)
    {
        using var r = NetworkReaderPool.Get(payload);
        if (Compression.DecompressVarUInt(r) != 1) throw new Exception("Wrong world component mask");
        byte size = r.ReadByte();
        int before = r.Position;
        decodedToy.Base.OnDeserialize(r, initial);
        if (r.Remaining != 0 || (byte)(r.Position - before) != size) throw new Exception("Bad component framing");
        Log($"World {virtualId} initial={initial} text={decodedToy.TextFormat} args={string.Join(",", decodedToy.Arguments)}");
    }

    static void CheckToy(string expected)
    {
        if (dictionaryId == 0 || replica.Base.SearchTimeForPlayer(Actor().ReferenceHub) != (expected == "early" ? 3f : 7f))
            throw new Exception("Dictionary mapping failed " + expected);
        if (virtualId == 0 || decodedToy.TextFormat != expected || decodedToy.Arguments.Count != 1 ||
            decodedToy.Arguments[0] != expected) throw new Exception("Wrong world state " + expected);
    }

    sealed class TestConnection : NetworkConnectionToClient
    {
        public TestConnection() : base(12345) { isReady = isAuthenticated = true; }

        public override void Send(ArraySegment<byte> segment, int channelId = 0)
        {
            using var reader = NetworkReaderPool.Get(segment);
            ushort type = reader.ReadUShort();
            if (type == NetworkMessages.GetId<Respawning.WaveUpdateMessage>())
            {
                var waveData = new Respawning.WaveUpdateMessage(reader);
                if (waveData.TimePassed.HasValue && waveData.RespawnTokens.HasValue) timerPackets++;
                return;
            }
            if (type == NetworkMessages.GetId<LightContainmentZoneDecontamination.DecontaminationElapsedMessage>()) { deconPackets++; return; }
            if (type == NetworkMessages.GetId<Cassie.CassieTtsPayload>())
            {
                if (reader.ReadString() == "MTFUNIT EPSILON 11") announcements++;
                return;
            }
            if (type == NetworkMessages.GetId<InventorySystem.Items.Autosync.AutosyncMessage>())
            {
                ushort serial = reader.ReadUShort();
                if (reader.ReadByte() != (byte)ItemType.GunCOM15 || reader.ReadByte() != 3) return;
                byte slotIndex = reader.ReadByte();
                byte op = reader.ReadByte();
                if (op == 99) throw new Exception("Unexpected conditional RPC");
                if (op != 3 || reader.ReadByte() != 1 ||
                    !InventorySystem.InventoryItemLoader.TryGetItem<InventorySystem.Items.Firearms.Firearm>(ItemType.GunCOM15, out var template) ||
                    !(template.AllSubcomponents[slotIndex] is InventorySystem.Items.Firearms.Modules.AutomaticActionModule)) return;
                if (Player.List.Count(p => p.IsDummy && p.CurrentItem?.Serial == serial &&
                    p.CurrentItem.Type == ItemType.GunCOM15) != 1) throw new Exception("Unmapped shot serial");
                shots.Add(serial);
                Log("Shot on " + serial);
                return;
            }
            if (mixing && type != NetworkMessages.GetId<ObjectDestroyMessage>() && type != NetworkMessages.GetId<ObjectHideMessage>()) return;
            if (type == NetworkMessages.GetId<SubroutineMessage>())
            {
                byte slot = reader.ReadByte();
                var hub = reader.ReadReferenceHub();
                var role = reader.ReadRoleType();
                if (hub == null || hub.GetRoleId() != role) throw new Exception("Invalid ability actor");
                int size = reader.ReadByte();
                if (size == 255) size += reader.ReadUShort();
                if (size != reader.Remaining) throw new Exception("Invalid ability length");
                var ability = ((ISubroutinedRole)hub.roleManager.CurrentRole).SubroutineModule.AllSubroutines[slot - 1];
                skillSources.Add(role);
                var skill = ability.GetType().Name;
                skillCounts.TryGetValue(skill, out int total);
                skillCounts[skill] = total + 1;
                if (ability is Scp096StateController) { states++; rage = (Scp096RageState)reader.ReadByte(); }
                if (ability is Scp096AudioPlayer) attacks++;
                return;
            }
            if (type == NetworkMessages.GetId<SubcontrollerRpcHandler.SubcontrollerRpcMessage>())
            {
                if (reader.ReadReferenceHub() != Actor().ReferenceHub || reader.ReadRoleType() != RoleTypeId.ClassD)
                    throw new Exception("Invalid model actor");
                reader.ReadByte();
                if (reader.ReadByte() == 1 && reader.ReadByte() == 71) impacts++;
                return;
            }
            if (type == NetworkMessages.GetId<Scp1344StatusMessage>())
            {
                var effect = reader.Read<Scp1344StatusMessage>();
                if (!Actor().Inventory.UserInventory.Items.TryGetValue(effect.Serial, out var item) || item.ItemTypeId != ItemType.SCP1344)
                    throw new Exception("Wrong goggles serial");
                if (effect.NewState == Scp1344Status.Inspecting) eyewear++;
                return;
            }
            if (type == NetworkMessages.GetId<Usage>())
            {
                var action = reader.Read<Usage>();
                currentMedicine = action.ItemSerial;
                if (action.Status == Usage.StatusType.Start) starts++; else cancels++;
                return;
            }
            if (type == NetworkMessages.GetId<ThrowableNetworkHandler.ThrowableItemAudioMessage>())
            {
                var action = reader.Read<ThrowableNetworkHandler.ThrowableItemAudioMessage>();
                if (!Actor().Inventory.UserInventory.Items.ContainsKey(action.Serial)) throw new Exception("Wrong grenade serial");
                throws++;
                return;
            }
            if (type == NetworkMessages.GetId<ExplosionUtils.GrenadeExplosionMessage>()) { blasts++; return; }
            if (type == NetworkMessages.GetId<RpcMessage>())
            {
                var rpc = reader.Read<RpcMessage>();
                if (rpc.functionHash != ParentHash || rpc.netId != virtualId) return;
                using var args = NetworkReaderPool.Get(rpc.payload);
                if (dictionaryId == 0 || args.ReadUInt() != dictionaryId || args.Remaining != 0)
                    throw new Exception("Wrong mapped parent argument");
                parentCalls++;
                Log($"Parent RPC {rpc.netId} -> {dictionaryId}");
                return;
            }
            if (type == NetworkMessages.GetId<SpawnMessage>())
            {
                var obj = reader.Read<SpawnMessage>();
                if (obj.assetId == grenadeAsset)
                {
                    using var launched = NetworkReaderPool.Get(obj.payload);
                    Compression.DecompressVarUInt(launched);
                    launched.ReadByte();
                    launched.ReadBytesSegment((int)launched.ReadUInt());
                    launched.ReadUInt();
                    var pickup = launched.ReadPickupSyncInfo();
                    double fuse = launched.ReadDouble() - NetworkTime.time;
                    if (pickup.ItemId != ItemType.GrenadeHE || !Actor().Inventory.UserInventory.Items.ContainsKey(pickup.Serial) ||
                        fuse <= 0 || fuse > 15) throw new Exception("Wrong projectile serial or clock");
                    projectiles++;
                }
                if (obj.assetId == ragdollAsset)
                {
                    using var body = NetworkReaderPool.Get(obj.payload);
                    Compression.DecompressVarUInt(body);
                    body.ReadByte();
                    var info = PlayerRoles.Ragdolls.RagdollDataReaderWriter.ReadRagdollData(body);
                    if (info.Serial != victimSerial) return;
                    if (info.OwnerHub == null || info.OwnerHub.GetRoleId() != RoleTypeId.Spectator || Math.Abs(NetworkTime.time - info.CreationTime) > 12)
                        throw new Exception("Stale ragdoll owner or clock");
                    bodies++;
                }
                if (obj.assetId == replica.Base.netIdentity.assetId)
                {
                    dictionaryId = obj.netId;
                    ReadDictionary(obj.payload, true);
                    return;
                }
                if (obj.assetId == flashModel.Base.netIdentity.assetId)
                {
                    flashId = obj.netId;
                    return;
                }
                if (obj.assetId != decodedToy.Base.netIdentity.assetId) return;
                if (obj.netId == retained.Base.netId || NetworkServer.spawned.ContainsKey(obj.netId))
                    throw new Exception("Invalid virtual netId");
                virtualId = obj.netId;
                spawns++;
                ReadToy(obj.payload, true);
                return;
            }
            if (type == NetworkMessages.GetId<EntityStateMessage>())
            {
                var change = reader.Read<EntityStateMessage>();
                var controller = AlphaWarheadController.Singleton;
                if (change.netId == controller.netId)
                {
                    using var vars = NetworkReaderPool.Get(change.payload);
                    if (Compression.DecompressVarUInt(vars) == (1UL << controller.ComponentIndex))
                    {
                        int length = vars.ReadByte();
                        if (length != vars.Remaining || vars.ReadULong() != 0) throw new Exception("Bad warhead message framing");
                        if (vars.ReadULong() == 3)
                        {
                            vars.ReadAlphaWarheadSyncInfo();
                            vars.ReadDouble();
                            if (vars.Remaining != 0) throw new Exception("Bad warhead message length");
                            warheadPackets++;
                        }
                    }
                }
                if (change.netId == dictionaryId) { ReadDictionary(change.payload, false); return; }
                if (change.netId == retained.Base.netId) nativeUpdated = true;
                if (change.netId != virtualId) return;
                updates++;
                ReadToy(change.payload, false);
                return;
            }
            if (type == NetworkMessages.GetId<ObjectDestroyMessage>())
            {
                uint id = reader.Read<ObjectDestroyMessage>().netId;
                if (id == virtualId) { virtualId = 0; destroys++; }
                if (id == dictionaryId) dictionaryId = 0;
                if (id == flashId) { flashId = 0; flashes++; }
                return;
            }
            if (type == NetworkMessages.GetId<ObjectHideMessage>())
            {
                if (reader.Read<ObjectHideMessage>().netId == virtualId) { virtualId = 0; hides++; }
                return;
            }
            if (type != NetworkMessages.GetId<VoiceMessage>()) return;
            var msg = VoiceMessageReadersWriters.DeserializeVoiceMessage(reader);
            if (msg.SpeakerNull || msg.Speaker != Actor().ReferenceHub || msg.Channel != VoiceChatChannel.Proximity)
                throw new Exception("Wrong speaker or channel");
            int count = decoder.Decode(msg.Data, msg.DataLength, decoded);
            if (count != 480 && count != 960) throw new Exception("Invalid Opus duration " + count);
            samples += count;
            voicePackets++;
        }
    }
    readonly Harmony harmony = new Harmony("CinemaTest.Voice");
    const ushort BroadcastHash = unchecked((ushort)-775219482);

    [HarmonyPatch]
    static class VoiceProbe
    {
        [HarmonyTargetMethod]
        public static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem.VoicePlayback"), "Send");

        [HarmonyPrefix]
        public static void Prefix(ReferenceHub speaker, VoiceChatChannel channel, byte[] data, int length) =>
            CheckVoice(speaker, channel, data, length);
    }

    // Simulate another game build without changing live prefabs or existing files.
    // The new test take contains foreign asset IDs, including the old map anchors.
    [HarmonyPatch]
    static class ForeignBuild
    {
        static bool Prepare() => Environment.GetEnvironmentVariable("REPLAY_TEST_FOREIGN") == "1";
        static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem.WorldSnapshot"), "Write");

        static void Prefix(NetworkWriter __0, out int __state) => __state = __0.Position;

        static int rewrites;
        static void Postfix(NetworkWriter __0, int __state)
        {
            Rewrite(__0, __state);
        }

        public static void Rewrite(NetworkWriter writer, int start)
        {
            var bytes = writer.buffer;
            int text = start + 6;
            int length = Math.Max(0, BitConverter.ToUInt16(bytes, start + 4) - 1);
            int asset = text + length;
            if (asset + 4 > writer.Position) throw new Exception("Malformed synthetic key");
            if (length > 4 && bytes[text] == 'm' && bytes[text + 3] == '/')
                for (int i = text + 4; i < asset && bytes[i] != '/'; ++i) bytes[i] = (byte)'9';
            if (BitConverter.ToUInt32(bytes, asset) == 0) return;
            for (int i = asset; i < asset + 4; ++i) bytes[i] ^= 0xff;
            if (++rewrites == 1) Log("Simulating foreign build asset IDs");
        }
    }

    [HarmonyPatch]
    static class ForeignContact
    {
        static bool Prepare() => Environment.GetEnvironmentVariable("REPLAY_TEST_FOREIGN") == "1";
        static MethodBase TargetMethod() =>
            AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem.ContactTrack"), "Record");

        static void Prefix(out (NetworkWriter, int) __state)
        {
            var capture = AccessTools.Property(typeof(Director), "Actions").GetValue(null);
            var w = capture == null ? null : (NetworkWriter)AccessTools.Field(capture.GetType(), "Contacts").GetValue(capture);
            __state = (w, w?.Position ?? 0);
        }

        static void Postfix((NetworkWriter, int) __state)
        {
            var (w, start) = __state;
            if (w != null && w.Position > start) ForeignBuild.Rewrite(w, start + 5);
        }
    }

    [HarmonyPatch]
    static class ObserverProbe
    {
        [HarmonyTargetMethods]
        public static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var name in new[] { "WorldStage", "ActionStage", "ItemStage", "SceneTrack" })
                yield return AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem." + name),
                    name == "ActionStage" ? "Play" : "Apply");
        }

        [HarmonyPrefix]
        public static void Prefix() => ObserveWorld();

        [HarmonyFinalizer]
        public static void Finalizer() => EndObservation();
    }

    public override void Enable()
    {
        label = Environment.GetEnvironmentVariable("REPLAY_TEST_LABEL");
        if (string.IsNullOrEmpty(label) || ServerStatic.ServerPort != 17787) return;
        load = Environment.GetEnvironmentVariable("REPLAY_TEST_LOAD") == "1";
        decoder = new OpusDecoder();
        deliver = AccessTools.MethodDelegate<Func<ReferenceHub, NetworkConnectionToClient, VoiceMessage, bool>>(
            AccessTools.Method(typeof(Director).Assembly.GetType("ReplaySystem.VoicePlayback"), "Deliver"));
        harmony.PatchAll(typeof(ServerReplayTest).Assembly);
        StaticUnityMethods.OnLateUpdate += Tick;
    }

    public override void Disable()
    {
        StaticUnityMethods.OnLateUpdate -= Tick;
        NetworkDiagnostics.OutMessageEvent -= Inspect;
        harmony.UnpatchAll(harmony.Id);
        decoder?.Dispose();
    }

    static void Log(string s) => File.AppendAllText("items.log", s + Environment.NewLine);
    sealed class HintConnection : NetworkConnectionToClient
    {
        public HintConnection() : base(9023) { isReady = isAuthenticated = true; }
        public RemoteAdmin.QueryProcessor.CommandData[] Commands;
        public int Syncs;
        public override void Send(ArraySegment<byte> packet, int channelId = 0)
        {
            using var reader = NetworkReaderPool.Get(packet);
            if (reader.ReadUShort() != NetworkMessages.GetId<RpcMessage>()) return;
            var rpc = reader.Read<RpcMessage>();
            if (rpc.functionHash != unchecked((ushort)-1693762298)) return;
            using var payload = NetworkReaderPool.Get(rpc.payload);
            Commands = payload.Read<RemoteAdmin.QueryProcessor.CommandData[]>();
            if (payload.Remaining != 0 || channelId != 0) throw new Exception("Invalid RA hint payload");
            Syncs++;
            Log($"RA TargetUpdateCommandList bytes={packet.Count} commands={Commands.Length}");
        }
    }

    static void CheckHintRpc()
    {
        var dummy = Dummy.Spawn("RA hint test");
        var hub = dummy.ReferenceHub;
        var conn = new HintConnection();
        var field = AccessTools.Field(typeof(NetworkIdentity), "_connectionToClient");
        var original = field.GetValue(hub.netIdentity);
        try
        {
            field.SetValue(hub.netIdentity, conn);
            // The test dummy is created and destroyed before Unity calls Start.
            AccessTools.Field(typeof(ServerRoles), "_hub").SetValue(hub.serverRoles, hub);
            var open = AccessTools.Method(typeof(ServerRoles), "OpenRemoteAdmin");
            open.Invoke(hub.serverRoles, null);
            open.Invoke(hub.serverRoles, null);
            var hints = conn.Commands;
            if (conn.Syncs != 1 || hints == null || hints[0].Command != "replay" || hints[0].Hidden ||
                hints[0].AliasOf != null || hints[0].Usage.Length == 0 || hints[0].Usage[0].Split('/').Length != 23 ||
                hints.Count(c => c.Command.StartsWith("repl", StringComparison.OrdinalIgnoreCase)) != 1 ||
                !hints.Any(c => c.Command == "take" && c.AliasOf == "replay") ||
                !hints.Any(c => c.Command == "wave"))
                throw new Exception("Unexpected replay hint in outbound RPC");
            Log("PASS RA login, single repl match at index zero and take alias");
        }
        finally
        {
            field.SetValue(hub.netIdentity, original);
            dummy.Despawn();
        }
    }

    static bool commandsChecked;
    static void CheckCommands(Director loaded)
    {
        var tree = Director.Create();
        tree.LoadGeneratedCommands();
        var expected = tree.AllCommands.Select(c => c.Command).OrderBy(x => x).ToArray();
        if (expected.Length != 23 || !expected.SequenceEqual(loaded.AllCommands.Select(c => c.Command).OrderBy(x => x)) ||
            loaded.AllCommands.Any(c => !(c is CommandSystem.IUsageProvider)))
            throw new Exception("Incomplete replay command tree");
        var sender = new ServerConsoleSender();
        if (!GameCore.Console.ConsoleCommandHandler.TryGetCommand("take", out var console) ||
            !(console is Director local) || !expected.SequenceEqual(local.AllCommands.Select(c => c.Command).OrderBy(x => x)))
            throw new Exception("Server console command tree");
        var dispatch = AccessTools.Method(typeof(RemoteAdmin.CommandProcessor), "ProcessQuery");
        string ra = (string)dispatch.Invoke(null, new object[] { "take ?", sender });
        string terminal = (string)AccessTools.Method(typeof(GameCore.Console), "TypeCommand")
            .Invoke(GameCore.Console.Singleton, new object[] { "replay ?", sender });
        if (expected.Any(verb => !ra.Contains(verb) || !terminal.Contains(verb))) throw new Exception("Dispatcher mismatch");
        Log("PASS RA and game console dispatch");
        var slice = new ArraySegment<string>(new[] { "replay", "StAtUs", "ignored" }, 1, 1);
        if (!loaded.Execute(slice, sender, out _) ||
            loaded.Execute(new ArraySegment<string>(new[] { "invalid" }), sender, out string help) || !help.Contains("replay") ||
            loaded.Execute(new ArraySegment<string>(new[] { "seek" }), sender, out string usage) || !usage.Contains("seconds") ||
            loaded.Execute(new ArraySegment<string>(new[] { "@1", "record" }), sender, out _))
            throw new Exception("Replay command dispatch or usage");
        if (!loaded.Execute(new ArraySegment<string>(Array.Empty<string>()), sender, out var list) ||
            expected.Any(verb => !list.Contains(verb))) throw new Exception("Missing replay help");
        CheckHintRpc();
        commandsChecked = true;
    }

    static string Run(string cmd, bool expectSuccess = true)
    {
        if (!RemoteAdmin.CommandProcessor.RemoteAdminCommandHandler.TryGetCommand("replay", out var cmdRoot) ||
            !(cmdRoot is Director director)) throw new Exception("RA command missing");
        if (!commandsChecked) CheckCommands(director);
        bool ok = director.Execute(new ArraySegment<string>(cmd.Split(' ')), new ServerConsoleSender(), out string response);
        Log(cmd + " => " + response);
        if (ok != expectSuccess) throw new Exception("Unexpected result for " + cmd);
        return response;
    }

    static void CheckSeed(string label)
    {
        string folder = Path.Combine(LabApi.Loader.Features.Paths.PathManager.Configs.FullName, "ReplaySystem", "Replays");
        string testName = "SeedCheck" + Guid.NewGuid().ToString("N");
        string path = Path.Combine(folder, testName + ".take");
        string pending = Path.Combine(folder, "next-" + ServerStatic.ServerPort + ".txt");
        if (!Run("info " + label).Contains("without restarting")) throw new Exception("Unnecessary restart");
        using var input = new Take(Path.Combine(folder, label + ".take"));
        int other = input.Seed == 123456 ? 123457 : 123456;
        using (var changed = new Take(path, other, input.Layout))
        {
            changed.Append(0, new ArraySegment<byte>(input.Read(0)));
            changed.Append(100, new ArraySegment<byte>(input.Read(1)));
        }
        try
        {
            var result = Run("play " + testName + " -2", false);
            if (!result.Contains("Restart the round") || File.ReadAllText(pending) != testName)
                throw new Exception("Seed mismatch did not schedule next map");
            Run("prepare off");
            if (File.Exists(pending)) throw new Exception("Cancel seed change failed");
        }
        finally { File.Delete(path); }
    }

    static void CheckVoice(ReferenceHub speaker, VoiceChatChannel channel, byte[] data, int length)
    {
        var msg = new VoiceMessage(speaker, channel, data, length, false);
        if (voicePackets == 0)
        {
            PlayerEvents.ReceivingVoiceMessage += Cancel;
            try
            {
                if (deliver(listener.ReferenceHub, sink, msg)) throw new Exception("Recipient cancellation failed");
            }
            finally { PlayerEvents.ReceivingVoiceMessage -= Cancel; }
        }
        if (!deliver(listener.ReferenceHub, sink, msg)) throw new Exception("Listener rejected voice");
    }

    static void Cancel(PlayerReceivingVoiceMessageEventArgs ev) => ev.IsAllowed = false;

    static Pickup[] Props()
    {
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var stage = AccessTools.Field(playback.GetType(), "Stage").GetValue(playback);
        var items = AccessTools.Field(stage.GetType(), "items").GetValue(stage);
        var props = (Dictionary<uint, (Pickup Copy, ushort Original)>)AccessTools.Field(
            items.GetType(), "props").GetValue(items);
        return props.Values.Select(entry => entry.Copy).ToArray();
    }

    // Exercise a mixed payload locally without registering a new network
    // message or sending synthetic arguments to a game client.
    void CaptureReferences()
    {
        var track = AccessTools.Property(typeof(Director), "Events").GetValue(null);
        var refs = AccessTools.Field(track.GetType(), "References").GetValue(track);
        using var w = NetworkWriterPool.Get();
        using var encoded = NetworkWriterPool.Get();
        w.WriteUInt(original.NetworkId); // ordinary number, not a reference
        w.WriteString("rpc / 混合参数");
        w.WriteReferenceHub(original.ReferenceHub);
        w.WriteNetworkBehaviour(original.ReferenceHub.GetComponent<Broadcast>());
        w.WriteNetworkBehaviour(null);
        w.WriteArray(new[] { prop.Base.netIdentity, null, interactive.Base.netIdentity });
        w.WriteTransform(anchor.Transform);
        w.WriteGameObject(retained.GameObject);
        w.WriteNetworkBehaviour(prop.Base);
        w.Write(new ItemIdentifier(held.Type, held.Serial));
        w.WritePickupSyncInfo(new PickupSyncInfo(anchor.Type, 1.25f, anchor.Serial));
        w.WriteRecyclablePlayerId(new RecyclablePlayerId(original.ReferenceHub));
        w.WriteReferenceHub(null);
        w.WriteByte(0xAF);
        if (!(bool)AccessTools.Method(refs.GetType(), "Encode").Invoke(refs, new object[] { w, encoded }))
            throw new Exception("Mixed references failed to encode");
        referenceProbe = encoded.ToArray();
        Log($"Reference probe fields={BitConverter.ToUInt16(referenceProbe,0)}");
        w.Reset();
        w.WriteUInt(123);
        if ((bool)AccessTools.Method(refs.GetType(), "HasReferences").Invoke(refs, new object[] { w, "plain" }))
            throw new Exception("Stale writer offsets");
    }

    void VerifyReferences(bool visible)
    {
        if (referenceProbe == null) return;
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var stage = AccessTools.Field(playback.GetType(), "Stage").GetValue(playback);
        var items = AccessTools.Field(stage.GetType(), "items").GetValue(stage);
        var map = AccessTools.Field(stage.GetType(), "identities").GetValue(stage);
        var type = typeof(Director).Assembly.GetType("ReplaySystem.RpcReferences");
        using var output = NetworkWriterPool.Get();
        object[] args = { new ArraySegment<byte>(referenceProbe), output, map, items, 0, false, null };
        bool ok = (bool)AccessTools.Method(type, "Rewrite").Invoke(null, args);
        Log($"Mixed references ok={ok}, mapped={args[4]}, visible={visible}");
        if (ok != visible) throw new Exception("Missing reference policy failed");
        if (!ok) return;
        var actor = Actor();
        using var r = NetworkReaderPool.Get(output.ToArraySegment());
        if ((int)args[4] != 10 || r.ReadUInt() != recorded || r.ReadString() != "rpc / 混合参数" ||
            r.ReadReferenceHub() != actor.ReferenceHub || r.ReadUInt() != actor.NetworkId ||
            r.ReadByte() != actor.ReferenceHub.GetComponent<Broadcast>().ComponentIndex || r.ReadUInt() != 0 ||
            r.ReadInt() != 3 || r.ReadUInt() != virtualId || r.ReadUInt() != 0 || r.ReadUInt() != dictionaryId ||
            r.ReadUInt() != anchor.NetworkIdentity.netId || r.ReadUInt() != retained.Base.netId ||
            r.ReadUInt() != virtualId || r.ReadByte() != decodedToy.Base.ComponentIndex ||
            r.Read<ItemIdentifier>().SerialNumber != actor.CurrentItem.Serial)
            throw new Exception("Mixed reference payload mismatch");
        var info = r.ReadPickupSyncInfo();
        if (info.Serial != anchor.Serial || info.WeightKg != 1.25f || info.ItemId != anchor.Type ||
            r.ReadRecyclablePlayerId().Value != actor.ReferenceHub.PlayerId || r.ReadReferenceHub() != null ||
            r.ReadByte() != 0xAF || r.Remaining != 0)
            throw new Exception("Mixed reference tail mismatch");
    }

    void Speak()
    {
        var hub = original.ReferenceHub;
        var flags = (Dictionary<ReferenceHub, VcPrivacyFlags>)AccessTools.Field(
            typeof(VoiceChatPrivacySettings), "FlagsOfPlayers").GetValue(null);
        using var encoder = new OpusEncoder(OpusApplicationType.Voip);
        float[] input = new float[480];
        byte[] data = new byte[512];
        flags.Remove(hub);
        for (int i = 0; i < 10; i++)
        {
            for (int j = 0; j < input.Length; j++) input[j] = (float)(.15 * Math.Sin((i * 480 + j) * .05));
            var msg = new VoiceMessage(hub, VoiceChatChannel.Proximity, data, encoder.Encode(input, data), false);
            if (i == 1) flags[hub] = VcPrivacyFlags.AllowRecording;
            PlayerEvents.OnSendingVoiceMessage(new PlayerSendingVoiceMessageEventArgs(ref msg) { IsAllowed = i != 1 });
            Array.Clear(data, 0, data.Length);
        }
        flags.Remove(hub);
        if (!Run("status").EndsWith("voicePackets=8")) throw new Exception("Consent/cancellation failed");
    }

    void Inspect(NetworkDiagnostics.MessageInfo info)
    {
        if (mixing) return;
        if (info.message is RpcMessage deploy && deploy.functionHash == DeployHash)
        {
            using var r = NetworkReaderPool.Get(deploy.payload);
            if (r.ReadReferenceHub() != Actor().ReferenceHub || r.ReadByte() != 1 || r.ReadByte() != 2 || r.Remaining != 0)
                throw new Exception("Helicopter player reference or trailing bytes changed");
            deployCalls++;
            Log($"Helicopter RPC player={Actor().NetworkId} target={deploy.netId}");
        }
        if (info.message is RpcMessage rpc && rpc.functionHash == BroadcastHash)
        {
            received = rpc.netId;
            rpcCount++;
            Log($"RPC replayed on {received}, component {rpc.componentIndex}");
        }
    }

    static Pickup[] Live() => Pickup.List.Where(p => !p.IsDestroyed && !p.IsPrefab && p.IsSpawned).ToArray();
    static Player Actor()
    {
        // The first frame can emit a projectile before ReferenceHub.Start
        // adds the new dummy to LabApi's public player list.
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        var stage = AccessTools.Field(playback.GetType(), "Stage").GetValue(playback);
        var actors = (Dictionary<uint, Dummy>)AccessTools.Field(stage.GetType(), "cast").GetValue(stage);
        return actors.Values.Single(p => p.Role == RoleTypeId.ClassD);
    }
    static IEnumerable<Player> Performers() => Player.List.Where(p => !p.IsHost && p.IsDummy && p != listener && p.Role == RoleTypeId.ClassD);
    // Check the recorded frame, independent of startup and scene creation time.
    static double PlaybackMilliseconds()
    {
        var playback = AccessTools.Field(typeof(Director), "focus").GetValue(null);
        return ((Timeline)AccessTools.Field(playback.GetType(), "Timeline").GetValue(playback)).Position;
    }

    void Next(int step) { phase = step; start = Time.realtimeSinceStartup; }

    bool mapReady;
    void Tick()
    {
        if (!SeedSynchronizer.MapGenerated) return;
        if (!mapReady)
        {
            mapReady = true;
            if (Environment.GetEnvironmentVariable("REPLAY_TEST_MAP") == "1")
            {
                File.WriteAllLines($"rooms-{SeedSynchronizer.Seed}.tsv", RoomIdentifier.AllRoomIdentifiers
                    .Where(r => r.GetComponent<SpawnableRoom>() != null)
                    .Select(r => FormattableString.Invariant($"{(int)r.Zone}\t{(int)r.Name}\t{(int)r.Shape}\t{r.transform.position.x:F2}\t{r.transform.position.z:F2}\t{r.transform.eulerAngles.y:F0}\t{r.name}")));
                Disable();
                Application.Quit();
            }
            return;
        }
        try { Drive(Time.realtimeSinceStartup - start); }
        catch (Exception error)
        {
            Log("FAIL " + error);
            Disable();
            Application.Quit();
        }
    }

    byte originalKnob;
    int savedPass;
    void CheckSaved(float elapsed)
    {
        var machine = Scp914.Scp914Controller.Singleton;
        var players = Player.List.Where(p => !p.IsHost && p.IsDummy).ToArray();
        switch (phase)
        {
            case 0:
                Round.IsLobbyLocked = true;
                originalKnob = (byte)machine.KnobSetting;
                Log("Checking saved take " + label);
                Run("stop record");
                Run("play " + label + " 15.5 159 0");
                Next(1);
                break;
            case 1 when elapsed > .6f:
                if (players.Length != 1 || (int)players[0].ReferenceHub.playerStats.GetModule<PlayerStatsSystem.AdminFlagsStat>().Flags != 7)
                    throw new Exception("Admin flags not restored, cast=" + players.Length);
                Run("seek 33");
                Next(2);
                break;
            case 2 when elapsed > .4f:
                if (players.Count(p => p.Role == RoleTypeId.Spectator) != 7) throw new Exception("Join mismatch " + players.Length);
                Run("seek 45");
                Run("speed 1");
                Next(3);
                break;
            case 3 when elapsed > 2.1f:
                savedPass++;
                if (players.Count(p => p.Team == Team.FoundationForces) != 6 || !Run("status").Contains($"announcements={savedPass} "))
                    throw new Exception("Wrong NTF announcement or wave");
                if (savedPass < 2)
                {
                    Run("seek 45");
                    Next(3);
                    break;
                }
                Run("pause");
                Run("seek 121");
                Next(4);
                break;
            case 4 when elapsed > .4f:
                Log("914 recorded setting " + machine.KnobSetting);
                Run("seek 145");
                Next(5);
                break;
            case 5 when elapsed > .4f:
                if (players.Length != 1) throw new Exception("Old spectators leaked");
                Run("seek 158.8");
                Run("resume");
                Next(6);
                break;
            case 6 when elapsed > .8f:
                if (Run("status") != "Stopped" || players.Length != 0 || (byte)machine.KnobSetting != originalKnob)
                    throw new Exception("End cleanup failed");
                Log("PASS saved " + label);
                Disable();
                Application.Quit();
                break;
        }
    }

    void Drive(float elapsed)
    {
        // This isolated server has no human clients. AreaTest enables idle explicitly to test its transitions.
        if (phase == 0 && ServerStatic.ServerPort == 17787) IdleMode.IdleModeEnabled = false;
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_TOYS") == "1") { ToyModeTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_PELLETS") == "1") { PelletTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_BALL") == "1") { BallTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_AREA") == "1") { AreaTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_CONTACT") == "1") { ContactTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_ACTOR") == "1") { ActorTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_MIX") == "1") { MixTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_ANIMATION") == "1") { AnimationTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_WIRE") == "1") { WireTest(elapsed); return; }
        if (Environment.GetEnvironmentVariable("REPLAY_TEST_SAVED") == "1") { CheckSaved(elapsed); return; }
        switch (phase)
        {
            case 0:
                Log($"Map seed {SeedSynchronizer.Seed} load={load}");
                Round.IsLobbyLocked = true;
                anchor = Pickup.Create(ItemType.Medkit, new Vector3(10, 60, 30));
                anchor.Rigidbody.isKinematic = true;
                retained = TextToy.Create(new Vector3(20,60,30));
                retained.TextFormat = "original";
                if (load) { Run("stop record"); Next(4); return; }
                scp = Dummy.Spawn("096");
                scp.SetRole(RoleTypeId.Scp096, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.UseSpawnpoint);
                foreach (var role in skillRoles)
                {
                    var source = Dummy.Spawn(role.ToString());
                    source.SetRole(role, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.UseSpawnpoint);
                    otherScps.Add(source);
                }
                victim = Dummy.Spawn("Victim");
                victim.SetRole(RoleTypeId.Scientist, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.UseSpawnpoint);
                gunner = Dummy.Spawn("Shooter");
                gunner.SetRole(RoleTypeId.FacilityGuard, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.UseSpawnpoint);
                original = Dummy.Spawn("source");
                original.SetRole(RoleTypeId.ClassD, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.UseSpawnpoint);
                recorded = original.NetworkId;
                Next(1);
                break;
            case 1 when elapsed > 1:
                original.ClearInventory();
                original.DisplayName = "Performer";
                original.Health = 83;
                Scp914.Scp914Controller.Singleton.Network_knobSetting = Scp914.Scp914KnobSetting.Rough;
                original.EnableEffect<CustomPlayerEffects.MovementBoost>(5);
                goggles = original.AddItem(ItemType.SCP1344);
                gunner.ClearInventory();
                gunner.CurrentItem = gunner.AddItem(ItemType.GunCOM15);
                pistol = (InventorySystem.Items.Firearms.Firearm)gunner.CurrentItem.Base;
                medicine = original.AddItem(ItemType.Medkit);
                grenade = original.AddItem(ItemType.GrenadeHE);
                ((InventorySystem.Items.Usables.UsableItem)medicine.Base).IsUsing = true;
                held = original.AddItem(ItemType.Flashlight);
                original.CurrentItem = held;
                ((LightItem)held).IsEmitting = false;
                prop = TextToy.Create(new Vector3(15,60,30));
                interactive = InteractableToy.Create(new Vector3(22,60,30));
                interactive.Base.AddSearchTimeForPlayer(original.ReferenceHub, 3f);
                prop.TextFormat = "early";
                prop.Arguments.Add("early");
                retained.TextFormat = "recorded";
                Run("record " + label);
                Log($"Source {recorded}, item {held.Serial}, map pickups {Live().Length}");
                Next(2);
                break;
            case 2 when elapsed > 1:
                interactive.Base.AddSearchTimeForPlayer(original.ReferenceHub, 7f);
                PrimitiveObjectToy.Create(new Vector3(25,60,30)).Destroy();
                prop.TextFormat = "later";
                prop.Arguments[0] = "later";
                CaptureReferences();
                prop.Base.RpcChangeParent(interactive.Base.netId);
                AccessTools.Method(typeof(HelicopterSequenceSpawner), "RpcDeployPlayerDummy").Invoke(
                    HelicopterSequenceSpawner.Singleton, new object[] { original.ReferenceHub, (byte)1, (byte)2 });
                original.Health = 60;
                joined = Dummy.Spawn("Late join");
                joined.SetRole(RoleTypeId.Spectator, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                joined.DisplayName = "Late join";
                original.ReferenceHub.playerStats.GetModule<PlayerStatsSystem.AdminFlagsStat>().Flags = (PlayerStatsSystem.AdminFlags)7;
                Scp914.Scp914Controller.Singleton.Network_knobSetting = Scp914.Scp914KnobSetting.VeryFine;
                new Cassie.CassieTtsPayload("MTFUNIT EPSILON 11").SendToAuthenticated();
                var model = ((IFpcRole)original.RoleBase).FpcModule.CharacterModelInstance;
                // Probe the stock subcontroller envelope on the offline loopback.
                SubcontrollerRpcHandler.ServerSendRpc(model, 0, w => w.WriteByte(71));
                Scp1344NetworkHandler.ServerSendMessage(new Scp1344StatusMessage(goggles.Serial, Scp1344Status.Inspecting));
                original.DisableEffect<CustomPlayerEffects.MovementBoost>();
                ((InventorySystem.Items.Usables.UsableItem)medicine.Base).IsUsing = false;
                foreach (var action in new[] { Usage.StatusType.Cancel, Usage.StatusType.Start, Usage.StatusType.Cancel, Usage.StatusType.Start })
                    new Usage(action, medicine.Serial).SendToAuthenticated();
                var completed = (Action<ReferenceHub, InventorySystem.Items.Usables.UsableItem>)AccessTools.Field(
                    typeof(InventorySystem.Items.Usables.UsableItemsController), "ServerOnUsingCompleted").GetValue(null);
                completed(original.ReferenceHub, (InventorySystem.Items.Usables.UsableItem)medicine.Base);
                var module = pistol.AllSubcomponents.OfType<InventorySystem.Items.Firearms.Modules.AutomaticActionModule>().Single();
                // Exercise the real stock observer shot writer on the isolated test server.
                module.AmmoStored = 1;
                AccessTools.Method(module.GetType(), "ServerShoot").Invoke(module, new object[] { null });
                {
                    using var rpc = new InventorySystem.Items.Autosync.AutosyncRpc(pistol.ItemId, h => h != gunner.ReferenceHub, out var writer);
                    writer.WriteByte(module.SyncId);
                    writer.WriteByte(99);
                    writer.WriteByte(1);
                }
                var abilities = ((ISubroutinedRole)scp.RoleBase).SubroutineModule.AllSubroutines;
                abilities.OfType<Scp096StateController>().Single().SetRageState(Scp096RageState.Distressed);
                abilities.OfType<Scp096AudioPlayer>().Single().ServerPlayAttack(default);
                new ThrowableNetworkHandler.ThrowableItemAudioMessage(grenade.Serial, ThrowableNetworkHandler.RequestType.BeginThrow).SendToAuthenticated();
                new ExplosionUtils.GrenadeExplosionMessage { Pos = new RelativePositioning.RelativePosition(original.Position) }.SendToAuthenticated();
                var prefab = ((InventorySystem.Items.ThrowableProjectiles.ThrowableItem)grenade.Base).Projectile;
                projectile = (TimeGrenade)UnityEngine.Object.Instantiate(prefab, original.Position + Vector3.up, Quaternion.identity);
                projectile.NetworkInfo = new PickupSyncInfo(ItemType.GrenadeHE, .5f, grenade.Serial, false);
                projectile.Network_syncTargetTime = NetworkTime.time + 5;
                NetworkServer.Spawn(projectile.gameObject);
                grenadeAsset = projectile.netIdentity.assetId;
                victim.Kill("Test");
                var corpse = NetworkServer.spawned.Values.Select(id => id.GetComponent<PlayerRoles.Ragdolls.BasicRagdoll>())
                    .FirstOrDefault(b => b != null && b.Info.OwnerHub == victim.ReferenceHub);
                if (corpse == null) throw new Exception("No corpse");
                ragdollAsset = corpse.netIdentity.assetId;
                File.WriteAllLines(label + ".assets", new[] { ragdollAsset.ToString(), grenadeAsset.ToString(), corpse.Info.Serial.ToString() });
                Log($"Ragdoll {ragdollAsset}, projectile {grenadeAsset}");
                Speak();
                original.ReferenceHub.GetComponent<Broadcast>().RpcAddElement("scene", 1, default);
                Next(3);
                break;
            case 3:
                if (!reclaimed) prop.Base.netIdentity.visible = elapsed > 1.35f && elapsed < 2.1f
                    ? Visibility.ForceHidden : Visibility.Default;
                if (elapsed > 1 && dropped == null && !reclaimed)
                {
                    NetworkServer.Destroy(projectile.gameObject);
                    dropped = original.DropItem(held);
                    if (dropped == null) throw new Exception("Drop failed");
                    Log($"Drop {dropped.NetworkIdentity.netId} serial {dropped.Serial}");
                }
                if (elapsed > 4 && !reclaimed)
                {
                    interactive.Destroy();
                    prop.Destroy();
                    held = original.AddItem(dropped);
                    if (held == null) throw new Exception("Pickup failed");
                    dropped.Destroy();
                    original.CurrentItem = held;
                    reclaimed = true;
                    Log("Picked back up " + held.Serial);
                }
                if (elapsed < 7.5f) break;
                Run("stop");
                original.ClearInventory();
                original.Despawn();
                gunner.Despawn();
                joined.Despawn();
                foreach (var body in PlayerRoles.Ragdolls.RagdollManager.AllRagdolls.ToArray())
                    if (body.Info.OwnerHub == victim.ReferenceHub) NetworkServer.Destroy(body.gameObject);
                victim.Despawn();
                scp.Despawn();
                foreach (var source in otherScps) source.Despawn();
                Next(4);
                break;
            case 4 when elapsed > 0.6f:
                retained.TextFormat = "original";
                decodedToy = TextToy.Create(new Vector3(30,60,30), networkSpawn: false);
                replica = InteractableToy.Create(new Vector3(32,60,30), networkSpawn: false);
                flashModel = PrimitiveObjectToy.Create(new Vector3(33,60,30), networkSpawn: false);
                var assets = File.ReadAllLines(label + ".assets");
                ragdollAsset = uint.Parse(assets[0]);
                grenadeAsset = uint.Parse(assets[1]);
                victimSerial = ushort.Parse(assets[2]);
                sink = new TestConnection();
                listener = Dummy.Spawn("listener");
                listener.SetRole(RoleTypeId.Spectator, RoleChangeReason.RemoteAdmin, RoleSpawnFlags.None);
                scene = Live();
                NetworkDiagnostics.OutMessageEvent += Inspect;
                CheckSeed(label);
                Scp914.Scp914Controller.Singleton.Network_knobSetting = Scp914.Scp914KnobSetting.Fine;
                Run("play " + label + (load ? " 0.25 8" : ""));
                Next(5);
                break;
            case 5 when PlaybackMilliseconds() >= 500:
                late = Pickup.Create(ItemType.Medkit, Actor().Position);
                var actor = Actor();
                CheckToy("early");
                CheckPlayer(true);
                if (!nativeUpdated || retained.TextFormat != "original") throw new Exception("Native reuse failed");
                actorId = actor.NetworkId;
                if (anchor.IsDestroyed || anchor.IsLocked || anchor.NetworkIdentity.visible == Visibility.ForceHidden)
                    throw new Exception("Native pickup unavailable");
                var search = new PlayerSearchingPickupEventArgs(actor.ReferenceHub, anchor.Base);
                PlayerEvents.OnSearchingPickup(search);
                if (search.IsAllowed) throw new Exception("Borrowed pickup unprotected");
                Log($"Actor {actor.NetworkId} holding {actor.CurrentItem?.Type} serial {actor.CurrentItem?.Serial}");
                if (actor.CurrentItem?.Type != ItemType.Flashlight || (!load && recorded == actor.NetworkId) ||
                    ((LightItem)actor.CurrentItem).IsEmitting)
                    throw new Exception("Actor item or ID mismatch");
                Next(6);
                break;
            case 6 when PlaybackMilliseconds() >= 1600:
                var status = Run("status");
                CheckToy("later");
                if (flashes != 1 || flashId != 0) throw new Exception("Transient object lifecycle mismatch");
                if (updates < 1) throw new Exception("Missing EntityStateMessage");
                VerifyReferences(true);
                Log("RPC count " + rpcCount);
                CheckPlayer(false);
                Log($"Timers={timerPackets} warhead={warheadPackets} decon={deconPackets} announcements={announcements}");
                if (timerPackets == 0 || warheadPackets == 0 || deconPackets == 0 || announcements != 1 || !status.Contains("gunSounds=1 ") ||
                    !Player.List.Any(p => p.IsDummy && p.Role == RoleTypeId.Spectator && p.ReferenceHub.nicknameSync.Network_displayName == "Late join") ||
                    (int)Actor().ReferenceHub.playerStats.GetModule<PlayerStatsSystem.AdminFlagsStat>().Flags != 7 ||
                    Scp914.Scp914Controller.Singleton.KnobSetting != Scp914.Scp914KnobSetting.VeryFine)
                    throw new Exception("Scene, late join, admin flags or weapon sound mismatch");
                Log("Skill sources " + string.Join(", ", skillSources));
                Log("Public skills " + string.Join(", ", skillCounts.OrderByDescending(p => p.Value)));
                if (!skillCounts.TryGetValue("Scp173ObserversTracker", out int watcherPackets) || watcherPackets > 10)
                    throw new Exception("Observer state missing or sent each tick");
                foreach (var role in skillRoles)
                    if (!skillSources.Contains(role)) throw new Exception("Missing skill state for " + role);
                Log($"Projectiles {projectiles}, impacts {impacts}, eyewear {eyewear}");
                if (impacts != 1 || eyewear != 1 || bodies != 1 || projectiles != 1 || rage != Scp096RageState.Distressed || attacks != 1 || states < 2 || throws != 1 || blasts != 1 || starts != 3 || cancels != 2 || shots.Count != 1 ||
                    !status.Contains("shots=1 uses=2 cancels=2 completed=1") || !status.Contains("deaths=1 "))
                    throw new Exception("Missing recorded action");
                if (parentCalls != 1 || deployCalls != 1) throw new Exception("Missing mapped RPC");
                Log($"Voice packets {voicePackets}, samples {samples}");
                if (samples != 3840 || voicePackets >= 8 || !status.Contains("voiceMessages=" + voicePackets))
                    throw new Exception("Voice duration or packing mismatch");
                if (late.IsDestroyed || late.NetworkIdentity.visible != Visibility.ForceHidden)
                    throw new Exception("Late world pickup not hidden");
                if (rpcCount != 1 || received != Actor().NetworkId) throw new Exception("RPC remapping failed");
                Run("pause");
                Run("seek 2.7");
                Next(17);
                break;
            case 17 when elapsed > .25f:
                VerifyReferences(false);
                if (virtualId != 0 || hides != 1) throw new Exception("ObjectHide missing");
                Run("seek 3.5");
                Next(18);
                break;
            case 18 when elapsed > .25f:
                CheckToy("later");
                Run("seek 7.5");
                Next(7);
                break;
            case 7 when elapsed > 0.3f:
                if (virtualId != 0 || destroys == 0) throw new Exception("Virtual object still visible");
                if (!(Actor().CurrentItem is LightItem restored) || !restored.IsEmitting)
                    throw new Exception("Pickup or light state missing after seek");
                Run("seek 3.5");
                Next(11);
                break;
            case 11 when elapsed > 0.3f:
                CheckToy("later");
                var visible = Live().Where(p => p.NetworkIdentity.visible != Visibility.ForceHidden).ToArray();
                Log($"Ground {visible.Length} live {scene.Length}");
                if (Actor().CurrentItem != null || !visible.Any(p => p.IsLocked && p.Type == ItemType.Flashlight))
                    throw new Exception("Dropped item missing after seek");
                Run("seek 0.5");
                Next(8);
                break;
            case 8 when elapsed > 0.3f:
                CheckToy("early");
                CheckPlayer(true);
                if (impacts != 1 || eyewear != 1 || attacks != 1 || blasts != 1) throw new Exception("Seek repeated action");
                if (!(Actor().CurrentItem is LightItem before) || before.IsEmitting || rpcCount != 1)
                    throw new Exception("Backward seek mismatch");
                if (samples != 3840) throw new Exception("Paused seek emitted speech");
                Run("voice off");
                Run("resume");
                Next(9);
                break;
            case 9 when elapsed > 1.1f:
                if (rpcCount != 2) throw new Exception("RPC missing or duplicated");
                if (samples != 3840) throw new Exception("Mute failed");
                Run("voice on");
                Run("play " + label + " 0.6 1.6");
                Run("loop");
                Next(12);
                break;
            case 12 when elapsed > 1.75f:
                if (parentCalls != 4 || deployCalls != 4) throw new Exception("Mapped RPC repeated during seek or missed on loop");
                if (rpcCount != 4) throw new Exception("Expected one Rpc per playback cycle, count=" + rpcCount);
                if (Actor().NetworkId != actorId || samples != 3 * 3840)
                    throw new Exception("Actor reuse or voice loop mismatch");
                Run("play " + label + " 0.6 1.6");
                Run("speed 0.5");
                Next(13);
                break;
            case 13 when elapsed > 1.55f:
                Log($"Variable speed samples {samples}");
                if (samples != 5 * 3840) throw new Exception("Voice speed mismatch");
                Run("play " + label + " 0.6 1.6");
                Run("speed 2");
                Next(14);
                break;
            case 14 when elapsed > .65f:
                if (samples != 5 * 3840 + 1920) throw new Exception("Fast voice duration mismatch");
                Run("play " + label + " 0.65 0.9");
                Next(15);
                break;
            case 15 when elapsed > .4f:
                if (samples != 5 * 3840 + 1920) throw new Exception("Voice escaped clip end");
                Run("play " + label + " 1.3 1.5");
                Next(16);
                break;
            case 16 when elapsed > .4f:
                if (samples != 5 * 3840 + 1920) throw new Exception("Voice escaped clip start");
                Log($"Fast playback and clip boundaries passed, total samples {samples}");
                priorActions = attacks + blasts + impacts + eyewear + throws + rpcCount;
                priorSpeech = samples;
                Run("play " + label + " 0.4 7.5 -4");
                Next(19);
                break;
            case 19 when elapsed > 4f || AccessTools.Field(typeof(Director), "focus").GetValue(null) == null:
                if (Run("status") != "Stopped" || Performers().Any() || samples <= priorSpeech ||
                    priorActions != attacks + blasts + impacts + eyewear + throws + rpcCount)
                    throw new Exception("Reverse cleanup, speech or one-shot failed");
                priorSpeech = samples;
                Run("play " + label + " 0.4 7.5 2.5");
                Next(20);
                break;
            // Scene construction precedes the playback clock. Check at the intended
            // 400 + 480 * 2.5 ms playhead, independently of that setup time.
            case 20 when elapsed > 3f || PlaybackMilliseconds() >= 1600:
                if (elapsed > 3f) throw new Exception("Forward playback did not reach 1.6s");
                if (attacks + blasts + impacts + eyewear + throws + rpcCount != priorActions + 6 ||
                    samples <= priorSpeech) throw new Exception("Missing forward events after reversing");
                Run("speed -1.5");
                Next(21);
                break;
            case 21 when elapsed > 3f || AccessTools.Field(typeof(Director), "focus").GetValue(null) == null:
                if (Run("status") != "Stopped" || Performers().Any()) throw new Exception("Reverse did not auto-stop");
                priorSpeech = samples;
                if (attacks + blasts + impacts + eyewear + throws + rpcCount != priorActions + 6)
                    throw new Exception("Direction change repeated actions");
                Run("play " + label + " 0.4 7.5 1e8");
                Next(22);
                break;
            // The first server tick only presents the initial frame and starts
            // the playback clock. Wait for completion even on slow map loads.
            case 22 when elapsed > 3f || AccessTools.Field(typeof(Director), "focus").GetValue(null) == null:
                if (Run("status") != "Stopped" || Performers().Any() || samples <= priorSpeech || attacks + blasts + impacts + eyewear + throws + rpcCount != priorActions + 6)
                    throw new Exception("Fast state-only playback failed");
                priorSpeech = samples;
                Run("play " + label + " -1000");
                Next(23);
                break;
            case 23 when elapsed > 3f || AccessTools.Field(typeof(Director), "focus").GetValue(null) == null:
                if (Run("status") != "Stopped" || samples <= priorSpeech) throw new Exception("Fast reverse missed speech or cleanup");
                Log("Reverse, direction changes and large rates passed");
                mixing = true;
                shots.Clear();
                first = Run("play " + label + " 0.4 4.8 0").Split(' ')[0];
                second = Run("add " + label + " 0.4 4.8 0").Split(' ')[0];
                if (first == second || Run("active").Split('\n').Length != 2 ||
                    !Run(second + " rpclog off").Contains("rpclog=False") ||
                    !Run(first + " status").Contains("rpclog=True")) throw new Exception("Independent controls failed");
                Run(second + " rpclog on");
                Next(24);
                break;
            // Both paused stages need a tick to instantiate their own actors.
            case 24 when elapsed > 3f || (elapsed > .4f && Performers().Count() >= 2):
                var actors = Performers().ToArray();
                if (actors.Length != 2 || actors.Select(p => p.CurrentItem.Serial).Distinct().Count() != 2)
                    throw new Exception("Shared actor or inventory");
                Run(second + " seek 0.5");
                Run(first + " speed 2");
                Run(second + " speed 1.5");
                Next(25);
                break;
            case 25 when elapsed > 1.3f:
                if (shots.Count != 2 || shots.Distinct().Count() != 2 ||
                    !Run(first).Contains("shots=1 ") || !Run(second).Contains("shots=1 "))
                    throw new Exception("Concurrent shots did not map independently");
                Run(second + " pause");
                Run(first + " seek 4.75");
                Run(first + " resume");
                mixing = false;
                Run(second + " seek 0.4");
                Next(26);
                break;
            case 26 when elapsed > .5f:
                if (!Run(second).Contains("primary=True") ||
                    Run("active").Split('\n').Length != 1) throw new Exception("Playback promotion failed");
                secondActor = Actor().NetworkId;
                Log("Concurrent playback, separate IDs and promotion passed");
                var legacy = Environment.GetEnvironmentVariable("REPLAY_TEST_OVERLAY");
                if (!string.IsNullOrEmpty(legacy))
                {
                    mixing = true;
                    other = Run("play " + legacy + " 3.5 7.5 0").Split(' ')[0];
                    Next(27);
                }
                else Next(29);
                break;
            case 27 when elapsed > .5f:
                if (Performers().Count() != 2 || !Props().Any(p => p.Type == ItemType.Flashlight) ||
                    !Run(other).Contains("primary=False") || !Run(second).Contains("paused=True"))
                    throw new Exception("Different take did not load independently");
                Run(other + " seek 6.5");
                Next(28);
                break;
            case 28 when elapsed > .5f:
                if (!Performers().All(p => p.CurrentItem?.Type == ItemType.Flashlight))
                    throw new Exception("Overlay did not restore held item after seek");
                Run(other + " stop");
                mixing = false;
                Run(second + " resume");
                Next(29);
                break;
            case 29 when elapsed > .2f:
                if (Actor().NetworkId != secondActor || (other != null && !Run(second).Contains("paused=False")))
                    throw new Exception("Stopping an overlay interrupted primary playback");
                if (other != null) Log("Different takes, seek and independent stop passed");
                copies = Props();
                scene = Live().Except(copies).ToArray();
                if (copies.Contains(anchor)) throw new Exception("Original in copy list");
                Run("status");
                Run("stop");
                Next(10);
                break;
            case 10 when elapsed > 0.5f:
                Log($"World spawns={spawns} updates={updates} hides={hides} destroys={destroys}");
                if (Scp914.Scp914Controller.Singleton.KnobSetting != Scp914.Scp914KnobSetting.Fine) throw new Exception("914 not restored");
                if (virtualId != 0 || dictionaryId != 0 || spawns != destroys + hides) throw new Exception("World cleanup");
                Log($"Cleanup originals {scene.Length} remaining {Live().Length} copies {copies.Length}");
                if (scene.Any(p => !p.IsDestroyed && p.NetworkIdentity.visible == Visibility.ForceHidden) ||
                    copies.Any(p => !p.IsDestroyed && p.IsSpawned) || late.IsDestroyed ||
                    late.NetworkIdentity.visible == Visibility.ForceHidden)
                    throw new Exception("Cleanup mismatch");
                var check = new PlayerSearchingPickupEventArgs(listener.ReferenceHub, anchor.Base);
                PlayerEvents.OnSearchingPickup(check);
                if (!check.IsAllowed) throw new Exception("Borrowed pickup still protected");
                listener.Despawn();
                if (!load) Run("prepare " + label);
                Log("PASS " + label);
                Disable();
                Application.Quit();
                break;
        }
    }
}
