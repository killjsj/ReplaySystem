using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InventorySystem.Items;
using InventorySystem.Items.ThrowableProjectiles;
using InventorySystem.Items.Usables.Scp1344;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.Thirdperson.Subcontrollers;
using PlayerRoles.Subroutines;
using Utils;
using Utils.Networking;

namespace ReplaySystem
{
    internal sealed class ActionStage
    {
        readonly Dictionary<(uint, RoleTypeId, byte), byte[]> last = new();
        readonly HashSet<NetworkConnectionToClient> viewers = new(), fresh = new();
        static bool Ready(NetworkConnectionToClient c) => c.isAuthenticated && c.isReady && c.connectionId > 0 &&
            (c.identity == null || !c.identity.TryGetComponent<ReferenceHub>(out var hub) || !hub.IsDummy);

        void ObserveViewers()
        {
            fresh.Clear();
            viewers.RemoveWhere(c => !Ready(c) || !NetworkServer.connections.TryGetValue(c.connectionId, out var live) || c != live);
            foreach (var c in NetworkServer.connections.Values)
                if (Ready(c) && viewers.Add(c)) fresh.Add(c);
        }

        int abilities, models, throws, explosions, skipped;
        public int Deaths;
        public readonly PlayerImpacts Impacts = new();
        public string Stats => $"abilities={abilities} models={models} throws={throws} explosions={explosions} " +
            $"deaths={Deaths} actionSkipped={skipped} blasts={Impacts.Blasts} warheads={Impacts.Warheads} " +
            $"melee={Impacts.Swings} scp914={Impacts.Cycles}";

        public void Reset() => last.Clear();

        // The live dummy may publish its own observer count or other defaults.
        // Suppress only slots that already have a recorded state on this dummy.
        public bool Owns(SubroutineBase ability) =>
            last.Count != 0 && !ability.Role.Pooled && ability.Role.TryGetOwner(out var owner) &&
            last.ContainsKey((owner.netId, ability.Role.RoleTypeId, ability.SyncIndex));

        public void Release(Dummy actor)
        {
            if (actor.IsDestroyed || !(actor.RoleBase is ISubroutinedRole role)) return;
            for (int i = 0; i < role.SubroutineModule.AllSubroutines.Length; i++)
                last.Remove((actor.NetworkId, actor.Role, (byte)(i + 1)));
        }

        static bool Same(ArraySegment<byte> payload, byte[] bytes)
        {
            if (bytes == null || bytes.Length != payload.Count) return false;
            for (int i = 0; i < bytes.Length; i++)
                if (bytes[i] != payload.Array[payload.Offset + i]) return false;
            return true;
        }

