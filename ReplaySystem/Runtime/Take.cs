using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading.Tasks;
using System.IO;
using System.IO.Compression;

namespace ReplaySystem
{
    // Each independently readable frame has a checksum and a trailing length.
    // An incomplete tail is ignored without changing the original file.
    public sealed class Take : IDisposable
    {
        const int LegacyMagic = 0x314B4154;
        const int Version2 = 0x324B4154;
        const int Magic = 0x334B4154;
        const int RegionalMagic = 0x344B4154;
        const int MultiRegionMagic = 0x354B4154;
        internal const int MaxRegions = 4096;
        /// <summary>Flat groups of min XYZ and max XYZ, or null for unrestricted recordings.</summary>
        public float[] Region { get; }
        // The first snapshot can include thousands of custom Toy fields.
        const int MaxFrame = 8 * 1024 * 1024;
        readonly FileStream stream;
        readonly BlockingCollection<(int Time, byte[] Data)> queue;
        readonly Task worker;
        int duration;
        bool closed;
        readonly BinaryReader reader;
        readonly List<long> offsets = new();
        readonly List<int> times = new();
        int lastFlush = -1000;
        public int Seed { get; }
        public bool Recovered { get; private set; }
        public uint Layout { get; }
        public int Duration => queue != null ? duration : times.Count == 0 ? 0 : times[times.Count - 1];
        public int FrameCount => times.Count;
        public int TimeAt(int index) => times[index];

        public Take(string path, int seed, uint layout = 0) : this(path, seed, layout, null) { }

        static float[] Validate(float[] bounds)
        {
            if (bounds.Length == 0 || bounds.Length % 6 != 0 || bounds.Length > 6 * MaxRegions)
                throw new InvalidDataException("Invalid region count");
            for (int i = 0; i < bounds.Length; i++)
                if (float.IsInfinity(bounds[i]) || float.IsNaN(bounds[i]) || i % 6 < 3 && bounds[i] >= bounds[i+3])
                    throw new InvalidDataException("Invalid region bounds");
            return bounds;
        }

        public Take(string path, int seed, uint layout, float[] region)
        {
            if (region != null) Region = Validate((float[])region.Clone());
            Seed = seed;
            Layout = layout;
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
            queue = new BlockingCollection<(int, byte[])>(128);
            worker = Task.Run(WriteFrames);
        }

        // Called on the Unity thread. Only the worker performs disk flushes.
        public void Append(int ms, ArraySegment<byte> frame)
        {
            if (closed || queue == null) throw new InvalidOperationException("Take is not writable");
            if (worker.IsFaulted) worker.GetAwaiter().GetResult();
            if (ms < duration || frame.Count < 1 || frame.Count > MaxFrame) throw new InvalidDataException();
            byte[] copy = new byte[frame.Count];
            Buffer.BlockCopy(frame.Array, frame.Offset, copy, 0, frame.Count);
            if (!queue.TryAdd((ms, copy))) throw new IOException("Take queue full");
            duration = ms;
        }

        void WriteFrames()
        {
            using var writer = new BinaryWriter(stream);
            writer.Write(Region == null ? Magic : Region.Length == 6 ? RegionalMagic : MultiRegionMagic);
            writer.Write(Seed);
            writer.Write(Layout);
            if (Region?.Length > 6) writer.Write(Region.Length / 6);
            if (Region != null) foreach (float coordinate in Region) writer.Write(coordinate);
            using var buffer = new MemoryStream();
            foreach (var item in queue.GetConsumingEnumerable())
            {
                writer.Write(item.Time);
                // Negative sizes include a four-byte decoded length. No frame depends on
                // the previous Deflate stream, so random seeks and tail recovery stay cheap.
                int stored = item.Data.Length;
                if (stored >= 128)
                {
                    buffer.SetLength(0);
                    using (var deflate = new DeflateStream(buffer, CompressionLevel.Fastest, true))
                        deflate.Write(item.Data, 0, stored);
                    if (buffer.Length + 4 < stored) stored = -(int)buffer.Length - 4;
                }
                writer.Write(stored);
                if (stored < 0)
                {
                    writer.Write(item.Data.Length);
                    writer.Write(buffer.GetBuffer(), 0, -stored - 4);
                }
                else writer.Write(item.Data);
                writer.Write(Hash(item.Time, new ArraySegment<byte>(item.Data)));
                writer.Write(stored);
                if (item.Time - lastFlush >= 1000)
                {
                    stream.Flush(true);
                    lastFlush = item.Time;
                }
            }
            stream.Flush(true);
        }

