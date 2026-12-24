using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Godot;

namespace ReplayReviewer;

internal sealed class TakePreview(Recording source)
{
    static readonly string[] Items = "KeycardJanitor KeycardScientist KeycardResearchCoordinator KeycardZoneManager KeycardGuard KeycardMTFPrivate KeycardContainmentEngineer KeycardMTFOperative KeycardMTFCaptain KeycardFacilityManager KeycardChaosInsurgency KeycardO5 Radio GunCOM15 Medkit Flashlight MicroHID SCP500 SCP207 Ammo12gauge GunE11SR GunCrossvec Ammo556x45 GunFSP9 GunLogicer GrenadeHE GrenadeFlash Ammo44cal Ammo762x39 Ammo9x19 GunCOM18 SCP018 SCP268 Adrenaline Painkillers Coin ArmorLight ArmorCombat ArmorHeavy GunRevolver GunAK GunShotgun SCP330 SCP2176 SCP244a SCP244b SCP1853 ParticleDisruptor GunCom45 SCP1576 Jailbird AntiSCP207 GunFRMG0 GunA7 Lantern SCP1344 Snowball Coal SpecialCoal SCP1507Tape DebugRagdollMover SurfaceAccessPass GunSCP127 KeycardCustomTaskForce KeycardCustomSite02 KeycardCustomManagement KeycardCustomMetalCase MarshmallowItem SCP1509 Scp021J".Split();
    public static string Item(int type) => type >= 0 && type < Items.Length ? Items[type] : $"物品 {type}";
    public static bool Gun(int type) => Item(type).StartsWith("Gun") || type == 47;
    static readonly string[] Use = ["开始使用", "取消使用", "完成使用"];
    static readonly string[] Throw = ["准备投掷", "轻投", "重投", "取消投掷", "检查"];
    static readonly string[] Contact = ["开门", "关门", "按下", "搜索", "拾取"];
    readonly Dictionary<ushort, (uint Owner, int Type)> owners = new();
    readonly HashSet<uint> damaged = new();
    readonly HashSet<ushort> traced = new();
    readonly Dictionary<uint, Shot> shots = new();
    ImmutableDictionary<uint, MapObject> world = ImmutableDictionary<uint, MapObject>.Empty;
    readonly SyncPreview sync = new();
    int index;
    Snapshot frame, previous;
    void Add(Mark mark, string text, uint id = 0, Vector2? from = null, Vector2? to = null) =>
        source.Events.Add(new(source.Time(index), index, mark, text, id, from, to,
            Height: frame.Actors.GetValueOrDefault(id)?.Pos?.Y));

    public Snapshot Read(byte[] data, int i)
    {
        index = i;
        previous = frame;
        frame = new Snapshot();
        damaged.Clear();
        traced.Clear();
        using var r = new Wire(data);
        int count = r.ReadUInt16();
        for (int j = 0; j < count; j++)
        {
            var a = new Actor(r.ReadUInt32(), r.ReadSByte());
            Vector3 pos = r.Vec();
            a.Yaw = r.Float();
            a.Pitch = r.Float();
            byte flags = r.ReadByte();
            r.Skip(1);
            if (pos != Vector3.Zero || a.Role is not (2 or 7 or 21 or 22 or 31 or -1) ||
                (a.Role is 7 or 31 && flags != 0)) a.Pos = pos;
            frame.Actors.Add(a.Id, a);
        }
        frame.Doors = r.ReadInt32();
        if (frame.Doors < 0 || frame.Doors > r.Left * 8) throw new InvalidDataException("门数量异常");
        for (int j = 0; j < frame.Doors; j += 8)
            frame.Open += System.Numerics.BitOperations.PopCount((uint)r.ReadByte());
        if (r.Left > 0) Tracks(r);
        else sync.LegacyInventory(index, frame, previous);
        sync.AttachPlayers(index, frame, previous);
        foreach (var a in frame.Actors.Values)
        {
            if (a.Name != "") source.Names[a.Id] = a.Name;
            var before = previous?.Actors.GetValueOrDefault(a.Id);
            if ((a.Died && before?.Died != true) || (a.Role == 2 && before?.Role is not (null or 2)))
                Add(Mark.Role, a.Died ? "死亡" : "进入观察", a.Id);
            else if (before?.Role != a.Role) Add(Mark.Role, a.Title, a.Id);
            if (before == null) continue;
            if (a.Held != before.Held) Add(Mark.Item, a.Held == "" ? "收起 " + before.Held : "手持 " + a.Held, a.Id);
            if (a.Role == before.Role && !damaged.Contains(a.Id) && before.Health - a.Health is float lost && lost > .01f)
                Add(Mark.Damage, $"HP −{lost:0.#}", a.Id, to: a.Pos.HasValue ? a.Point : null);
        }
        return frame;
    }

