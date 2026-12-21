using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReplayReviewer;

public partial class Main
{
    readonly record struct Entry(uint Key, string Label, Actor Owner = null, MapObject Object = null, BagItem Item = default);
    readonly List<Entry> rows = new();
    readonly List<string> labels = new();
    LineEdit filter;
    Button[] tabs;
    int tab;
    uint? itemKey, toyKey;
    Snapshot listed;
    (int People, int Items, int Toys) counts = (-1, -1, -1);
    MapObject[] toys = [], ground = [];
    bool reveal;

    void InitInspector()
    {
        tabs = [GetNode<Button>("%People"), GetNode<Button>("%Items"), GetNode<Button>("%ToyList"), GetNode<Button>("%Variables")];
        InitVariables();
        filter = GetNode<LineEdit>("%Filter");
        filter.TextChanged += _ =>
        {
            if (tab == 3) { displayed = null; focusedComponent = null; }
            if (index >= 0) UpdateInspector(recording.At(index));
        };
        filter.TextSubmitted += _ => filter.ReleaseFocus();
        for (int i = 0; i < tabs.Length; i++)
        {
            int mode = i;
            tabs[i].Pressed += () =>
            {
                SwitchTab(mode);
                if (index >= 0) UpdateInspector(recording.At(index));
            };
        }
        players.ItemSelected += row =>
        {
            if (row < 0 || row >= rows.Count) return;
            filter.ReleaseFocus();
            var entry = rows[(int)row];
            if (tab == 3) OpenVariables(entry.Key, false);
            else if (tab == 0) Select(entry.Key);
            else
            {
                if (tab == 1) itemKey = entry.Key;
                else toyKey = entry.Key;
                ShowEntry(entry, recording.At(index));
                details.ScrollToLine(0);
            }
        };
        players.ItemActivated += row =>
        {
            if (row < 0 || row >= rows.Count) return;
            filter.ReleaseFocus();
            var entry = rows[(int)row];
            var p = Location(entry, recording.At(index));
            if (p == null) return;
            if (entry.Owner?.Waypoint is > 0) Select(entry.Owner.Id);
            else
            {
                zone.Select(MapLayer.Floor(p.Value.Y));
                radar.Map.Choice = zone.Selected;
                GetNode<CheckButton>("%Floor").ButtonPressed = false;
                radar.Display(recording, index, selected);
            }
            radar.Locate(p.Value);
        };
        radar.SelectObject = obj =>
        {
            if (tab == 3 || obj.Kind is not (Kind.Pickup or Kind.Toy))
            {
                OpenVariables(obj.Id);
                return;
            }
            SwitchTab(obj.Kind == Kind.Pickup ? 1 : 2);
            if (tab == 1) itemKey = PickupKey(obj);
            else toyKey = obj.Id;
            filter.Text = "";
            reveal = true;
            UpdateInspector(recording.At(index));
        };
        var hover = GetNode<Label>("%Hover");
        radar.Hover = text =>
        {
            hover.Text = text;
            hover.Visible = text != "";
            status.Visible = text == "";
        };
        SwitchTab(0);
    }

    void ResetInspector()
    {
        itemKey = toyKey = syncKey = null;
        syncBack.Clear();
        focusedComponent = null;
        returnFromItem = false;
        variableView.Clear();
        listed = null;
        rows.Clear();
        labels.Clear();
        filter.Text = "";
        GetNode<CheckButton>("%Toys").Visible = tabs[2].Visible = !recording.Network;
        SwitchTab(0);
    }

    void SwitchTab(int mode)
    {
        if (tab != mode)
        {
            focusedComponent = null;
            openHub.Visible = false;
            if (mode == 3 && index >= 0 && !returnFromItem)
            {
                var current = rows.FirstOrDefault(e => e.Key == (tab == 1 ? itemKey : tab == 2 ? toyKey : selected));
                syncKey = current.Object?.Id ?? current.Owner?.Id ?? syncKey;
            }
            returnFromItem = false;
            filter.Text = "";
            players.DeselectAll();
            players.GetVScrollBar().Value = 0;
        }
        tab = mode;
        SetVariableMode(mode == 3);
        reveal = true;
        for (int i = 0; i < tabs.Length; i++) tabs[i].SetPressedNoSignal(i == mode);
        if (mode == 1 && !recording.Network) GetNode<CheckButton>("%Pickups").ButtonPressed = true;
        if (mode == 2) GetNode<CheckButton>("%Toys").ButtonPressed = true;
    }

