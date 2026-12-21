using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;
using Godot;
using ReplaySystem;

namespace ReplayReviewer;

internal sealed record Actor(uint Id, sbyte Role = -1)
{
    static readonly string[] Roles = "SCP173 ClassD Spectator SCP106 NtfSpecialist SCP049 Scientist SCP079 ChaosConscript SCP096 SCP0492 NtfSergeant NtfCaptain NtfPrivate Tutorial FacilityGuard SCP939 CustomRole ChaosRifleman ChaosMarauder ChaosRepressor Overwatch Filmmaker SCP3114 Destroyed Flamingo AlphaFlamingo ZombieFlamingo NtfFlamingo ChaosFlamingo SCP953 DrivableChaosCar".Split();
    public string Title => Role >= 0 && Role < Roles.Length ? Roles[Role] : "未知角色";
    public Vector3? Pos;
    public float Yaw, Pitch;
    public byte Waypoint;
    public float? Health, Maximum;
    public float Shield, Ahp;
    public bool Died;
    public float MaxAhp, Stamina;
    public uint? RoleSet;
    public byte? AdminFlags;
    public byte Wearables;
    public Vector3 Scale;
    public string Effects;
    public string Name = "", Held = "";
    public BagItem[] Bag = [];
    public string Label => $"{DisplayId(Id)}  {Title}  {Name}";
    public static string DisplayId(uint id) => id >= 0x80000000 ? $"PID {id & 0x7fffffff}" : $"#{id}";
    public Vector2 Point => new(Pos.Value.X, -Pos.Value.Z);
    public string Description => Label + (Pos is Vector3 p ?
        $"\nXYZ  {p.X:0.0}   {p.Y:0.0}   {p.Z:0.0}\n朝向 {Yaw:0}°    俯仰 {Pitch:0}°" : "\n无坐标") +
        (Waypoint > 0 ? $"   WP {Waypoint}" : "") +
        (Health.HasValue ? $"\nHP {Health:0.#}/{Maximum:0.#}   护盾 {Shield:0.#}   AHP {Ahp:0.#}" : "") +
        (Died ? "   死亡" : "") + (Held == "" ? "" : "\n手持  " + Held) +
        (Bag.Length == 0 ? "" : "\n背包  " + string.Join(" · ", Bag.Select(i => i.Name)));
}

internal readonly record struct BagItem(ushort Serial, int Type, bool Held, int Status = -1)
{
    public string Name => $"{TakePreview.Item(Type)} #{Serial}";
    public static string Range(int level) => level switch { -1 => "关闭", 0 => "短距", 1 => "长距", _ => $"档位 {level}" };
    public string State => Status < 0 ? "" : Type switch
    {
        12 => $"电量 {Status & 255}%   {Range((Status >> 8) - 1)}",
        15 or 54 => (Status & 1) != 0 ? "已点亮" : "未点亮",
        55 => $"护目镜状态 {Status >> 8}" + ((Status & 1) != 0 ? "   使用中" : ""),
        _ => (Status & 1) != 0 ? "使用中" : ""
    };
}

internal sealed record PickupInfo(ushort Serial, int Type, float Weight, int Amount, int Radio, float Battery)
{
    public string State => $"重量 {Weight:0.###}" +
        (Amount > 0 || Amount == 0 && Type is 19 or 22 or 27 or 28 or 29 ? $"   数量 {Amount}" : "") +
        (Radio < 0 ? "" : $"\n电量 {Battery:P0}   {((Radio & 128) == 0 ? "关闭" : BagItem.Range(Radio & 127))}");
}