    bool partialSync;
    void Tracks(Wire r)
    {
        long offset = r.BaseStream.Position;
        uint tag = r.ReadUInt32();
        int v = tag == 0x434d5449 ? 12 : tag == 0x424d5449 ? 11 : tag == 0x414d5449 ? 10 : (int)(tag >> 24) - '0';
        if ((tag & 0xffffff) != 0x4d5449 || v is < 1 or > 12) throw new InvalidDataException("未知物品轨");
        Wire actions = null, contacts = null, interactions = null;
        partialSync = v < 11;
        if (v >= 4) World(r.Block());
        if (v >= 5)
        {
            r.Skip(8);
            Players(r.Block(), v);
            r.SkipBlock();
            actions = r.Block();
            if (v >= 9) contacts = r.Block();
            if (v >= 10) Damage(r.Block());
            if (v >= 6) interactions = r.Block();
            if (v >= 7) { r.SkipBlock(); r.SkipBlock(); }
        }
        r.SkipBlock(); // public RPC track
        if (v >= 3) Voice(r.Block());
        if (v >= 11)
        {
            using var variables = r.Block();
            sync.Read(variables, frame, index);
        }
        if (v >= 12) r.SkipBlock(); // SCP-018 prediction buffer, poses remain on the world track
        Inventory(r, v);
        if (partialSync) sync.LegacyInventory(index, frame, previous);
        if (r.ReadInt32() != offset || r.Left != 0) throw new InvalidDataException("物品轨长度异常");
        if (actions != null) Actions(actions);
        if (contacts != null) Contacts(contacts);
        if (interactions != null) Interactions(interactions);
    }

    void Players(Wire r, int v)
    {
        while (r.Left > 0)
        {
            uint id = r.ReadUInt32();
            string name = r.Text();
            bool died = r.ReadBoolean();
            uint? roleSet = v >= 9 ? r.ReadUInt32() : null;
            byte? admin = v >= 7 ? r.ReadByte() : null;
            float hp = r.Float(), max = r.Float(), shield = r.Float(), ahp = r.Float();
            float maxAhp = r.Float(), stamina = r.Float();
            Vector3 scale = r.Vec();
            byte wearables = r.ReadByte();
            int count = r.ReadUInt16();
            var effects = new List<string>();
            for (int slot; (slot = r.ReadUInt16()) != ushort.MaxValue;)
            {
                if (slot >= count) throw new InvalidDataException("状态效果索引异常");
                effects.Add($"[{slot}]={r.ReadByte()}");
            }
            if (!frame.Actors.TryGetValue(id, out var a)) continue;
            a.RoleSet = roleSet;
            a.AdminFlags = admin;
            a.MaxAhp = maxAhp;
            a.Stamina = stamina;
            a.Wearables = wearables;
            a.Scale = scale;
            if (partialSync) a.Effects = $"Count={count} · " + (effects.Count == 0 ? "全部为 0" : string.Join(", ", effects) + " · 其余为 0");
            (a.Name, a.Died, a.Health, a.Maximum, a.Shield, a.Ahp) = (name, died, hp, max, shield, ahp);
        }
    }

