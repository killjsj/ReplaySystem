using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text;

namespace ReplayReviewer;

internal sealed record SyncField(string Component, string DeclaringType, string Name, string Type, string Source = null);
internal readonly record struct SyncLink(byte Kind, uint Id);
internal sealed record SyncSample(int Frame, string Text, SyncLink[] Links);

internal sealed class SyncSeries(byte slot, SyncField field)
{
    public readonly byte Slot = slot;
    public readonly SyncField Field = field;
    public readonly List<SyncSample> History = new();
    public int At(int index)
    {
        int lo = 0, hi = History.Count;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (History[mid].Frame <= index) lo = mid + 1;
            else hi = mid;
        }
        return lo - 1;
    }
}

internal sealed class SyncEntity(uint id, string name)
{
    public readonly uint Id = id;
    public readonly string Name = name;
    public readonly Dictionary<int, SyncSeries> Fields = new();
    public bool Matches(string query, int index)
    {
        foreach (var series in Fields.Values)
        {
            int at = series.At(index);
            if (at < 0) continue;
            var field = series.Field;
            if (field.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                field.Component.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                field.DeclaringType.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                field.Type.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                series.History[at].Text.Contains(query, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}

// The object set is persistent across samples. Each field stores only its changes.
// A despawn ends the entire lifetime, including when a netId re-enters an area.
internal sealed class SyncPreview
{
    readonly Dictionary<ushort, SyncField> schema = new();
    ImmutableSortedDictionary<uint, SyncEntity> live = ImmutableSortedDictionary<uint, SyncEntity>.Empty;

    // Files without ITMB have no type catalogue. Keep only fields identifiable
    // from a decoded component or the inventory track; never infer unknown slots.
    readonly Dictionary<(string Component, string Name), int> legacyKeys = new();
    public void Note(int index, uint id, string component, string name, string type, string value,
        int slot = 255, SyncLink link = default, string source = null, SyncLink[] links = null)
    {
        if (!live.TryGetValue(id, out var obj)) live = live.Add(id, obj = new(id, component));
        if (!legacyKeys.TryGetValue((component, name), out int key))
            legacyKeys.Add((component, name), key = legacyKeys.Count);
        key |= slot << 16;
        if (source != null) key |= int.MinValue;
        if (!obj.Fields.TryGetValue(key, out var series))
            obj.Fields.Add(key, series = new((byte)slot, new(component, component, name, type, source)));
        if (series.History.Count == 0 || series.History[^1].Text != value)
            series.History.Add(new(index, value, links ?? (link.Id == 0 ? [] : [link])));
    }

    public void Remove(uint id) => live = live.Remove(id);
    public void Partial(Snapshot snapshot)
    {
        snapshot.Sync = live;
        snapshot.PartialSync = true;
    }

    public void LegacyInventory(int index, Snapshot snapshot, Snapshot before)
    {
        if (before != null)
        {
            foreach (var id in before.Actors.Keys)
                if (!snapshot.Actors.ContainsKey(id)) Remove(id);
            if (before.World != snapshot.World)
                foreach (var id in before.World.Keys)
                    if (!snapshot.World.ContainsKey(id)) Remove(id);
            if (before.Ground != snapshot.Ground)
                foreach (var id in before.Ground.Keys)
                    if (!snapshot.Ground.ContainsKey(id)) Remove(id);
        }
        if (before?.Ground != snapshot.Ground)
            foreach (var pair in snapshot.Ground)
            {
                var item = pair.Value.Pickup;
                if (before != null && before.Ground.TryGetValue(pair.Key, out var prev) && prev.Pickup == item) continue;
                Note(index, pair.Key, "ItemPickupBase", "Info", "PickupSyncInfo",
                    $"{pair.Value.Name} · WeightKg={item.Weight:R}");
            }
        Partial(snapshot);
    }

    [Flags] enum Permissions : byte { None = 0, Noclip = 1, GodMode = 2, BypassMode = 4 }
    [Flags] enum Gear : byte { None = 0, Scp268Hat = 1, Scp1344Goggles = 2, Armor = 4 }

    // Hub members point to components of the same player object. Preserve the
    // difference between server snapshots and fields decoded from Mirror.
    public void AttachPlayers(int index, Snapshot frame, Snapshot previous)
    {
        if (previous != null)
            foreach (uint id in previous.Actors.Keys)
                if (!frame.Actors.ContainsKey(id) && live.TryGetValue(id, out var obj) && obj.Name == "ReferenceHub")
                    Remove(id);
        foreach (var a in frame.Actors.Values)
        {
            if (a.Id == 0) continue;
            var before = previous?.Actors.GetValueOrDefault(a.Id);
            if (before != null && (!live.TryGetValue(a.Id, out var current) ||
                previous.Sync?.GetValueOrDefault(a.Id) != current)) before = null;
            void Add(string component, string name, string type, string value, SyncLink[] links = null) =>
                Note(index, a.Id, component, name, type, value, source: "帧", links: links);
            Add("ReferenceHub", "netId", "UInt32", a.Id.ToString());
            if (before?.Role != a.Role)
                Add("PlayerRoleManager", "CurrentRole.RoleTypeId", "RoleTypeId", $"{a.Title} ({a.Role})");
            if (a.RoleSet is uint generation) Add("PlayerRoleManager", "RoleSet", "UInt32", generation.ToString());
            if (a.AdminFlags is byte flags)
                Add("PlayerStats", "AdminFlagsStat.Flags", "AdminFlags", $"{(Permissions)flags} ({flags})");
            if (a.Health.HasValue)
            {
                Add("NicknameSync", "DisplayName", "String", a.Name);
                Add("PlayerStats", "Health", "Single", a.Health.Value.ToString("R"));
                Add("PlayerStats", "MaxHealth", "Single", a.Maximum.Value.ToString("R"));
                Add("PlayerStats", "HumeShield", "Single", a.Shield.ToString("R"));
                Add("PlayerStats", "ArtificialHealth", "Single", a.Ahp.ToString("R"));
                Add("PlayerStats", "MaxArtificialHealth", "Single", a.MaxAhp.ToString("R"));
                Add("PlayerStats", "StaminaRemaining", "Single", a.Stamina.ToString("R"));
                Add("PlayerStats", "Died", "Boolean", a.Died.ToString());
                Add("WearableSync", "GetFlags", "WearableElements", $"{(Gear)a.Wearables} ({a.Wearables})");
                Add("Transform", "Scale", "Vector3", a.Scale.ToString());
                if (a.Effects != null) Add("PlayerEffectsController", "_syncEffectsIntensity", "SyncList<Byte>", a.Effects);
            }
            else if (before?.Health != null)
            {
                // A waiting player can temporarily lack a player-state block.
                foreach (var series in live[a.Id].Fields.Values)
                {
                    var field = series.Field;
                    if (field.Source != "帧" || field.Name == "AdminFlagsStat.Flags" && a.AdminFlags.HasValue) continue;
                    if (field.Component is "PlayerStats" or "NicknameSync" or "WearableSync" or "PlayerEffectsController" ||
                        field.Name == "Scale" || field.Name == "RoleSet" && !a.RoleSet.HasValue)
                        series.History.Add(new(index, "本帧未记录", []));
                }
            }
            if (before == null || before.Pos != a.Pos)
                Add("Transform", "Position", "Vector3", a.Pos?.ToString() ?? "无坐标");
            if (before == null || before.Yaw != a.Yaw || before.Pitch != a.Pitch || before.Pos.HasValue != a.Pos.HasValue)
                Add("Transform", "Yaw / Pitch", "Single", a.Pos != null ? $"{a.Yaw:R}° / {a.Pitch:R}°" : "无朝向");
            if (before != null && a.Bag.AsSpan().SequenceEqual(before.Bag) && before.Held == a.Held) continue;
            if (frame.PartialSync)
            {
                var held = Array.Find(a.Bag, item => item.Held);
                Note(index, a.Id, "Inventory", "CurItem", "ItemIdentifier",
                    a.Held == "" ? "None" : a.Held, link: new(2, held.Serial), source: "帧");
            }
            Add("Inventory", "UserInventory.Items", "Item[]", a.Bag.Length == 0 ? "[]" :
                string.Join(", ", a.Bag.Select(item => item.Name + (item.Held ? " · 手持" : ""))),
                a.Bag.Where(item => item.Serial != 0).Select(item => new SyncLink(2, item.Serial)).ToArray());
        }
        frame.Sync = live;
    }

    public void Read(Wire r, Snapshot snapshot, int index)
    {
        while (r.Left > 0)
        {
            switch (r.ReadByte())
            {
                case 0:
                    live = live.Remove(r.ReadUInt32());
                    break;
                case 1:
                    uint id = r.ReadUInt32();
                    live = live.SetItem(id, new SyncEntity(id, r.Text()));
                    break;
                case 2:
                    ushort fieldId = r.ReadUInt16();
                    var field = new SyncField(r.Text(), r.Text(), r.Text(), r.Text());
                    if (field.Component == "ReferenceHub" && field.Name.StartsWith("networkIdentity.", StringComparison.Ordinal))
                        field = new("NetworkIdentity", "NetworkIdentity", field.Name["networkIdentity.".Length..], field.Type, "服务端");
                    schema.Add(fieldId, field);
                    break;
                case 3:
                    uint owner = r.ReadUInt32();
                    byte slot = r.ReadByte();
                    ushort key = r.ReadUInt16();
                    if (!live.TryGetValue(owner, out var obj) || !schema.TryGetValue(key, out var definition))
                        throw new InvalidDataException("同步字段缺少对象或类型定义");
                    int handle = (slot << 16) | key;
                    if (!obj.Fields.TryGetValue(handle, out var series))
                        obj.Fields.Add(handle, series = new(slot, definition));
                    string text = Encoding.UTF8.GetString(r.Bytes(r.Size()));
                    int n = r.ReadUInt16();
                    if (n > r.Left / 5) throw new InvalidDataException("同步引用长度异常");
                    SyncLink[] links = n == 0 ? [] : new SyncLink[n];
                    for (int i = 0; i < n; ++i)
                    {
                        byte kind = r.ReadByte();
                        if (kind is not (1 or 2)) throw new InvalidDataException("未知同步引用类型");
                        links[i] = new(kind, r.ReadUInt32());
                    }
                    series.History.Add(new(index, text, links));
                    break;
                default: throw new InvalidDataException("未知同步轨操作");
            }
        }
        snapshot.Sync = live;
    }
}
