using System;
using System.Reflection;
using System.Collections.Generic;
using InventorySystem;
using InventorySystem.Items;
using InventorySystem.Items.Firearms;
using InventorySystem.Items.Firearms.Modules;
using InventorySystem.Items.Usables;
using HarmonyLib;
using InventorySystem.Items.Autosync;
using Mirror;
using Mirror.RemoteCalls;
using Utils.Networking;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    // Capture once, before Mirror expands a broadcast into per-connection sends.
    // TargetRPC and private item traffic stay in the raw track.
    internal sealed class RpcTrack
    {
        public RpcTrack(string label = null) => Label = label;
        public string Label { get; }
        public bool LogMappings { get; set; } = true;
        // The same serial or netId may be used by many different RPCs.
        internal HashSet<(bool Serial, uint From, uint To)> Seen = new();
        public void Mapping(uint from, uint to, string source, bool serial = false)
        {
            if (!LogMappings || from == 0 || to == 0 || !Seen.Add((serial, from, to))) return;
            Logger.Info($"[RPC map] {Label} {source} {(serial ? "serial" : "netId")}={from} -> {to}");
        }

        const byte Client = 1, Parent = 2, Player = 3, Item = 4, Mapped = 5;
        internal readonly RpcReferences References = new();
        public int MappedArguments { get; private set; }
        public int Unresolved { get; private set; }
        readonly NetworkWriter events = new();
        public readonly SceneCapture Scene = new();
        readonly NetworkWriter interactions = new();
        public bool Pending => events.Position > 0 || interactions.Position > 0;
        public enum Interaction : byte { Start, Cancel, Completed, Shot, Sound }
        readonly int[] totals = new int[5];
        public string Stats => $"shots={totals[3]} uses={totals[0]} cancels={totals[1]} completed={totals[2]} gunSounds={totals[4]}";

        public void Played(Interaction kind, bool success)
        {
            if (success) totals[(int)kind]++;
            else Skipped++;
        }

        public static void Completed(ReferenceHub owner, UsableItem item) =>
            Director.Events?.Use(Interaction.Completed, item.ItemSerial);

        public void Use(Interaction kind, ushort serial)
        {
            if (Director.RecordingArea?.OwnsItem(serial) == false) return;
            interactions.WriteByte((byte)kind);
            interactions.WriteUShort(serial);
            totals[(int)kind]++;
        }

        public void GunSound(AudioModule module, int index, float range, float pitch)
        {
            if (Director.RecordingArea?.OwnsItem(module.ItemId.SerialNumber) == false) return;
            Use(Interaction.Sound, module.ItemId.SerialNumber);
            interactions.WriteByte(module.SyncId);
            interactions.WriteByte((byte)index);
            interactions.WriteFloat(range);
            interactions.WriteFloat(pitch);
        }

        public void DrainInteractions(NetworkWriter w)
        {
            w.WriteArraySegmentAndSize(interactions.ToArraySegment());
            interactions.Position = 0;
        }
        static readonly FieldInfo Mode = AccessTools.Field(typeof(AutosyncRpc), "_mode");

        internal static void Capture(NetworkBehaviour __instance, string __0, int __1, NetworkWriter __2, int __3, bool __4)
        {
            var track = Director.Events;
            if (track == null || __instance.netIdentity == null || !__instance.isServer) return;
            if (Director.RecordingArea is ReplayArea area &&
                (__instance.netIdentity.TryGetComponent<ReferenceHub>(out var owner) ? !area.Contains(owner) :
                    !area.Contains(__instance.netIdentity.transform.position))) return;
            // Playback drives pickup physics from the timed pose. Raw order clocks
            // cannot be reused after a seek or when the client has just joined.
            if (__0.IndexOf("HintDisplay", StringComparison.OrdinalIgnoreCase) >= 0 || __0.Contains("::SendPhysicsModuleRpc(") || __0.Contains("::RpcRoundStarted(") ||
                __0.Contains(" RoundSummary::") || __0.Contains(" ServerRoles::")) return;
            int start = track.events.Position;
            try
            {
                bool mapped = track.References.HasReferences(__2, __0);
                using var encoded = mapped ? NetworkWriterPool.Get() : null;
                if (mapped && !track.References.Encode(__2, encoded))
                {
                    track.Unresolved++;
                    return;
                }
                var w = track.events;
                w.WriteByte(mapped ? Mapped : Client);
                new ObjectKey(__instance.netIdentity).Write(w);
                new BehaviourKey(__instance).Write(w);
                w.WriteString(__0);
                w.WriteUShort(unchecked((ushort)__1));
                w.WriteInt(__3);
                w.WriteBool(__4);
                w.WriteArraySegmentAndSize((encoded ?? __2).ToArraySegment());
            }
            catch (Exception e) { track.events.Position = start; Logger.Error(e.ToString()); }
        }

        // Conditional broadcasts also carry private updates. Only the observer
        // shot opcodes of known action modules are suitable for public replay.
        static bool IsShot(ArraySegment<byte> packet)
        {
            var bytes = packet.Array;
            int at = packet.Offset;
            int length = packet.Count - 6;
            if (length < 2 || length >= 255 || bytes[at + 5] != length ||
                !InventoryItemLoader.TryGetItem<Firearm>((ItemType)bytes[at + 4], out var gun)) return false;
            var parts = gun.AllSubcomponents;
            int slot = bytes[at + 6];
            if (parts == null || slot >= parts.Length) return false;
            byte opcode = bytes[at + 7];
            return parts[slot] switch
            {
                AutomaticActionModule => opcode == 3 && length == 3,
                DoubleActionModule => opcode == 3 && length == 2,
                PumpActionModule => opcode == 2 && length >= 3,
                DisruptorActionModule => opcode == 5 && length == 3,
                _ => false
            };
        }

        internal static void CaptureItem(AutosyncRpc __instance, AutosyncMessage __0)
        {
            var track = Director.Events;
            if (track == null || !NetworkServer.active) return;
            int start = track.events.Position;
            try
            {
                string mode = Mode.GetValue(__instance).ToString();
                if (mode != "Conditional" && mode != "AllClients") return;
                using var writer = NetworkWriterPool.Get();
                NetworkMessages.Pack(__0, writer);
                var packet = writer.ToArraySegment();
                bool shot = IsShot(packet);
                if (shot || mode == "AllClients") track.RecordItem(packet, shot);
            }
            catch (Exception e) { track.events.Position = start; Logger.Error(e.ToString()); }
        }

        public void RecordItem(ArraySegment<byte> packet, bool shot)
        {
            if (Director.RecordingArea is ReplayArea area &&
                (packet.Count < 4 || !area.OwnsItem(BitConverter.ToUInt16(packet.Array, packet.Offset + 2)))) return;
            var destination = shot ? interactions : events;
            destination.WriteByte(shot ? (byte)Interaction.Shot : Item);
            destination.WriteArraySegmentAndSize(packet);
            if (shot) totals[(int)Interaction.Shot]++;
        }

        public void Drain(NetworkWriter w)
        {
            w.WriteArraySegmentAndSize(events.ToArraySegment());
            events.Position = 0;
        }

        public int Sent { get; private set; }
        public int Skipped { get; private set; }
        public int ItemEvents { get; private set; }
        public int Templates { get; private set; }

        public void Play(ArraySegment<byte> bytes, IdentityMap map, ItemStage items, PlayerImpacts impacts, bool animation)
        {
            if (bytes.Count == 0) return;
            using var r = NetworkReaderPool.Get(bytes);
            while (r.Remaining > 0)
            {
                byte kind = r.ReadByte();
                if (kind == Item)
                {
                    var packet = r.ReadArraySegmentAndSize();
                    // Zero is a type-wide template. Its nested item references
                    // have no generic schema, so it is not an instance update.
                    if (packet.Count >= 6 && packet.Array[packet.Offset + 2] == 0 &&
                        packet.Array[packet.Offset + 3] == 0) Templates++;
                    else if (items.Broadcast(packet, this)) ItemEvents++;
                    else Skipped++;
                    continue;
                }
                if (kind != Mapped && (kind < Client || kind > Player)) throw new System.IO.InvalidDataException("Invalid RPC record");
                var target = new ObjectKey(r);
                var component = new BehaviourKey(r);
                string signature = r.ReadString();
                ushort hash = r.ReadUShort();
                int channel = r.ReadInt();
                bool includeOwner = r.ReadBool();
                var argument = kind == Parent || kind == Player ? new ObjectKey(r) : default;
                var payload = r.ReadArraySegmentAndSize();
                bool simulated = map.Virtual(target.Recorded, out var obj);
                var identity = simulated ? obj.Model : map.Resolve(target);
                // Animations have no scene bindings. Validate the recorded
                // controller before applying the player-only detonation effect.
                if (animation && signature == "System.Void AlphaWarheadController::RpcDetonate(System.Boolean)" &&
                    AlphaWarheadController.Singleton != null &&
                    new ObjectKey(AlphaWarheadController.Singleton.netIdentity).StableAnchor == target.StableAnchor)
                    identity = AlphaWarheadController.Singleton.netIdentity;
                byte componentIndex = 0;
                var behaviour = identity == null ? null : component.Resolve(identity, out componentIndex);
                var method = RemoteProcedureCalls.GetDelegate(hash)?.Method;
                if (behaviour == null || method == null || !method.DeclaringType.IsInstanceOfType(behaviour) ||
                    unchecked((ushort)Mirror.Extensions.GetStableHashCode(signature)) != hash)
                {
                    Skipped++;
                    continue;
                }
                using var rewritten = kind == Client ? null : NetworkWriterPool.Get();
                if (rewritten != null) RpcReferences.Reset(rewritten);
                if (kind == Mapped)
                {
                    if (!RpcReferences.Rewrite(payload, rewritten, map, items, out int count, false, this))
                    {
                        Unresolved++;
                        Skipped++;
                        continue;
                    }
                    MappedArguments += count;
                    payload = rewritten.ToArraySegment();
                }
                else if (kind == Parent || kind == Player) // legacy takes
                {
                    var live = map.Resolve(argument);
                    uint mapped = live == null ? map.Remap(argument.Recorded) : live.netId;
                    if (argument.Recorded != 0 && (mapped == 0 || kind == Player && live == null))
                    { Skipped++; continue; }
                    Mapping(argument.Recorded, mapped, "Argument");
                    if (kind == Parent) RpcReferences.Identity(rewritten);
                    if (kind == Parent) rewritten.WriteUInt(mapped);
                    else rewritten.WriteReferenceHub(live == null ? null : live.GetComponent<ReferenceHub>());
                    if (payload.Count > 0) rewritten.WriteBytes(payload.Array, payload.Offset, payload.Count);
                    payload = rewritten.ToArraySegment();
                }
                if (behaviour is AlphaWarheadController && signature.Contains("::RpcDetonate("))
                    impacts?.Warhead();
                var msg = new RpcMessage
                {
                    netId = simulated ? obj.Id : identity.netId,
                    componentIndex = componentIndex,
                    functionHash = hash,
                    payload = payload
                };
                Mapping(target.Recorded, msg.netId, signature);
                if (!simulated && Director.Events != null)
                {
                    using var raw = rewritten == null ? NetworkWriterPool.Get() : null;
                    if (raw != null)
                    {
                        RpcReferences.Reset(raw);
                        if (payload.Count != 0) raw.WriteBytes(payload.Array, payload.Offset, payload.Count);
                    }
                    Capture(behaviour, signature, hash, rewritten ?? raw, channel, includeOwner);
                }
                if (simulated) obj.Send(msg, channel);
                else NetworkServer.SendToReadyObservers(identity, msg, includeOwner, channel);
                Sent++;
            }
        }
    }
}