    void Inventory(Wire r, int v)
    {
        for (int n = r.ReadUInt16(); n > 0; n--)
        {
            uint owner = r.ReadUInt32();
            ushort held = r.ReadUInt16();
            var items = new BagItem[r.ReadUInt16()];
            var a = frame.Actors.GetValueOrDefault(owner);
            for (int j = 0; j < items.Length; j++)
            {
                ushort serial = r.ReadUInt16();
                int type = r.ReadInt32(), status = v >= 2 ? r.ReadUInt16() : -1;
                owners[serial] = (owner, type);
                items[j] = new(serial, type, serial == held, status);
                if (a != null && serial == held) a.Held = items[j].Name;
            }
            if (a != null) a.Bag = items;
        }
        int key = r.ReadInt32();
        if (key < 0 || key > index || index - key >= 100) throw new InvalidDataException("物品基准帧异常");
        var ground = key == index ? frame.Ground : source.Frames[key].Ground;
        for (int n = r.ReadUInt16(); n > 0; n--)
        {
            uint id = r.ReadUInt32();
            ushort serial = r.ReadUInt16();
            int type = r.ReadInt32();
            var pos = r.Vec();
            var rotation = r.Rot();
            var scale = r.Vec();
            float weight = r.Float();
            int amount = v >= 2 ? r.ReadUInt16() : -1;
            int radio = v >= 2 && type == 12 ? r.ReadByte() : -1;
            var info = new PickupInfo(serial, type, weight, amount, radio, radio >= 0 ? r.Float() : 0);
            var obj = new MapObject(id, $"{Item(type)} #{serial}", Kind.Pickup, pos, rotation, scale, Pickup: info);
            ground = ground.SetItem(id, obj);
        }
        for (int n = r.ReadUInt16(); n > 0; n--) ground = ground.Remove(r.ReadUInt32());
        frame.Ground = ground;
    }

    void World(Wire r)
    {
        if (index % 64 == 0) world = world.Clear();
        var transient = new List<MapObject>();
        while (r.Left > 0)
        {
            int op = r.ReadByte();
            Vector3? absolute = (op & 128) != 0 ? r.Vec() : null;
            op &= 63; // 0x40 marks a toy that existed before entering the recording area.
            uint id = r.ReadUInt32();
            if (op == 0) { world = world.Remove(id); continue; }
            if (op > 3) throw new InvalidDataException("世界轨操作异常");
            string anchor = r.Text();
            r.Skip(16);
            var pos = r.Vec();
            var rot = r.Rot();
            var scale = r.Vec();
            string[] fields = anchor.Split('/');
            string name = fields.Length >= 6 ? string.Join("/", fields[2..^3]).Replace("(Clone)", "") : anchor;
            bool Is(string s) => name.Contains(s, StringComparison.OrdinalIgnoreCase);
            Kind kind = Is("door") || Is("gate") || Is("Floor") || Is("CargoElevator") ? Kind.Door :
                Is("Toy") || Is("Primitive") || Is("LightSource") || Is("Interactable") ? Kind.Toy :
                Is("lift/") ? Kind.Lift : anchor == "" ? Kind.Projectile : Kind.Fixture;
            // Static map anchors carry world coordinates, transforms may be parent-local.
            if (fields.Length >= 6 && kind is Kind.Fixture or Kind.Door &&
                int.TryParse(fields[^3], out int x) && int.TryParse(fields[^2], out int y) && int.TryParse(fields[^1], out int z))
                pos = new Vector3(x, y, z) / 100;
            bool open = false, broken = false, readDoor = false;
            ushort locks = 0;
            uint parent = 0;
            int shape = -1, primitiveFlags = -1;
            string toyText = null;
            Color? material = null;
            for (int n = r.ReadByte(); n > 0; n--)
            {
                int flags = r.ReadByte();
                int slot = flags & 31;
                void Note(string component, string field, string type, object value, SyncLink link = default)
                {
                    if (partialSync && op != 2) sync.Note(index, id, component, field, type, value.ToString(), slot, link);
                }
                if ((flags & 32) != 0) r.Skip(9);
                int parentOffset = r.ReadInt32();
                int size = r.Size();
                if (parentOffset >= 0)
                {
                    kind = Kind.Toy;
                    using var initial = new Wire(r.Bytes(size));
                    if (Is("Primitive") && parentOffset == 63)
                    {
                        initial.Skip(42);
                        shape = initial.ReadInt32();
                        material = new Color(initial.Float(), initial.Float(), initial.Float(), initial.Float());
                        primitiveFlags = initial.ReadByte();
                        Note("PrimitiveObjectToy", "PrimitiveType", "PrimitiveToyType", shape);
                        Note("PrimitiveObjectToy", "MaterialColor", "Color", material.Value);
                        Note("PrimitiveObjectToy", "PrimitiveFlags", "PrimitiveFlags", primitiveFlags);
                    }
                    else if (Is("TextToy") && parentOffset >= 60)
                    {
                        // Mirror SyncList<string>, changes, AdminToyBase, display size, format.
                        try
                        {
                            int count = initial.ReadInt32();
                            if (count is >= 0 and <= 256)
                            {
                                var args = new string[count];
                                for (int j = 0; j < count; j++) args[j] = initial.Text();
                                initial.Skip(4 + 42 + 8);
                                string format = initial.Text();
                                if (initial.BaseStream.Position == parentOffset)
                                    toyText = count == 0 ? format : format + "   ·   " + string.Join(" / ", args);
                            }
                        }
                        catch (EndOfStreamException) { } // Other layouts still have a usable parent.
                    }
                    if (Is("Speaker") && parentOffset >= 14 && parentOffset == size - 4)
                    {
                        initial.BaseStream.Position = parentOffset - 14;
                        byte controller = initial.ReadByte();
                        name += $" · ControllerID {controller}";
                        Note("SpeakerToy", "ControllerId", "Byte", controller);
                        Note("SpeakerToy", "IsSpatial", "Boolean", initial.ReadBoolean());
                        Note("SpeakerToy", "Volume", "Single", initial.Float());
                        Note("SpeakerToy", "MinDistance", "Single", initial.Float());
                        Note("SpeakerToy", "MaxDistance", "Single", initial.Float());
                    }
                    initial.BaseStream.Position = parentOffset;
                    parent = initial.ReadUInt32();
                    Note("AdminToyBase", "ServerParentId", "UInt32", parent, new(1, parent));
                }
                else if (kind == Kind.Door && !readDoor && size is >= 4 and <= 6)
                {
                    readDoor = true;
                    open = r.ReadBoolean();
                    locks = r.ReadUInt16();
                    Note("DoorVariant", "TargetState", "Boolean", open);
                    Note("DoorVariant", "ActiveLocks", "UInt16", locks);
                    Note("DoorVariant", "DoorId", "Byte", r.ReadByte());
                    if (size == 6) { broken = r.ReadBoolean(); r.Skip(1); }
                    if (size == 5) r.Skip(1);
                }
                else r.Skip(size);
                r.SkipBlock();
            }
            if (op == 2) { world = world.Remove(id); continue; }
            if (absolute.HasValue && parent == 0) pos = absolute.Value;
            var obj = new MapObject(id, name, kind, pos, rot, scale, open, locks, broken, parent, shape, material, primitiveFlags, toyText);
            var old = previous?.World.GetValueOrDefault(id);
            if (kind == Kind.Door && old != null && (open != old.Open || locks != old.Locks || broken != old.Broken))
                Add(Mark.World, $"{name} #{id}  {(broken ? "损坏" : open ? "打开" : "关闭")}  锁 {locks}");
            if (kind == Kind.Toy && old == null) Add(Mark.World, $"生成 {name} #{id}");
            if (op == 3) transient.Add(obj);
            else world = world.SetItem(id, obj);
        }
        frame.World = world;
        foreach (var obj in transient) frame.World = frame.World.SetItem(obj.Id, obj);
    }

