using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using Godot;
using ReplaySystem;

namespace ReplayReviewer;

// Read Mirror payloads directly. Never dispatch messages or load game assemblies.
// FPC uses recyclable player IDs. Only a ReferenceHub spawn binds one to a netId.
internal sealed class NetworkPreview(Recording source)
{
    readonly SyncPreview sync = new();
    readonly Dictionary<uint, Actor> actors = new();
    readonly Dictionary<uint, uint> ids = new();
    readonly Dictionary<ushort, uint> owners = new();
    ImmutableDictionary<uint, MapObject> world = ImmutableDictionary<uint, MapObject>.Empty;
    const uint PlayerPrefab = 0xe37690c0;
    int index;
    bool changed;
    double Ms => source.Time(index);
    public int Invalid { get; private set; }
    public Snapshot Frame()
    {
        var frame = new Snapshot { Actors = new(actors), World = world };
        foreach (var obj in world.Values)
            if (obj.Kind == Kind.Door) { frame.Doors++; if (obj.Open) frame.Open++; }
        sync.Partial(frame);
        return frame;
    }

    void Add(Mark kind, string text, uint id = 0, Vector2? start = null, Vector2? end = null, byte wp = 0) =>
        source.Events.Add(new(Ms, index, kind, text, id, start, end, wp));

    Actor Get(uint id) => actors.GetValueOrDefault(id) ?? new Actor(id);
    void Set(Actor a)
    {
        if (a.Id == 0 || a == actors.GetValueOrDefault(a.Id)) return;
        if (a.Id < 0x80000000)
        {
            sync.Note(index, a.Id, "ReferenceHub", "netId", "UInt32", a.Id.ToString(), source: "NPR");
            if (a.Role != -1) sync.Note(index, a.Id, "PlayerRoleManager", "CurrentRole.RoleTypeId", "RoleTypeId", a.Title, source: "NPR");
            if (a.Health is float hp) sync.Note(index, a.Id, "PlayerStats", "Health", "Single", hp.ToString("R"), source: "NPR");
            if (a.Maximum is float max) sync.Note(index, a.Id, "PlayerStats", "MaxHealth", "Single", max.ToString("R"), source: "NPR");
        }
        actors[a.Id] = a;
        changed = true;
    }
    uint Resolve(uint pid) => ids.GetValueOrDefault(pid, pid | 0x80000000);

    public bool Apply(Recorder.Entry e)
    {
        index = source.Count - 1;
        changed = false;
        string type = e.MessageType ?? (e.MessageId == 11846 ? "FpcPositionMessage" : "");
        type = type[(type.LastIndexOf('.') + 1)..];
        using var r = new Wire(e.Data);
        r.Skip(2);
        try
        {
            if (e.Incoming)
            {
                if (e.NetId == 0) return false;
                if (type == "FpcFromClientMessage") Move(r, e.NetId);
                if (type == "AutosyncMessage" && r.Left >= 4) owners[r.ReadUInt16()] = e.NetId;
                if (type == "StatusMessage") Use(r, e.NetId, true);
                if (type.EndsWith("ThrowableItemRequestMessage"))
                    Add(Mark.Item, $"投掷请求 #{r.ReadUInt16()} · {r.ReadByte()}", e.NetId);
                return changed;
            }
            switch (type)
            {
                case "FpcPositionMessage":
                    for (int n = r.ReadUInt16(); n > 0; n--) Move(r, Resolve(r.PlayerId()));
                    break;
                case "FpcPositionOverrideMessage":
                    var rel = r.Relative();
                    Set(Get(e.NetId) with { Pos = rel.Pos, Waypoint = rel.Waypoint });
                    break;
                case "SpawnMessage": Spawn(r); break;
                case "EntityStateMessage":
                    uint net = r.ReadUInt32();
                    if (actors.ContainsKey(net) || world.ContainsKey(net)) Components(r.Block(), net, false);
                    break;
                case "ObjectDestroyMessage":
                    uint dead = r.ReadUInt32();
                    changed = actors.Remove(dead) || world.ContainsKey(dead);
                    world = world.Remove(dead);
                    sync.Remove(dead);
                    foreach (var pair in ids) if (pair.Value == dead) ids.Remove(pair.Key);
                    break;
                case "RoleSyncInfo":
                    uint id = r.ReadUInt32();
                    sbyte role = r.ReadSByte();
                    var a = Get(id);
                    if (role != a.Role)
                    {
                        a = a with { Role = role, Health = null, Maximum = null, Pos = null };
                        Add(Mark.Role, a.Title, id);
                        Set(a);
                    }
                    break;
                case "SyncedStatMessages+StatMessage":
                    var target = Get(r.ReadUInt32());
                    if (r.ReadByte() != 0) break;
                    bool max = r.ReadByte() != 0;
                    int value = r.ReadUInt16();
                    if (!max && target.Health - value is float loss && loss > 0)
                        Add(Mark.Damage, $"HP −{loss:0}", target.Id, end: target.Pos == null ? null : target.Point, wp: target.Waypoint);
                    Set(max ? target with { Maximum = value } : target with { Health = value });
                    break;
                case "StatusMessage": Use(r, 0, false); break;
                case "ItemCooldownMessage": Add(Mark.Item, $"冷却 #{r.ReadUInt16()}  {Math.Max(0, r.Float()):0.0}s", e.NetId); break;
                case "AutosyncMessage": Weapon(r); break;
                case "Hitmarker+HitmarkerMessage": Add(Mark.Hit, "命中反馈", e.NetId); break;
            }
        }
        catch (Exception ex) when (ex is EndOfStreamException or InvalidDataException or OverflowException)
        {
            Invalid++; // Keep the raw message row even when the payload is incomplete.
        }
        return changed;
    }