internal enum Kind { Door, Toy, Pickup, Fixture, Lift, Projectile }
internal sealed record MapObject(uint Id, string Name, Kind Kind, Vector3 Pos, Quaternion Rotation,
    Vector3 Scale, bool Open = false, ushort Locks = 0, bool Broken = false, uint Parent = 0,
    int Shape = -1, Color? Material = null, int PrimitiveFlags = -1, string ToyText = null, PickupInfo Pickup = null)
{
    static readonly string[] Shapes = "Sphere Capsule Cylinder Cube Plane Quad Cone Triangle TriangleSolid Triangle90 Triangle90Solid".Split();
    public string ShapeName => Shape >= 0 && Shape < Shapes.Length ? Shapes[Shape] : Name;
    public bool Hidden => PrimitiveFlags >= 0 && (PrimitiveFlags & 2) == 0;
    public string ToyDetails => $"#{Id}  {Name}   " + (Parent == 0 ? "根节点" : $"父级 #{Parent}") +
        (Shape < 0 ? "" : $"\n{ShapeName}   {(Hidden ? "隐藏" : "可见")}   {((PrimitiveFlags & 1) != 0 ? "有碰撞" : "无碰撞")}") +
        (Material is Color c ? $"\nRGBA  {c.R:0.##}  {c.G:0.##}  {c.B:0.##}  {c.A:0.##}" : "") +
        (ToyText == null ? "" : "\n文本  " + ToyText);
}
internal sealed class Snapshot
{
    public Dictionary<uint, Actor> Actors = new();
    public ImmutableDictionary<uint, MapObject> World = ImmutableDictionary<uint, MapObject>.Empty;
    public ImmutableDictionary<uint, MapObject> Ground = ImmutableDictionary<uint, MapObject>.Empty;
    public ImmutableSortedDictionary<uint, SyncEntity> Sync;
    public bool PartialSync;
    public int Doors, Open;

    // World snapshots use local transforms. Resolve a toy's moving parent at display
    // time, including when only the parent changed since the last keyframe.
    public MapObject Resolve(MapObject obj)
    {
        if (obj.Parent == 0) return obj;
        uint parent = obj.Parent;
        var transform = Local(obj);
        for (int depth = 0; parent != 0 && depth < 64; depth++)
        {
            if (!World.TryGetValue(parent, out var p) || p.Id == obj.Id) return null;
            transform = Local(p) * transform;
            parent = p.Parent;
        }
        if (parent != 0 || !transform.IsFinite() || Math.Abs(transform.Basis.Determinant()) < 1e-9) return null;
        return obj with { Pos = transform.Origin, Scale = transform.Basis.Scale,
            Rotation = transform.Basis.GetRotationQuaternion() };
    }

    static Transform3D Local(MapObject obj) => new(new Basis(obj.Rotation.IsNormalized() ?
        obj.Rotation : Quaternion.Identity) * Basis.FromScale(obj.Scale), obj.Pos);
}

internal enum Mark { Item, Shot, Damage, World, Role, Hit }
internal sealed record ReviewEvent(double Ms, int Index, Mark Kind, string Text, uint Actor = 0,
    Vector2? From = null, Vector2? To = null, byte Waypoint = 0, Shot Shot = null, float? Height = null);
internal record VoicePacket(int Ms, byte Channel, byte[] Bytes);

// Mirror's non-null length prefixes include one extra byte. Each subreader is bounded
// to its own track so corrupt sizes cannot consume data from the next one.
internal sealed class Wire : BinaryReader
{
    public Wire(byte[] data) : base(new MemoryStream(data, false)) { }
    public int Left => (int)(BaseStream.Length - BaseStream.Position);
    public void Skip(int n)
    {
        if (n < 0 || n > Left) throw new EndOfStreamException();
        BaseStream.Position += n;
    }
    public byte[] Bytes(int n)
    {
        if (n < 0 || n > Left) throw new EndOfStreamException();
        return ReadBytes(n);
    }
    public int Size() => checked((int)Math.Max(1u, ReadUInt32()) - 1);
    public Wire Block() => new(Bytes(Size()));
    public void SkipBlock() => Skip(Size());
    public string Text() => Encoding.UTF8.GetString(Bytes(Math.Max(0, ReadUInt16() - 1))).ReplaceLineEndings(" ");
    public float Float()
    {
        float x = ReadSingle();
        return Math.Abs(x) < 1e8f ? x : throw new InvalidDataException("无效数值");
    }
    public Vector3 Vec() => new(Float(), Float(), Float());
    public Quaternion Rot() => new(Float(), Float(), Float(), Float());
    public uint PlayerId()
    {
        uint id = 0;
        byte b;
        do { b = ReadByte(); id += b; } while (b == 255);
        return id;
    }
    public (byte Waypoint, Vector3 Pos) Relative()
    {
        byte wp = ReadByte();
        return (wp, wp == 0 ? Vector3.Zero : new Vector3(ReadInt16(), ReadInt16(), ReadInt16()) / 256);
    }
}