        public void Play(ArraySegment<byte> data, Dictionary<uint,Dummy> actors, ItemStage items, IdentityMap map,
            RpcTrack track, WorldStage world = null)
        {
            if (data.Count == 0) return;
            if (data.Array[data.Offset] == (byte)ActionKind.Persistent) ObserveViewers();
            using var r = NetworkReaderPool.Get(data);
            while (r.Remaining != 0)
            {
                var kind = (ActionKind)r.ReadByte();
                if (kind == ActionKind.Speaker)
                {
                    byte channel = r.ReadByte(), controller = r.ReadByte();
                    int length = r.ReadUShort();
                    if (length == 0 || length > 512 || channel > 1) throw new InvalidDataException("Invalid speaker packet");
                    var samples = r.ReadBytesSegment(length);
                    world?.PlaySpeaker(controller, samples, channel);
                    continue;
                }
                if (kind == ActionKind.Process914)
                {
                    var mode = (Scp914.Scp914Mode)r.ReadByte();
                    var setting = (Scp914.Scp914KnobSetting)r.ReadByte();
                    if (Impacts.Area != null) continue;
                    if (!Impacts.Enabled || !Impacts.Primary) ActionCapture.Process914(mode, setting);
                    Impacts.Process914(mode, setting);
                    continue;
                }
                if (kind == ActionKind.Inspect1344)
                {
                    if (items.TryMapSerial(r.ReadUShort(), ItemType.SCP1344, out var serial))
                    {
                        var inspect = new Scp1344StatusMessage(serial, Scp1344Status.Inspecting);
                        ActionCapture.Inspect1344(inspect);
                        NetworkServer.SendToReady(inspect);
                    }
                    else skipped++;
                    continue;
                }
                if (kind == ActionKind.Explosion || kind == ActionKind.OwnedExplosion)
                {
                    uint thrower = kind == ActionKind.OwnedExplosion ? r.ReadUInt() : 0;
                    var message = r.Read<ExplosionUtils.GrenadeExplosionMessage>();
                    if (Impacts.Area?.Contains(message.Pos.Position) == false) continue;
                    NetworkServer.SendToReady(message);
                    var owner = actors.TryGetValue(thrower, out var source) && !source.IsDestroyed
                        ? source.ReferenceHub : null;
                    track.Mapping(thrower, owner?.netId ?? 0, "Explosion");
                    Director.Actions?.RecordBlast(message, owner?.netId ?? 0);
                    Impacts.Blast(message, owner);
                    explosions++;
                    continue;
                }
                if (kind == ActionKind.Throw)
                {
                    ushort serial = r.ReadUShort();
                    var request = (ThrowableNetworkHandler.RequestType)r.ReadByte();
                    if (!items.TryThrowSerial(serial, out ushort live)) { skipped++; continue; }
                    var audio = new ThrowableNetworkHandler.ThrowableItemAudioMessage(live, request);
                    ActionCapture.Throw(audio);
                    NetworkServer.SendToReady(audio);
                    throws++;
                    continue;
                }
                if (kind > ActionKind.Persistent) throw new InvalidDataException("Invalid action type");
                uint id = r.ReadUInt();
                var role = r.ReadRoleType();
                byte slot = r.ReadByte();
                var encoded = r.ReadArraySegmentAndSize();
                if (!actors.TryGetValue(id, out var actor) || actor.IsDestroyed || actor.Role != role)
                { skipped++; continue; }

                bool model = kind == ActionKind.Model;
                if (model ? !(actor.RoleBase is IFpcRole) : !(actor.RoleBase is ISubroutinedRole sr) ||
                    slot == 0 || slot > sr.SubroutineModule.AllSubroutines.Length)
                { skipped++; continue; }

                var key = (actor.NetworkId, role, slot);
                bool unchanged = kind == ActionKind.Persistent && last.TryGetValue(key, out var prev) && Same(encoded, prev);
                if (unchanged && fresh.Count == 0) continue;
                using var body = NetworkWriterPool.Get();
                RpcReferences.Reset(body);
                if (!RpcReferences.Rewrite(encoded, body, map, items, out _, false, track) || body.Position > (model ? 255 : 65790))
                { skipped++; continue; }

                track.Mapping(id, actor.NetworkId, model ? "Model" : "Ability");
                if (kind != ActionKind.Persistent) Director.Actions?.RecordAction(kind, actor.ReferenceHub, slot, body);
                // The two stock readers use different header order and lengths.
                // Never execute a recorded ClientWriteCmd on the live server.
                using var packet = NetworkWriterPool.Get();
                packet.WriteUShort(model ? NetworkMessages.GetId<SubcontrollerRpcHandler.SubcontrollerRpcMessage>() :
                    NetworkMessages.GetId<SubroutineMessage>());
                if (!model) packet.WriteByte(slot);
                packet.WriteReferenceHub(actor.ReferenceHub);
                packet.WriteRoleType(role);
                if (model) packet.WriteByte(slot);
                packet.WriteByte((byte)Math.Min(body.Position, 255));
                if (!model && body.Position >= 255) packet.WriteUShort((ushort)(body.Position - 255));
                var segment = body.ToArraySegment();
                packet.WriteBytes(segment.Array, segment.Offset, segment.Count);
                var bytes = packet.ToArraySegment();
                if (unchanged)
                {
                    foreach (var viewer in fresh) viewer.Send(bytes);
                    continue;
                }
                foreach (var c in NetworkServer.connections.Values)
                    if (Ready(c)) c.Send(bytes);
                // Standard SCP claws send an empty trigger, then a one-byte result.
                if (kind == ActionKind.Ability && body.Position == 1 && Impacts.Enabled)
                    Impacts.Melee(actor.ReferenceHub, ((ISubroutinedRole)actor.RoleBase).SubroutineModule.AllSubroutines[slot - 1]);
                if (model) models++; else abilities++;
                if (kind == ActionKind.Persistent) last[key] = encoded.ToArray();
            }
        }
    }
}