    void Move(Wire r, uint id)
    {
        byte flags = r.ReadByte();
        var a = Get(id);
        if ((flags & 64) != 0)
        {
            var p = r.Relative();
            a = a with { Pos = p.Waypoint == 0 ? null : p.Pos, Waypoint = p.Waypoint };
        }
        if ((flags & 32) != 0)
            a = a with { Yaw = r.ReadUInt16() * (360f / 65535), Pitch = r.ReadUInt16() * (176f / 65535) - 88 };
        Set(a);
    }

    internal static ulong Mask(Wire r)
    {
        int b = r.ReadByte();
        if (b <= 240) return (ulong)b;
        if (b <= 248) return (ulong)(240 + ((b - 241) << 8) + r.ReadByte());
        if (b == 249) return (ulong)(2288 + (r.ReadByte() << 8) + r.ReadByte());
        ulong result = 0;
        for (int j = 0; j < b - 247; j++) result |= (ulong)r.ReadByte() << (8 * j);
        return result;
    }

    void Spawn(Wire r)
    {
        uint id = r.ReadUInt32();
        r.Skip(10);
        uint asset = r.ReadUInt32();
        Vector3 pos = r.Vec();
        var rotation = r.Rot();
        var scale = r.Vec();
        using var body = r.Block();
        if (asset == PlayerPrefab) Set(Get(id));
        else
        {
            // SCPSL 15 procedural door prefab IDs. Unknown prefabs remain unclassified.
            bool door = asset is 3038351124 or 1883254029 or 2295511789 or 2176035362;
            world = world.SetItem(id, new(id, $"Asset {asset}", door ? Kind.Door : Kind.Fixture, pos, rotation, scale));
            changed = true;
            if (!door) return;
        }
        Components(body, id, true);
    }