internal sealed class Recording
{
    internal readonly record struct Message(double Ms, bool Incoming, int Session, uint NetId,
        int Connection, int Channel, ushort Id, string Type, int Size);

    public readonly List<Message> Messages = new();
    public readonly List<ReviewEvent> Events = new();
    public readonly List<ReviewEvent> Shots = new();
    public readonly Dictionary<ulong, List<VoicePacket>> Voices = new();
    public const ulong SpeakerBase = 1UL << 32;
    public string SpeakerLabel(ulong key) => key >= SpeakerBase ? $"SpeakerToy  ControllerID {key - SpeakerBase}" :
        $"#{key}  {Names.GetValueOrDefault((uint)key)}";
    readonly Dictionary<byte, (int Session, int Ms)> listeners = new();

    public void SpeakerAudio(byte controller, VoicePacket packet)
    {
        ulong key = SpeakerBase + controller;
        if (!Voices.TryGetValue(key, out var packets)) Voices[key] = packets = new();
        packets.Add(packet);
    }

    void AudioMessage(Recorder.Entry e)
    {
        var data = e.Data;
        if (data.Length is < 6 or > 517 || BitConverter.ToUInt16(data, 3) != data.Length - 5) return;
        byte controller = data[2];
        int ms = (int)e.Time.TotalMilliseconds;
        // A broadcast creates a separate row for each listener. Keep one continuous stream.
        if (listeners.TryGetValue(controller, out var last) && last.Session != e.Session && ms - last.Ms < 50) return;
        listeners[controller] = (e.Session, ms);
        SpeakerAudio(controller, new(ms, (byte)e.Channel, data[5..]));
    }
    public readonly Dictionary<uint, string> Names = new();
    public readonly List<Snapshot> Frames = new();
    readonly List<double> times = new();
    readonly List<int> changes = new();
    public string Info { get; private set; }
    public int? Seed { get; private set; }
    public bool Paired { get; private set; }
    public string Companion { get; private set; }
    public readonly bool Network;
    public int Count => times.Count;
    public double Time(int i) => times[i];
    public double Duration => Math.Max(Count == 0 ? 0 : times[^1], Messages.Count == 0 ? 0 : Messages[^1].Ms);