        static uint Hash(int ms, ArraySegment<byte> bytes)
        {
            uint value = 2166136261 ^ (uint)ms;
            for (int i = 0; i < bytes.Count; i++)
                value = unchecked((value ^ bytes.Array[bytes.Offset + i]) * 16777619);
            return value;
        }

        public Take(string path)
        {
            stream = File.OpenRead(path);
            reader = new BinaryReader(stream);
            try
            {
                int version = reader.ReadInt32();
                if (version != Magic && version != RegionalMagic && version != MultiRegionMagic && version != Version2 && version != LegacyMagic) throw new InvalidDataException("Unknown take");
                Seed = reader.ReadInt32();
                if (version != LegacyMagic) Layout = reader.ReadUInt32();
                if (version == RegionalMagic || version == MultiRegionMagic)
                {
                    int count = version == RegionalMagic ? 1 : reader.ReadInt32();
                    if (count < 1 || count > MaxRegions) throw new InvalidDataException("Invalid region count");
                    var coordinates = new float[count * 6];
                    for (int i = 0; i < coordinates.Length; i++) coordinates[i] = reader.ReadSingle();
                    Region = Validate(coordinates);
                }
                while (stream.Position < stream.Length)
                {
                    Recovered = true;
                    if (stream.Length - stream.Position < 16) break;
                    int ms = reader.ReadInt32(), stored = reader.ReadInt32();
                    int size = stored < -4 && (version == Magic || version == RegionalMagic || version == MultiRegionMagic) ? -stored : stored;
                    if (ms < Duration || size <= 0 || size > MaxFrame || stream.Length - stream.Position < size + 8) break;
                    long offset = stream.Position;
                    stream.Seek(size + 4, SeekOrigin.Current);
                    if (reader.ReadInt32() != stored) break;
                    offsets.Add(offset);
                    times.Add(ms);
                    Recovered = false;
                }
                while (times.Count != 0)
                {
                    try { Read(times.Count - 1); break; }
                    catch (InvalidDataException)
                    {
                        Recovered = true;
                        offsets.RemoveAt(times.Count - 1);
                        times.RemoveAt(times.Count - 1);
                    }
                }
                if (times.Count == 0) throw new InvalidDataException("No complete frames");
            }
            catch { Dispose(); throw; }
        }

        public int IndexAt(int ms)
        {
            int i = times.BinarySearch(ms);
            return i >= 0 ? i : Math.Max(0, ~i - 1);
        }

        public byte[] Read(int index)
        {
            stream.Position = offsets[index] - 4;
            int stored = reader.ReadInt32();
            byte[] bytes;
            if (stored < 0)
            {
                int length = reader.ReadInt32();
                if (length <= 0 || length > MaxFrame) throw new InvalidDataException("Invalid decoded frame length");
                bytes = new byte[length];
                using var input = new MemoryStream(reader.ReadBytes(-stored - 4), false);
                using var deflate = new DeflateStream(input, CompressionMode.Decompress);
                int offset = 0;
                while (offset < length)
                {
                    int n = deflate.Read(bytes, offset, length - offset);
                    if (n == 0) throw new InvalidDataException("Truncated frame");
                    offset += n;
                }
                if (deflate.ReadByte() != -1) throw new InvalidDataException("Excess frame data");
            }
            else bytes = reader.ReadBytes(stored);
            if (reader.ReadUInt32() != Hash(times[index], new ArraySegment<byte>(bytes)))
                throw new InvalidDataException("Damaged frame at " + times[index]);
            return bytes;
        }

        public void Dispose()
        {
            if (closed) return;
            closed = true;
            if (queue == null) { reader.Dispose(); return; }
            queue.CompleteAdding();
            try { worker.GetAwaiter().GetResult(); }
            finally { queue.Dispose(); }
        }
    }
}