    void SetCounts(int people, int items, int toyCount)
    {
        if (counts == (people, items, toyCount)) return;
        counts = (people, items, toyCount);
        tabs[0].Text = $"玩家 {people}";
        tabs[1].Text = $"物品 {items}";
        tabs[2].Text = $"Toy {toyCount}";
    }

    // Serial persists across dropping and picking up. Unassigned serials use the pickup NetId.
    static uint PickupKey(MapObject obj) => obj.Pickup.Serial != 0 ? obj.Pickup.Serial : obj.Id | 0x80000000u;
    static string Area(Vector3? p) => p == null ? "" : MapLayer.Floor(p.Value.Y) switch
        { 1 => "LCZ", 2 => "HCZ/EZ", 3 => "SZ", _ => "其他" };
    static string XYZ(Vector3 p) => $"{p.X:0.##}   {p.Y:0.##}   {p.Z:0.##}";
    static Vector3? Location(Entry entry, Snapshot frame) =>
        entry.Owner != null ? entry.Owner.Pos : entry.Object == null ? null : frame.Resolve(entry.Object)?.Pos;

    void UpdateInspector(Snapshot frame)
    {
        if (listed?.World != frame.World)
            toys = frame.World.Values.Where(o => o.Kind == Kind.Toy).OrderBy(o => o.Id).ToArray();
        if (listed?.Ground != frame.Ground)
            ground = frame.Ground.Values.OrderBy(o => o.Pickup.Type).ThenBy(o => o.Id).ToArray();
        listed = frame;
        SetCounts(frame.Actors.Count, ground.Length + frame.Actors.Values.Sum(a => a.Bag.Length), toys.Length);
        rows.Clear();
        string query = filter.Text.Trim();
        void Add(Entry e)
        {
            if (query == "" || e.Label.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                e.Owner?.Name.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                e.Object?.ToyText?.Contains(query, StringComparison.OrdinalIgnoreCase) == true ||
                e.Object?.Id.ToString() == query.TrimStart('#')) rows.Add(e);
        }
        if (tab == 0)
            foreach (var a in frame.Actors.Values.OrderBy(a => a.Id))
            {
                string area = a.Waypoint > 0 ? $"WP {a.Waypoint}" : Area(a.Pos);
                Add(new(a.Id, (area == "" ? "" : area + "  ") + a.Label + (a.Health != null ? $"   HP {a.Health:0}" : ""), a));
            }
        else if (tab == 1)
        {
            foreach (var a in frame.Actors.Values.OrderByDescending(a => a.Id == selected).ThenBy(a => a.Id))
                foreach (var item in a.Bag)
                    Add(new(item.Serial, $"{(item.Held ? "手持" : "背包")}  {item.Name}   ·   {Actor.DisplayId(a.Id)}", a, Item: item));
            foreach (var obj in ground)
                Add(new(PickupKey(obj), $"地面  {obj.Name}   ·   {Area(obj.Pos)}", Object: obj));
        }
        else if (tab == 3)
        {
            if (frame.Sync != null)
            {
                foreach (var obj in frame.Sync.Values)
                {
                    var owner = frame.Actors.GetValueOrDefault(obj.Id);
                    var mapObject = frame.Ground.GetValueOrDefault(obj.Id) ?? frame.World.GetValueOrDefault(obj.Id);
                    string label = SyncName(obj, frame);
                    if (query.Length > 0 && !label.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        !obj.Matches(query, index)) continue;
                    rows.Add(new(obj.Id, label, owner, mapObject));
                }
            }
            tabs[3].Text = $"同步 {rows.Count}";
        }
        else foreach (var obj in toys)
            Add(new(obj.Id, $"#{obj.Id}  {obj.Name}" + (obj.Shape >= 0 ? "  " + obj.ShapeName : "") +
                (obj.Hidden ? "  隐藏" : ""), Object: obj));

        uint? key = tab == 0 ? selected : tab == 1 ? itemKey : tab == 3 ? syncKey : toyKey;
        int row = -1;
        if (labels.Count > rows.Count)
        {
            labels.RemoveRange(rows.Count, labels.Count - rows.Count);
            players.ItemCount = rows.Count;
        }
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Key == key) row = i;
            if (labels.Count <= i)
            {
                labels.Add(rows[i].Label);
                players.AddItem(rows[i].Label);
            }
            else if (labels[i] != rows[i].Label) players.SetItemText(i, labels[i] = rows[i].Label);
        }
        openHub.Visible = tab == 0 && row >= 0 && frame.Sync?.ContainsKey(selected) == true;
        if (openHub.Visible) openHub.Text = $"查看 ReferenceHub  #{selected}  →";
        if (row >= 0)
        {
            if (!players.IsSelected(row)) players.Select(row);
            if (reveal) { players.EnsureCurrentIsVisible(); details.ScrollToLine(0); }
            ShowEntry(rows[row], frame);
        }
        else
        {
            players.DeselectAll();
            radar.Highlight(null);
            if (tab == 3) EmptyVariables(frame);
            details.Text = rows.Count == 0 && query != "" ? "没有匹配项" : tab switch
            {
                1 => recording.Network ? "单独的 NPR 仅列出已解析的手持物品。" :
                    $"随身 {frame.Actors.Values.Sum(a => a.Bag.Length)}   ·   地面 {ground.Length}\n选择物品查看属性，双击定位物品或持有人。",
                2 => toys.Length == 0 ? "当前帧没有 Toy。" : "选择 Toy 查看变换和父级。隐藏的图元仅在列表中显示。双击定位。",
                _ => "选择玩家查看坐标和背包。双击定位。" + (recording.Network ? "\n不同 WP 的坐标分开显示。" : "\n选中有语音的玩家后，开启收听并播放。")
            };
        }
        reveal = false;
    }

    void ShowEntry(Entry entry, Snapshot frame)
    {
        var pos = Location(entry, frame);
        radar.Highlight(tab == 0 || entry.Owner?.Waypoint is > 0 ? null : pos);
        if (tab == 3)
        {
            ShowVariables(frame, entry);
            return;
        }
        string where = pos.HasValue ? $"\n{Area(pos)}   XYZ  {XYZ(pos.Value)}" : "\n无可用世界坐标";
        string text;
        if (tab == 0) text = entry.Owner.Description +
            (!recording.Network && entry.Owner.Bag.Length == 0 ? "\n本帧未记录随身物品" : "");
        else if (entry.Owner is Actor a)
            text = $"{entry.Item.Name}   ·   类型 {entry.Item.Type}\n{(entry.Item.Held ? "手持" : "背包")}   {a.Label}" +
                (a.Waypoint > 0 && a.Pos.HasValue ? $"\nWP {a.Waypoint}   {XYZ(a.Pos.Value)}" : where) + "\n" + entry.Item.State;
        else if (entry.Object is { Pickup: PickupInfo info } pickup)
            text = $"{pickup.Name}   ·   类型 {info.Type}\n地面   Net ID {pickup.Id}" + where + "\n" + info.State;
        else
        {
            var toy = entry.Object;
            var world = frame.Resolve(toy);
            var tr = world ?? toy;
            var angles = tr.Rotation.IsNormalized() ? new Basis(tr.Rotation).GetEuler() * (180 / Mathf.Pi) : Vector3.Zero;
            text = toy.ToyDetails + where + $"\n缩放  {XYZ(tr.Scale)}\n旋转°  {XYZ(angles)}" +
                (toy.Parent == 0 ? "" : $"\n局部  {XYZ(toy.Pos)}");
        }
        if (details.Text != text) details.Text = text;
    }
}

