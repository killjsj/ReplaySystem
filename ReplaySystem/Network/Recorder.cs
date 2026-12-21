using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;

namespace ReplaySystem
{
    public sealed class Recorder : IDisposable
    {
        const int LegacyMagic = 0x3152504E;
        const int OutboundMagic = 0x3252504E;
        const int Magic = 0x3352504E;
        const int BlockSize = 256 * 1024;
        const int MaxSize = 1024 * 1024;
        readonly BlockingCollection<Packet> queue = new BlockingCollection<Packet>(8192);
        readonly Stopwatch clock;
        readonly Task worker;
        byte[] previous;
        int pending;
        bool stopped;

        readonly struct Packet
        {
            public readonly long Time;
            public readonly int Target, Channel, Session;
            public readonly uint NetId;
            public readonly bool Incoming;
            public readonly byte[] Data;
            public Packet(long time, int target, int channel, byte[] data, bool incoming, int session, uint netId)
            {
                Incoming = incoming;
                Session = session;
                NetId = netId;
                Time = time;
                Target = target;
                Channel = channel;
                Data = data;
            }
        }

        public Recorder(string path) : this(path, Stopwatch.StartNew(), new Dictionary<ushort,string>()) { }

        internal Recorder(string path, Stopwatch timeline, Dictionary<ushort,string> types)
        {
            clock = timeline;
            long utc = DateTime.UtcNow.Ticks - timeline.Elapsed.Ticks;
            var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            worker = Task.Run(() =>
            {
                using (file)
                using (var output = new BinaryWriter(file))
                using (var buffer = new MemoryStream())
                {
                    output.Write(Magic);
                    output.Write(utc);
                    output.Write(types.Count);
                    foreach (var type in types)
                    {
                        output.Write(type.Key);
                        output.Write(type.Value);
                    }
                    while (!queue.IsCompleted)
                    {
                        if (!queue.TryTake(out var packet, 500)) continue;
                        buffer.SetLength(0);
                        long start = Stopwatch.GetTimestamp();
                        using (var writer = new BinaryWriter(new GZipStream(buffer, CompressionLevel.Fastest, true)))
                        {
                            int bytes = 0;
                            do
                            {
                                writer.Write(packet.Time);
                                writer.Write(packet.Incoming);
                                writer.Write(packet.Session);
                                writer.Write(packet.NetId);
                                writer.Write(packet.Target);
                                writer.Write(packet.Channel);
                                writer.Write(packet.Data?.Length ?? 0);
                                bytes += 29;
                                if (packet.Data != null)
                                {
                                    writer.Write(packet.Data);
                                    bytes += packet.Data.Length;
                                    System.Threading.Interlocked.Add(ref pending, -packet.Data.Length);
                                }
                                int timeout = 500 - (int)((Stopwatch.GetTimestamp() - start) * 1000 / Stopwatch.Frequency);
                                if (bytes >= BlockSize || timeout <= 0 || !queue.TryTake(out packet, timeout)) break;
                            } while (true);
                            writer.Write(-1L);
                        }
                        int size = (int)buffer.Length;
                        output.Write(size);
                        output.Write(buffer.GetBuffer(), 0, size);
                        output.Write(size);
                        file.Flush(true);
                    }
                    output.Write(0);
                    file.Flush(true);
                }
            });
        }

        public void Record(int target, int channel, ArraySegment<byte> bytes) =>
            RecordPacket(target, channel, bytes, false, target, 0);

        public void RecordPacket(int connectionId, int channel, ArraySegment<byte> bytes, bool incoming, int session, uint netId)
        {
            lock (queue)
            {
                if (stopped) return;
                if (worker.IsFaulted) worker.GetAwaiter().GetResult();
                if (bytes.Count < 2 || bytes.Count > MaxSize) throw new InvalidDataException();
                // Zero length references the preceding payload, including across recipients.
                byte[] data = null;
                if (!Matches(bytes))
                {
                    if (System.Threading.Volatile.Read(ref pending) + bytes.Count > 32 * 1024 * 1024)
                        throw new IOException("Replay byte queue full");
                    data = new byte[bytes.Count];
                    Buffer.BlockCopy(bytes.Array, bytes.Offset, data, 0, data.Length);
                    System.Threading.Interlocked.Add(ref pending, data.Length);
                }
                if (!queue.TryAdd(new Packet(clock.Elapsed.Ticks, connectionId, channel, data, incoming, session, netId)))
                    throw new IOException("Replay packet queue full");
                if (data != null) previous = data;
            }
        }

        bool Matches(ArraySegment<byte> bytes)
        {
            if (previous?.Length != bytes.Count) return false;
            for (int i = 0; i < bytes.Count; i++)
                if (previous[i] != bytes.Array[bytes.Offset + i]) return false;
            return true;
        }

        public void Dispose()
        {
            lock (queue)
            {
                if (stopped) return;
                stopped = true;
                queue.CompleteAdding();
            }
            try { worker.GetAwaiter().GetResult(); }
            finally { queue.Dispose(); }
        }

