using System;
using System.Collections.Generic;
using System.IO;
using Cassie;
using LightContainmentZoneDecontamination;
using Mirror;
using PlayerRoles;
using PlayerStatsSystem;
using Respawning;
using Respawning.NamingRules;
using Respawning.Waves;
using Respawning.Waves.Generic;
using Scp914;
using Subtitles;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    internal sealed class SceneCapture
    {
        readonly NetworkWriter broadcasts = new();
        readonly HashSet<string> names = new();

        internal static bool Warhead(SubtitleType type) =>
            type == SubtitleType.AlphaWarheadEngage || type == SubtitleType.AlphaWarheadCancelled ||
            type == SubtitleType.AlphaWarheadResumed || type == SubtitleType.DeadMansSwitch;

        public void RecordPacket(ArraySegment<byte> packet) => broadcasts.WriteArraySegmentAndSize(packet);

        public void Unit(ArraySegment<byte> packet)
        {
            // UnitNameMessage.Write also appends to vanilla history. Observe
            // the serialized result only, once across all recipients.
            if (names.Add(Convert.ToBase64String(packet.Array, packet.Offset, packet.Count)))
                broadcasts.WriteArraySegmentAndSize(packet);
        }

        public void Record<T>(T value) where T : struct, NetworkMessage
        {
            using var packet = NetworkWriterPool.Get();
            NetworkMessages.Pack(value, packet);
            broadcasts.WriteArraySegmentAndSize(packet.ToArraySegment());
        }

        public void Write(NetworkWriter w)
        {
            if (Director.RecordingArea != null)
            {
                w.WriteUInt(0);
                w.WriteUInt(0);
                broadcasts.Position = 0;
                names.Clear();
                return;
            }
            using var snapshot = NetworkWriterPool.Get();
            Snapshot(snapshot);
            w.WriteArraySegmentAndSize(snapshot.ToArraySegment());
            w.WriteArraySegmentAndSize(broadcasts.ToArraySegment());
            broadcasts.Position = 0;
            names.Clear();
        }

        public static void Snapshot(NetworkWriter w)
        {
            var machine = Scp914Controller.Singleton;
            w.WriteByte(machine == null ? byte.MaxValue : (byte)machine.KnobSetting);
            var warhead = AlphaWarheadController.Singleton;
            w.WriteBool(warhead != null);
            if (warhead != null)
            {
                w.WriteAlphaWarheadSyncInfo(warhead.NetworkInfo);
                w.WriteDouble(warhead.NetworkCooldownEndTime);
            }
            var decon = DecontaminationController.Singleton;
            w.WriteBool(decon != null);
            if (decon != null)
            {
                w.WriteFloat(DecontaminationController.ElapsedTime);
                w.WriteString(decon.Network_elevatorsCustomText);
                w.WriteByte((byte)decon.Network_decontaminationOverride);
            }
            // WaveUpdateMessage.Write fetches values from the LIVE wave even
            // for a deserialized packet. Store its actual wire representation.
            for (int i = 0; i < WaveManager.Waves.Count; i++)
            {
                if (!(WaveManager.Waves[i] is TimeBasedWave wave) || wave.Timer == null) continue;
                using var p = NetworkWriterPool.Get();
                p.WriteUShort(NetworkMessages.GetId<WaveUpdateMessage>());
                p.WriteInt(i);
                p.WriteByte((byte)UpdateMessageFlags.All);
                if (wave is ILimitedWave limited) p.WriteInt(limited.RespawnTokens);
                p.WriteFloat(wave.Timer.SpawnIntervalSeconds);
                p.WriteFloat(wave.Timer.TimePassed);
                p.WriteFloat(wave.Timer.PauseTimeLeft);
                p.WriteBool(wave.Timer.IsForcefullyPaused);
                w.WriteArraySegmentAndSize(p.ToArraySegment());
            }
        }
    }

    internal sealed class SceneTrack
    {
        static readonly int AdminSlot = Array.IndexOf(PlayerStats.DefinedModules, typeof(AdminFlagsStat));
        readonly List<(int Time, byte[] Data)> oldEvents = new();
        readonly Dictionary<uint,List<(int Time, byte Role)>> roles = new();
        readonly Dictionary<uint,List<(int Time, byte Flags)>> flags = new();
        int prior = -1;
        double nextRefresh;
        bool active;
        Scp914KnobSetting? original;
        public int Announcements { get; private set; }
        public int Subtitles { get; private set; }
        public int Waves { get; private set; }
        public int Updates { get; private set; }

        static bool Public(ushort id) =>
            id == NetworkMessages.GetId<CassieTtsPayload>() || id == NetworkMessages.GetId<WaveUpdateMessage>() ||
            id == NetworkMessages.GetId<UnitNameMessage>() || id == NetworkMessages.GetId<DecontaminationAnnouncementMessage>() ||
            id == NetworkMessages.GetId<DecontaminationElapsedMessage>();

        static bool WarheadSubtitle(ArraySegment<byte> packet) =>
            packet.Count >= 5 && BitConverter.ToUInt16(packet.Array, packet.Offset) == NetworkMessages.GetId<SubtitleMessage>() &&
            packet.Array[packet.Offset + 2] == 1 &&
            SceneCapture.Warhead((SubtitleType)packet.Array[packet.Offset + packet.Count - 1]);

        // ITM6 lacks the observer roster and public track. ITM7 lacks only the subtitles.
        // Recover only these known fields from the matching diagnostic file.
        public SceneTrack(Take take, string rawPath)
        {
            var ext = ItemFrame.Extension(take.Read(0));
            if (ext.Count < 4 || !File.Exists(rawPath)) return;
            uint version = BitConverter.ToUInt32(ext.Array, ext.Offset);
            bool legacy = version == ItemCapture.InteractionExtension;
            if (!legacy && version != ItemCapture.SceneExtension) return;
            try
            {
                using var reader = new Recorder.Player(rawPath);
                var recent = new Dictionary<string,int>();
                reader.ReadUntil(TimeSpan.MaxValue, entry =>
                {
                    var bytes = entry.Data;
                    ushort id = entry.MessageId;
                    int ms = (int)entry.Time.TotalMilliseconds;
                    if (WarheadSubtitle(new ArraySegment<byte>(bytes)) || legacy && Public(id))
                    {
                        string key = Convert.ToBase64String(bytes);
                        if (recent.TryGetValue(key, out int t) && ms - t < 100) return;
                        recent[key] = ms;
                        oldEvents.Add((ms, bytes));
                    }
                    else if (legacy && bytes.Length >= 6)
                    {
                        uint actor = BitConverter.ToUInt32(bytes, 2);
                        if (id == NetworkMessages.GetId<RoleSyncInfo>() && bytes.Length >= 7)
                        {
                            if (!roles.TryGetValue(actor, out var list)) roles.Add(actor, list = new());
                            list.Add((ms, bytes[6]));
                        }
                        else if (id == NetworkMessages.GetId<ObjectDestroyMessage>() && roles.TryGetValue(actor, out var past))
                            past.Add((ms, byte.MaxValue));
                        else if (id == NetworkMessages.GetId<SyncedStatMessages.StatMessage>() &&
                            bytes.Length == 9 && bytes[6] == AdminSlot && bytes[7] == (byte)SyncedStatMessages.StatMessageType.CurrentValue)
                        {
                            if (!flags.TryGetValue(actor, out var list)) flags.Add(actor, list = new());
                            list.Add((ms, bytes[8]));
                        }
                    }
                }, outgoingOnly: true, copy: false);
                Logger.Info($"Legacy replay recovered {roles.Count} role histories, {flags.Count} admin histories, {oldEvents.Count} public messages");
            }
            catch (Exception e) { Logger.Warn("Could not recover supplemental replay data: " + e.Message); }
        }

        public void Supplement(int time, Dictionary<uint,PlayerFrame> players, Action<uint> spectator)
        {
            foreach (var pair in roles)
            {
                var entries = pair.Value;
                for (int i = entries.Count - 1; i >= 0; i--)
                {
                    if (entries[i].Time > time) continue;
                    if (entries[i].Role == (byte)RoleTypeId.Spectator) spectator(pair.Key);
                    break;
                }
            }
            foreach (var p in players)
            {
                if (!flags.TryGetValue(p.Key, out var entries)) continue;
                for (int i = entries.Count - 1; i >= 0; i--)
                    if (entries[i].Time <= time) { p.Value.Flags = (AdminFlags)entries[i].Flags; break; }
            }
        }

        public void Knob(byte value)
        {
            var machine = Scp914Controller.Singleton;
            if (value > (byte)Scp914KnobSetting.VeryFine || machine == null) return;
            original ??= machine.KnobSetting;
            if ((byte)machine.KnobSetting != value) machine.Network_knobSetting = (Scp914KnobSetting)value;
        }

        static void Send(ArraySegment<byte> packet)
        {
            foreach (var c in NetworkServer.connections.Values)
                if (c.isReady && c.isAuthenticated && c.connectionId > 0) c.Send(packet);
        }

        void Broadcast(ArraySegment<byte> packet, RpcTrack track)
        {
            if (packet.Count < 2) return;
            ushort id = BitConverter.ToUInt16(packet.Array, packet.Offset);
            if (WarheadSubtitle(packet)) Subtitles++;
            else if (!Public(id)) return;
            if (id == NetworkMessages.GetId<CassieTtsPayload>()) Announcements++;
            if (id != NetworkMessages.GetId<UnitNameMessage>()) Director.Events?.Scene.RecordPacket(packet);
            if (id == NetworkMessages.GetId<WaveUpdateMessage>()) Waves++;
            Send(packet);
        }

        public void Apply(ItemFrame frame, int time, bool emit, bool reset, RpcTrack track, bool animation)
        {
            if (frame.Scene.Count != 0)
            {
                if (!animation) Knob(frame.Scene.Array[frame.Scene.Offset]);
                if (!active || reset || NetworkTime.time >= nextRefresh || emit && frame.PublicEvents.Count != 0)
                {
                    active = true;
                    nextRefresh = NetworkTime.time + 1;
                    Refresh(frame.Scene, frame.Clock, false, animation);
                    Updates++;
                }
            }
            if (emit && frame.PublicEvents.Count != 0)
            {
                using var r = NetworkReaderPool.Get(frame.PublicEvents);
                while (r.Remaining > 0) Broadcast(r.ReadArraySegmentAndSize(), track);
            }
            if (oldEvents.Count > 0)
            {
                if (emit && (reset || time != prior))
                {
                    int after = prior < 0 || time <= prior ? time - 1 : prior;
                    foreach (var e in oldEvents)
                        if (e.Time > after && e.Time <= time) Broadcast(new ArraySegment<byte>(e.Data), track);
                }
                prior = time;
            }
        }

        // Use the stock SyncVar delta framing. Never arm a live warhead,
        // start a decontamination or change the live server's spawn budget.
        static void Delta(NetworkBehaviour behaviour, NetworkWriter fields)
        {
            if (behaviour == null || behaviour.netId == 0) return;
            using var w = NetworkWriterPool.Get();
            Compression.CompressVarUInt(w, 1UL << behaviour.ComponentIndex);
            w.WriteByte(unchecked((byte)(16 + fields.Position)));
            w.WriteULong(0);
            w.WriteULong(3);
            var b = fields.ToArraySegment();
            w.WriteBytes(b.Array, b.Offset, b.Count);
            NetworkServer.SendToReadyObservers(behaviour.netIdentity,
                new EntityStateMessage { netId = behaviour.netId, payload = w.ToArraySegment() }, true);
        }

        public bool Decontaminating { get; private set; }

        void Refresh(ArraySegment<byte> snapshot, double clock, bool live, bool animation = false)
        {
            using var r = NetworkReaderPool.Get(snapshot);
            r.ReadByte();
            if (r.ReadBool())
            {
                var info = r.ReadAlphaWarheadSyncInfo();
                double cooldown = r.ReadDouble();
                double offset = live ? 0 : NetworkTime.time - clock;
                if (info.StartTime != 0) info.StartTime += offset;
                if (cooldown != 0) cooldown += offset;
                using var body = NetworkWriterPool.Get();
                body.WriteAlphaWarheadSyncInfo(info);
                body.WriteDouble(cooldown);
                if (!animation) Delta(AlphaWarheadController.Singleton, body);
            }
            if (r.ReadBool())
            {
                float elapsed = r.ReadFloat();
                using var body = NetworkWriterPool.Get();
                body.WriteString(r.ReadString());
                byte status = r.ReadByte();
                Decontaminating = (DecontaminationStatus)status == DecontaminationStatus.Decontaminating;
                if (animation) return;
                body.WriteByte(status);
                Delta(DecontaminationController.Singleton, body);
                NetworkServer.SendToReady(new DecontaminationElapsedMessage(elapsed));
            }
            if (animation) return;
            while (r.Remaining > 0)
            {
                var packet = r.ReadArraySegmentAndSize();
                if (packet.Count >= 7 && BitConverter.ToUInt16(packet.Array, packet.Offset) == NetworkMessages.GetId<WaveUpdateMessage>())
                    Send(packet);
            }
        }

        public void Restore()
        {
            if (original.HasValue && Scp914Controller.Singleton != null)
                Scp914Controller.Singleton.Network_knobSetting = original.Value;
            if ((!active && oldEvents.Count == 0) || !NetworkServer.active) return;
            using var state = NetworkWriterPool.Get();
            SceneCapture.Snapshot(state);
            Refresh(state.ToArraySegment(), 0, true);
        }
    }
}