    void Voice(Wire r)
    {
        while (r.Left > 0)
        {
            uint id = r.ReadUInt32();
            int time = r.ReadInt32();
            byte channel = r.ReadByte();
            int size = r.ReadUInt16();
            if (time < 0 || channel == 0 || size is < 1 or > 512) throw new InvalidDataException("语音包异常");
            if (!source.Voices.TryGetValue(id, out var packets)) source.Voices[id] = packets = new();
            packets.Add(new(time, channel, r.Bytes(size)));
        }
    }

    Actor Locate(uint id)
    {
        var actor = frame.Actors.GetValueOrDefault(id);
        return actor?.Pos != null ? actor : previous?.Actors.GetValueOrDefault(id);
    }

    void Damage(Wire r)
    {
        while (r.Left > 0)
        {
            int kind = r.ReadByte();
            if (kind == 2)
            {
                var entry = new Shot(r);
                shots.Add(entry.Sequence, entry);
                traced.Add(entry.Serial);
                source.Events.Add(new(source.Time(index), index, Mark.Shot, entry.Title, entry.Shooter, Shot: entry));
                continue;
            }
            uint sequence = r.ReadUInt32();
            shots.TryGetValue(sequence, out var shot);
            if (kind == 1)
            {
                if (shot == null) throw new InvalidDataException("射线缺少射击参数");
                var start = r.Vec();
                var direction = r.Vec();
                var hits = new Vector3[r.ReadUInt16()];
                for (int i = 0; i < hits.Length; i++) hits[i] = r.Vec();
                shot.Rays.Add((start, direction, hits));
                continue;
            }
            if (kind != 0) throw new InvalidDataException("未知伤害记录");
            uint from = r.ReadUInt32();
            uint target = r.ReadUInt32();
            float amount = r.Float();
            bool gun = r.ReadBoolean();
            byte hitbox = r.ReadByte();
            damaged.Add(target);
            var b = Locate(target);
            string part = hitbox switch { 0 => "身体", 1 => "四肢", 2 => "头部", _ => $"部位 {hitbox}" };
            string label = $"→ #{target}  Damage {amount:0.#}" + (gun ? "  " + part : "");
            shot?.Damage.Add(label);
            source.Events.Add(new(source.Time(index), index, Mark.Damage, label, from,
                To: b?.Pos != null ? b.Point : null, Shot: shot, Height: b?.Pos?.Y));
        }
    }