    void Components(Wire r, uint id, bool initial)
    {
        if (r.Left == 0) return;
        ulong mask = Mask(r);
        for (int slot = 0; mask != 0; slot++, mask >>= 1)
        {
            if ((mask & 1) == 0) continue;
            int length = r.ReadByte();
            if (!world.ContainsKey(id) && slot is not (3 or 16 or 19))
            {
                foreach (var v in HubPackets.Read(r, slot, initial, length))
                    sync.Note(index, id, v.Component, v.Name, v.Type, v.Text, slot, source: "NPR");
                continue;
            }
            using var p = new Wire(r.Bytes(length));
            if (world.TryGetValue(id, out var door))
            {
                if (door.Kind != Kind.Door || slot != 0) continue;
                if (!initial) p.Skip(8);
                ulong dirty = initial ? 3 : p.ReadUInt64();
                bool open = (dirty & 1) != 0 ? p.ReadBoolean() : door.Open;
                ushort locks = (dirty & 2) != 0 ? p.ReadUInt16() : door.Locks;
                if ((dirty & 1) != 0) sync.Note(index, id, "DoorVariant", "TargetState", "Boolean", open.ToString(), slot);
                if ((dirty & 2) != 0) sync.Note(index, id, "DoorVariant", "ActiveLocks", "UInt16", locks.ToString(), slot);
                if (door.Open != open || locks != door.Locks)
                {
                    world = world.SetItem(id, door with { Open = open, Locks = locks });
                    changed = true;
                    Add(Mark.World, $"门 #{id} {(open ? "打开" : "关闭")} 锁 {locks}");
                }
                continue;
            }
            var a = Get(id);
            if (slot == 3 && initial && p.Left >= 12)
            {
                p.Skip(4);
                p.Text();
                p.Skip(4);
                string nick = p.Text(), display = p.Text();
                sync.Note(index, id, "NicknameSync", "_myNickSync", "String", nick, slot);
                sync.Note(index, id, "NicknameSync", "_displayName", "String", display, slot);
                Set(a with { Name = display == "" ? nick : display });
            }
            if (slot is not (16 or 19) || p.Left == 0) continue;
            if (!initial)
            {
                p.Skip(8);
                if ((p.ReadUInt64() & 1) == 0) continue;
            }
            if (slot == 16)
            {
                uint pid = p.PlayerId();
                if (actors.Remove(pid | 0x80000000, out var old))
                    Set(a with { Pos = old.Pos, Waypoint = old.Waypoint, Yaw = old.Yaw, Pitch = old.Pitch });
                ids[pid] = id;
                sync.Note(index, id, "ReferenceHub", "_playerId", "RecyclablePlayerId", pid.ToString(), slot);
            }
            else
            {
                int type = p.ReadInt32();
                ushort serial = p.ReadUInt16();
                if (serial != 0) owners[serial] = id;
                string held = type < 0 ? "" : $"{TakePreview.Item(type)} #{serial}";
                sync.Note(index, id, "Inventory", "CurItem", "ItemIdentifier", held == "" ? "None" : held, slot, new(2, serial));
                if (held == a.Held) continue;
                Add(Mark.Item, held == "" ? "收起" : "手持 " + held, id);
                Set(a with { Held = held, Bag = type < 0 ? [] : [new BagItem(serial, type, true)] });
            }
        }
    }

    void Use(Wire r, uint actor, bool request)
    {
        int action = r.ReadByte();
        ushort serial = r.ReadUInt16();
        if (request) owners[serial] = actor;
        Add(Mark.Item, $"ItemUse {(request ? "请求" : "")}{(action == 0 ? "开始" : "取消")} #{serial}", owners.GetValueOrDefault(serial));
    }

    void Weapon(Wire r)
    {
        ushort serial = r.ReadUInt16();
        int type = r.ReadByte(), size = r.ReadByte();
        if (serial == 0 || !TakePreview.Gun(type) || size < 2 || size != r.Left) return;
        r.ReadByte(); // module slot varies by firearm
        int op = r.ReadByte();
        uint owner = owners.GetValueOrDefault(serial);
        string gun = $"{TakePreview.Item(type)} #{serial}";
        if ((op == 1 && size is 16 or 17) || (op == 2 && size is 17 or 18))
        {
            if (op == 2) r.Skip(1);
            var end = r.Relative();
            var start = r.Relative();
            if (start.Waypoint == 0 || end.Waypoint == 0) return;
            bool local = start.Waypoint == end.Waypoint;
            Add(Mark.Shot, $"开枪 {gun}" + (local ? "" : " · 跨 WP"), owner,
                new(start.Pos.X, -start.Pos.Z), local ? new(end.Pos.X, -end.Pos.Z) : null, start.Waypoint);
        }
        else if (op == 3 && size >= 19)
        {
            uint target = Resolve(r.PlayerId());
            var hit = r.Relative();
            r.Relative();
            if (r.Left != 2 || hit.Waypoint == 0) return;
            Add(Mark.Hit, $"{gun} 命中 {Actor.DisplayId(target)} · 部位 {r.ReadByte()}", owner,
                end: new(hit.Pos.X, -hit.Pos.Z), wp: hit.Waypoint);
        }
    }
}
