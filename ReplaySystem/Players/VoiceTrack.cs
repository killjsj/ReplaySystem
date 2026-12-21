using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Events.Handlers;
using LabApi.Features.Wrappers;
using Mirror;
using PlayerRoles.Voice;
using VoiceChat;
using VoiceChat.Codec;
using VoiceChat.Codec.Enums;
using VoiceChat.Networking;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    internal sealed class VoiceCapture
    {
        readonly NetworkWriter buffer = new();
        public int Count { get; private set; }
        public bool Pending => buffer.Position != 0;

        // After cancellation and plugin edits, before per-listener channel routing.
        internal static void Record(PlayerSendingVoiceMessageEventArgs __0)
        {
            var track = Director.Voice;
            if (track == null || !__0.IsAllowed) return;
            var msg = __0.Message;
            if (msg.SpeakerNull || msg.Speaker == null || msg.Speaker.netId == 0 ||
                msg.Channel == VoiceChatChannel.None || msg.Data == null || msg.DataLength < 1 ||
                msg.DataLength > 512 || msg.DataLength > msg.Data.Length ||
                !VoiceChatPrivacySettings.CheckUserFlags(msg.Speaker, VcPrivacyFlags.AllowRecording)) return;
            track.Append(msg);
        }

        public void Append(VoiceMessage msg)
        {
            if (Director.RecordingArea?.Contains(msg.Speaker) == false) return;
            int now = Director.Elapsed;
            uint id = msg.Speaker.netId;
            var w = buffer;
            w.WriteUInt(id);
            w.WriteInt(now);
            w.WriteByte((byte)msg.Channel);
            w.WriteUShort((ushort)msg.DataLength);
            w.WriteBytes(msg.Data, 0, msg.DataLength); // VoiceTransceiver reuses this array.
            Count++;
        }

        public void Drain(NetworkWriter writer)
        {
            writer.WriteArraySegmentAndSize(buffer.ToArraySegment());
            buffer.Position = 0;
        }
    }

    internal sealed class VoicePlayback : IDisposable
    {
        readonly struct Packet
        {
            public readonly int Time;
            public readonly VoiceChatChannel Channel;
            public readonly ArraySegment<byte> Data;
            public Packet(NetworkReader r, bool reverse)
            {
                Time = r.ReadInt();
                Channel = (VoiceChatChannel)r.ReadByte();
                int size = r.ReadUShort();
                if (size < 1 || size > 512 || Time < 0 || Channel == VoiceChatChannel.None)
                    throw new InvalidDataException("Invalid voice packet");
                Data = r.ReadBytesSegment(size);
                if (reverse) Time = -Time;
            }
        }

        sealed class Stream : IDisposable
        {
            public readonly Queue<Packet> Packets = new();
            public readonly byte[] Data = new byte[512];
            public int LastPacket;
            OpusDecoder decoder;
            OpusEncoder encoder;
            float[] pcm, output;
            double cursor, due;
            int samples, filled, last;
            VoiceChatChannel channel;

            // RFC 6716 section 3.2. Two equal-configuration single frames can
            // share a TOC. Leave complex or oversized packets byte-for-byte intact.
            public int Normal(Packet first)
            {
                var a = first.Data;
                Array.Copy(a.Array, a.Offset, Data, 0, a.Count);
                if (Packets.Count == 0 || (Data[0] & 3) != 0) return a.Count;
                var second = Packets.Peek();
                var b = second.Data;
                int length = a.Count - 1;
                if (second.Channel != first.Channel || second.Time - first.Time > 20 ||
                    b.Array[b.Offset] != Data[0] || length >= 252 || a.Count + b.Count > Data.Length)
                    return a.Count;
                Packets.Dequeue();
                int end = a.Count;
                if (a.Count == b.Count) Data[0] |= 1;
                else
                {
                    Data[0] |= 2;
                    Array.Copy(Data, 1, Data, 2, length);
                    Data[1] = (byte)length;
                    end++;
                }
                Array.Copy(b.Array, b.Offset + 1, Data, end, b.Count - 1);
                return end + b.Count - 1;
            }

            // Keep a separate codec clock per actor. At slow speeds even one
            // input frame can span several server updates.
            public void Resample(double now, double speed, bool end, VoicePlayback owner, ReferenceHub hub)
            {
                if (decoder == null)
                {
                    decoder = new OpusDecoder();
                    encoder = new OpusEncoder(OpusApplicationType.Voip);
                    pcm = new float[5760];
                    output = new float[960];
                }
                while (true)
                {
                    if (cursor >= samples)
                    {
                        if (Packets.Count == 0 || Packets.Peek().Time > now) break;
                        var p = Packets.Dequeue();
                        if (channel != p.Channel || p.Time - last > 60)
                        {
                            Flush(owner, hub);
                            channel = p.Channel;
                            cursor = 0;
                            due = p.Time;
                        }
                        else cursor -= samples;
                        last = p.Time;
                        Array.Copy(p.Data.Array, p.Data.Offset, Data, 0, p.Data.Count);
                        samples = decoder.Decode(Data, p.Data.Count, pcm);
                        if (owner.reverse && samples > 0) Array.Reverse(pcm, 0, samples);
                        if (samples <= 0) { samples = 0; cursor = 0; continue; }
                    }
                    if (due > now) break;
                    while (cursor < samples && filled < output.Length)
                    {
                        int i = (int)cursor;
                        float next = pcm[Math.Min(i + 1, samples - 1)];
                        output[filled++] = pcm[i] + (next - pcm[i]) * (float)(cursor - i);
                        cursor += speed;
                    }
                    if (filled == output.Length)
                    {
                        Flush(owner, hub);
                        due += 20 * speed;
                    }
                }
                if (end || (cursor >= samples && now - last > 60)) Flush(owner, hub);
            }

            void Flush(VoicePlayback owner, ReferenceHub hub)
            {
                if (filled == 0) return;
                Array.Clear(output, filled, output.Length - filled);
                filled = 0;
                owner.Send(hub, channel, Data, encoder.Encode(output, Data, output.Length));
            }

            public void ResetCodec()
            {
                decoder?.Dispose();
                encoder?.Dispose();
                decoder = null;
                encoder = null;
                pcm = output = null;
                cursor = due = samples = filled = last = 0;
                channel = VoiceChatChannel.None;
            }

            public void Dispose()
            {
                ResetCodec();
                Packets.Clear();
            }
        }

        static readonly Action<VoiceModuleBase, VoiceChatChannel> SetChannel =
            AccessTools.MethodDelegate<Action<VoiceModuleBase, VoiceChatChannel>>(
                AccessTools.PropertySetter(typeof(VoiceModuleBase), nameof(VoiceModuleBase.CurrentChannel)));
        readonly Dictionary<uint, Stream> streams = new();
        readonly List<uint> expired = new();
        int loaded = -1;
        double start, speed = 1;
        bool reverse;
        readonly ItemFrame crossed = new();
        readonly List<(uint Id, Packet Data)> backwards = new();
        static double AudioSpeed(double rate) => Math.Min(64, Math.Max(.05, Math.Abs(rate)));
        public bool Enabled { get; private set; } = true;
        public int Messages { get; private set; }
        public int Deliveries { get; private set; }

        public void Reset(double position, double rate, bool enabled)
        {
            Dispose();
            reverse = rate < 0;
            start = reverse ? -position : position;
            speed = AudioSpeed(rate);
            Enabled = enabled;
            loaded = -1;
        }

        public void SetSpeed(double rate)
        {
            // Preserve the look-ahead queue. Reloading from the new clock
            // position skips packets crossed by the first tick at the new rate.
            if (AudioSpeed(rate) == 1 && speed != 1)
                foreach (var stream in streams.Values) stream.ResetCodec();
            speed = AudioSpeed(rate);
        }

        void Queue(uint id, Packet packet)
        {
            if (!streams.TryGetValue(id, out var stream)) streams[id] = stream = new Stream();
            stream.LastPacket = packet.Time;
            stream.Packets.Enqueue(packet);
        }

        public void Read(int index, ArraySegment<byte> data, int limit)
        {
            if (!Enabled || loaded >= 0 && (reverse ? index >= loaded : index <= loaded)) return;
            loaded = index;
            if (data.Count == 0) return;
            using var r = NetworkReaderPool.Get(data);
            backwards.Clear();
            while (r.Remaining > 0)
            {
                uint id = r.ReadUInt();
                var p = new Packet(r, reverse);
                if (p.Time < start || p.Time > (reverse ? -limit : limit)) continue;
                if (reverse) backwards.Add((id, p));
                else Queue(id, p);
            }
            for (int i = backwards.Count - 1; i >= 0; i--) Queue(backwards[i].Id, backwards[i].Data);
            backwards.Clear();
        }

        // Voice is independent of the world catch-up limit. Read just the
        // length-delimited speech block when movement skips intermediate poses.
        public void Cross(Take take, int first, int last, int limit)
        {
            if (!Enabled) return;
            int step = reverse ? -1 : 1;
            if (loaded >= 0) first = reverse ? Math.Min(first, loaded - 1) : Math.Max(first, loaded + 1);
            for (int i = first; (last - i) * step >= 0; i += step)
            {
                using var r = NetworkReaderPool.Get(ItemFrame.Extension(take.Read(i)));
                var speech = crossed.ReadTracks(r, true);
                // Packets normally reference the current frame. Avoid retaining
                // full world snapshots when one tick crosses a long interval.
                if (speech.Count > 0 && first != last)
                {
                    byte[] compact = new byte[speech.Count];
                    Buffer.BlockCopy(speech.Array, speech.Offset, compact, 0, speech.Count);
                    speech = new ArraySegment<byte>(compact);
                }
                Read(i, speech, limit);
            }
        }

        public void Play(Dictionary<uint, Dummy> actors, double time, bool end)
        {
            if (reverse) time = -time;
            expired.Clear();
            foreach (var pair in streams)
            {
                var s = pair.Value;
                if (s.Packets.Count == 0 && time - s.LastPacket > 500)
                {
                    expired.Add(pair.Key);
                    s.Dispose();
                    continue;
                }
                if (!actors.TryGetValue(pair.Key, out var actor) || actor.IsDestroyed ||
                    !(actor.RoleBase is IVoiceRole))
                {
                    // A speaker may first appear in the next snapshot.
                    while (s.Packets.Count > 0 && s.Packets.Peek().Time < time - 250) s.Packets.Dequeue();
                    continue;
                }
                var hub = actor.ReferenceHub;
                if (speed == 1 && !reverse)
                {
                    while (s.Packets.Count > 0 && s.Packets.Peek().Time <= time)
                    {
                        var p = s.Packets.Dequeue();
                        Send(hub, p.Channel, s.Data, s.Normal(p));
                    }
                }
                else
                {
                    try { s.Resample(time, speed, end, this, hub); }
                    catch (OpusException e) { s.ResetCodec(); Logger.Warn(e.Message); }
                }
            }
            foreach (uint id in expired) streams.Remove(id);
        }

        void Send(ReferenceHub speaker, VoiceChatChannel channel, byte[] data, int length)
        {
            if (length <= 0 || length > data.Length || VoiceChatMutes.IsMuted(speaker, false)) return;
            SetChannel(((IVoiceRole)speaker.roleManager.CurrentRole).VoiceModule, channel);
            var msg = new VoiceMessage(speaker, channel, data, length, false);
            Director.Voice?.Append(msg);
            Messages++;
            foreach (var listener in ReferenceHub.AllHubs)
            {
                var conn = listener.connectionToClient;
                if (listener.IsDummy || conn == null || conn.connectionId <= 0 || !conn.isReady ||
                    !conn.isAuthenticated) continue;
                if (Deliver(listener, conn, msg)) Deliveries++;
            }
        }

        static bool Deliver(ReferenceHub listener, NetworkConnectionToClient conn, VoiceMessage msg)
        {
            // Keep vanilla routing when available. For filming, still deliver
            // recorded speech when the viewer has no current receive channel.
            if (listener.roleManager.CurrentRole is IVoiceRole role)
            {
                var routed = role.VoiceModule.ValidateReceive(msg.Speaker, msg.Channel);
                if (routed != VoiceChatChannel.None) msg.Channel = routed;
            }
            var ev = new PlayerReceivingVoiceMessageEventArgs(listener, ref msg);
            PlayerEvents.OnReceivingVoiceMessage(ev);
            if (!ev.IsAllowed || ev.Message.Channel == VoiceChatChannel.None) return false;
            conn.Send(ev.Message);
            return true;
        }

        public void Dispose()
        {
            foreach (var stream in streams.Values) stream.Dispose();
            streams.Clear();
        }
    }
}