    void ItemEvent(ushort serial, string action)
    {
        bool known = owners.TryGetValue(serial, out var item);
        Add(Mark.Item, $"{action} {(known ? Item(item.Type) : "")} #{serial}", item.Owner);
    }

    void Interactions(Wire r)
    {
        while (r.Left > 0)
        {
            byte kind = r.ReadByte();
            if (kind == 3)
            {
                using var packet = r.Block();
                packet.Skip(2);
                ushort serial = packet.ReadUInt16();
                int type = packet.ReadByte();
                uint id = owners.GetValueOrDefault(serial).Owner;
                if (traced.Contains(serial)) continue;
                var a = Locate(id);
                Vector2? from = a?.Pos != null ? a.Point : null;
                Add(Mark.Shot, $"开枪 {Item(type)} #{serial} · 朝向推算", id, from,
                    from + Vector2.Up.Rotated(Mathf.DegToRad(a?.Yaw ?? 0)) * 35);
            }
            else if (kind == 4) r.Skip(12);
            else if (kind < Use.Length) ItemEvent(r.ReadUInt16(), "ItemUse " + Use[kind]);
            else throw new InvalidDataException("物品交互异常");
        }
    }

    void Contacts(Wire r)
    {
        while (r.Left > 0)
        {
            int kind = r.ReadByte();
            uint actor = r.ReadUInt32(), id = r.ReadUInt32();
            r.Text();
            r.Skip(4);
            if (kind == 4)
            {
                ushort serial = r.ReadUInt16();
                Add(Mark.Item, $"拾取 {Item(r.ReadInt32())} #{serial}", actor);
                r.Skip(12);
            }
            else if (world.TryGetValue(id, out var obj) && obj.Kind == Kind.Door && Locate(actor) is { Pos: not null } user)
                Add(Mark.World, $"{Contact[kind]} #{id}", actor, user.Point, new(obj.Pos.X, -obj.Pos.Z));
            else Add(Mark.World, $"{Contact[kind]} #{id}", actor);
        }
    }

    void Actions(Wire r)
    {
        while (r.Left > 0)
        {
            byte kind = r.ReadByte();
            switch (kind)
            {
                case 0: case 1: case 2: r.Skip(6); r.SkipBlock(); break;
                case 3:
                    ushort serial = r.ReadUInt16();
                    byte request = r.ReadByte();
                    ItemEvent(serial, request < Throw.Length ? Throw[request] : "投掷");
                    break;
                case 4: case 6:
                    uint id = kind == 6 ? r.ReadUInt32() : 0;
                    Add(Mark.Item, "爆炸 " + Item(r.ReadByte()), id);
                    r.Relative();
                    break;
                case 5: ItemEvent(r.ReadUInt16(), "检查 SCP1344"); break;
                case 7: Add(Mark.World, $"SCP914 模式 {r.ReadByte()} 档位 {r.ReadByte()}"); break;
                case 8:
                    byte channel = r.ReadByte(), controller = r.ReadByte();
                    int size = r.ReadUInt16();
                    if (size is < 1 or > 512) throw new InvalidDataException("SpeakerToy 音频长度异常");
                    source.SpeakerAudio(controller, new((int)source.Time(index), channel, r.Bytes(size)));
                    break;
                default: throw new InvalidDataException("动作轨异常");
            }
        }
    }
}