        // File metadata, independent of Unity, Mirror and their object lifetimes.
        public sealed class Entry
        {
            public long Sequence { get; internal set; }
            public TimeSpan Time { get; internal set; }
            public int ConnectionId { get; internal set; }
            public int Session { get; internal set; }
            public uint NetId { get; internal set; }
            public bool Incoming { get; internal set; }
            public int Channel { get; internal set; }
            public ushort MessageId { get; internal set; }
            public string MessageType { get; internal set; }
            public byte[] Data { get; internal set; }
        }

        // Advance from a game loop with elapsed replay time. The callback owns its buffer.
        public sealed class Player : IDisposable
        {
            readonly BinaryReader file;
            BinaryReader reader;
            public bool Recovered { get; private set; }
            readonly int? filter;
            public DateTime? StartedUtc { get; }
            public int Version { get; }
            readonly Dictionary<ushort,string> types = new();
            public IReadOnlyDictionary<ushort,string> Types => types;
            long sequence;
            long next;
            byte[] data;
            public bool Finished => next == -1;

            public Player(string path, int? target = null)
            {
                filter = target;
                file = new BinaryReader(File.OpenRead(path));
                try
                {
                    int header = file.ReadInt32();
                    if (header == Magic)
                    {
                        Version = 3;
                        StartedUtc = new DateTime(file.ReadInt64(), DateTimeKind.Utc);
                        int count = file.ReadInt32();
                        if (count < 0 || count > 65536) throw new InvalidDataException("Invalid message catalog");
                        for (int i = 0; i < count; i++) types.Add(file.ReadUInt16(), file.ReadString());
                    }
                    else if (header == OutboundMagic) Version = 2;
                    else
                    {
                        Version = 1;
                        file.BaseStream.Position = 0;
                        reader = new BinaryReader(new GZipStream(file.BaseStream, CompressionMode.Decompress, true));
                        if (reader.ReadInt32() != LegacyMagic) throw new InvalidDataException("Unknown replay");
                    }
                    Advance();
                }
                catch { Dispose(); throw; }
            }

            bool NextBlock()
            {
                long remaining = file.BaseStream.Length - file.BaseStream.Position;
                if (remaining >= 4)
                {
                    int size = file.ReadInt32();
                    if (size == 0 && remaining == 4) return false;
                    if (size <= 0 || size > 2 * MaxSize) throw new InvalidDataException("Invalid block size");
                    if (remaining >= size + 8)
                    {
                        var bytes = file.ReadBytes(size);
                        if (file.ReadInt32() != size) throw new InvalidDataException("Invalid block trailer");
                        reader = new BinaryReader(new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress));
                        return true;
                    }
                }
                Recovered = true;
                return false;
            }

            void Advance()
            {
                while (reader != null || NextBlock())
                {
                    long time = reader.ReadInt64();
                    if (time != -1)
                    {
                        if (time < next) throw new InvalidDataException("Invalid timeline");
                        next = time;
                        return;
                    }
                    if (reader.BaseStream.ReadByte() != -1) throw new InvalidDataException();
                    reader.Dispose();
                    reader = null;
                }
                next = -1;
            }

            // Legacy consumers expect only server-to-client messages.
            public void Update(TimeSpan elapsed, Action<TimeSpan, int, int, byte[]> emit) =>
                ReadUntil(elapsed, e => emit(e.Time, e.ConnectionId, e.Channel, e.Data), outgoingOnly: true);

            public void ReadTimeline(TimeSpan elapsed, Action<Entry> emit) =>
                ReadUntil(elapsed, emit);

            // Bounded reads for script hosts that cannot stream callback results.
            public bool ReadBatch(TimeSpan elapsed, Action<Entry> emit, int limit)
            {
                if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
                ReadUntil(elapsed, emit, limit: limit);
                return !Finished && next <= elapsed.Ticks;
            }

            internal void ReadUntil(TimeSpan elapsed, Action<Entry> emit, bool outgoingOnly = false,
                bool copy = true, long limit = long.MaxValue)
            {
                while (!Finished && next <= elapsed.Ticks && limit-- > 0)
                {
                    var time = TimeSpan.FromTicks(next);
                    bool incoming = Version == 3 && reader.ReadBoolean();
                    int session = Version == 3 ? reader.ReadInt32() : 0;
                    uint netId = Version == 3 ? reader.ReadUInt32() : 0;
                    int target = reader.ReadInt32(), channel = reader.ReadInt32(), size = reader.ReadInt32();
                    if (size == 0 && data != null) { /* repeat */ }
                    else
                    {
                        if (size < 2 || size > MaxSize) throw new InvalidDataException("Invalid packet");
                        data = reader.ReadBytes(size);
                        if (data.Length != size) throw new EndOfStreamException();
                    }
                    Advance();
                    sequence++;
                    if (Version < 3) session = target;
                    ushort id = BitConverter.ToUInt16(data, 0);
                    if (outgoingOnly && incoming || filter.HasValue && filter != target) continue;
                    types.TryGetValue(id, out string name);
                    emit(new Entry
                    {
                        Sequence = sequence, Time = time, ConnectionId = target, Session = session, NetId = netId,
                        Incoming = incoming, Channel = channel, MessageId = id, MessageType = name, Data = copy ? (byte[])data.Clone() : data
                    });
                }
            }

            public void Dispose()
            {
                reader?.Dispose();
                file.Dispose();
            }
        }
    }
}