    // A pair shares the same server stopwatch. Keep the original message precision
    // and order, without introducing extra simulation frames or duplicate events.
    public static Recording Open(string path, string second = null, bool autoPair = true)
    {
        bool npr = Path.GetExtension(path).Equals(".npr", StringComparison.OrdinalIgnoreCase);
        string extension = npr ? ".take" : ".npr";
        string other = second ?? Path.ChangeExtension(path, extension);
        if (second == null && (!autoPair || !File.Exists(other))) return new(path);
        if (!Path.GetExtension(other).Equals(extension, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择一份 .take 和一份 .npr");

        var take = npr ? other : path;
        var packets = npr ? path : other;
        Recording result = null;
        try
        {
            result = new Recording(take);
            using var reader = new Recorder.Player(packets);
            // Fill controllers missing from the action track. Never double the same stream.
            var missing = new Recording();
            var hubs = result.Count > 0 && result.At(0).PartialSync ? new HubPackets() : null;
            reader.ReadUntil(TimeSpan.MaxValue, e =>
            {
                result.MessageRow(e);
                hubs?.Observe(result, e);
                if (IsAudio(e) && e.Data.Length >= 6 && !result.Voices.ContainsKey(SpeakerBase + e.Data[2]))
                    missing.AudioMessage(e);
            }, copy: false);
            foreach (var pair in missing.Voices) result.Voices.Add(pair.Key, pair.Value);
            hubs?.Commit();
            result.Paired = true;
            result.Companion = other;
            result.Info += $"    +    NPR{reader.Version}   {result.Messages.Count:N0} 条消息";
            if (reader.Recovered) result.Info += "（尾部恢复）";
            return result;
        }
        catch (Exception ex) when (second == null && ex is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
        {
            if (npr || result == null) result = new Recording(path);
            else result.Messages.Clear();
            result.Info += "    ·    配对文件不可读，已单独打开";
            return result;
        }
    }

    Recording() { }

    static bool IsAudio(Recorder.Entry e) => !e.Incoming && (e.MessageType == "AudioMessage" ||
        e.MessageType?.EndsWith(".AudioMessage", StringComparison.Ordinal) == true);

    void MessageRow(Recorder.Entry e)
    {
        if (Network && IsAudio(e))
            AudioMessage(e);
        Messages.Add(new(e.Time.TotalMilliseconds, e.Incoming, e.Session, e.NetId,
            e.ConnectionId, e.Channel, e.MessageId, e.MessageType, e.Data.Length));
        if (!e.Incoming && e.MessageType?.EndsWith("+SeedMessage") == true && e.Data.Length == 6)
        {
            int seed = BitConverter.ToInt32(e.Data, 2);
            if (seed > 0 && Network) Seed = seed;
            if (seed > 0 && !Network && seed != Seed) throw new InvalidDataException("录像地图种子不一致");
        }
    }

    public int MessageAt(double ms)
    {
        int lo = 0, hi = Messages.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Messages[mid].Ms <= ms) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    public Recording(string path)
    {
        bool recovered;
        Network = Path.GetExtension(path).Equals(".npr", StringComparison.OrdinalIgnoreCase);
        if (Network)
        {
            using var reader = new Recorder.Player(path);
            var decoder = new NetworkPreview(this);
            reader.ReadUntil(TimeSpan.MaxValue, e =>
            {
                MessageRow(e);
                times.Add(e.Time.TotalMilliseconds);
                if (decoder.Apply(e) || Frames.Count == 0)
                {
                    changes.Add(Count - 1);
                    Frames.Add(decoder.Frame());
                }
            }, copy: false);
            Info = $"NPR{reader.Version}    {Count:N0} 条消息    ·    WP 局部坐标    ·    {decoder.Invalid} 条格式异常";
            recovered = reader.Recovered;
        }
        else
        {
            using var take = new Take(path);
            Seed = take.Seed;
            var decoder = new TakePreview(this);
            for (int i = 0; i < take.FrameCount; i++)
            {
                times.Add(take.TimeAt(i));
                try { Frames.Add(decoder.Read(take.Read(i), i)); }
                catch (Exception ex) { throw new InvalidDataException($"第 {i + 1} 帧 · {ex.Message}", ex); }
            }
            Info = $"种子 {take.Seed}    ·    布局 {take.Layout:X8}    ·    {Count:N0} 帧";
            if (take.Region != null) Info += "    ·    区域 " + string.Join(" ", take.Region);
            recovered = take.Recovered;
        }
        if (recovered) Info += "   ·   已忽略损坏的尾部";
        Shots.AddRange(Events.FindAll(e => e.Kind == Mark.Shot && e.Shot != null));
        foreach (var key in Voices.Keys.ToArray()) Voices[key] = Voices[key].OrderBy(p => p.Ms).ToList();
    }

    public static int LastAt(List<ReviewEvent> events, int index)
    {
        int lo = 0, hi = events.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (events[mid].Index <= index) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }

    public Snapshot At(int i)
    {
        if (!Network) return Frames[i];
        int p = changes.BinarySearch(i);
        return Frames[p < 0 ? ~p - 1 : p];
    }

    public int Find(double ms)
    {
        int lo = 0, hi = Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (Time(mid) <= ms) lo = mid + 1;
            else hi = mid;
        }
        return Math.Max(0, lo - 1);
    }
}
