using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReplayReviewer;

public partial class Main
{
    uint? syncKey;
    readonly Stack<uint> syncBack = new();
    bool returnFromItem;
    RichTextLabel variableView;
    Button back, openHub;
    string focusedComponent;
    Label syncTitle;
    SyncEntity displayed;
    object displayedSet;
    string displayedFilter;
    int firstValid, lastValid;

    void InitVariables()
    {
        variableView = GetNode<RichTextLabel>("%VariablesView");
        syncTitle = GetNode<Label>("%SyncTitle");
        back = GetNode<Button>("%SyncBack");
        openHub = GetNode<Button>("%OpenHub");
        openHub.Pressed += () => OpenVariables(selected);
        back.Pressed += () =>
        {
            if (focusedComponent != null) FocusComponent(null);
            else if (syncBack.TryPop(out uint id)) OpenVariables(id, remember: false);
        };
        variableView.MetaClicked += meta => FollowLink(meta.AsString());
    }

    void SetVariableMode(bool on)
    {
        variableView.Visible = GetNode<Control>("%SyncBar").Visible = on;
        details.Visible = !on;
        GetNode<Control>("%Side").CustomMinimumSize = new(on ? 440 : 310, 0);
        filter.PlaceholderText = on ? "搜索 netId、组件、字段名、类型或值" : "搜索名称或编号    ·    双击列表定位";
        displayed = null;
        displayedSet = null;
    }

    static string SyncName(SyncEntity obj, Snapshot frame)
    {
        if (frame.Actors.TryGetValue(obj.Id, out var actor)) return actor.Label + "  ·  ReferenceHub";
        var entity = frame.Ground.GetValueOrDefault(obj.Id) ?? frame.World.GetValueOrDefault(obj.Id);
        string name = entity?.Name;
        if (string.IsNullOrEmpty(name)) name = obj.Name.Replace("(Clone)", "");
        return $"#{obj.Id}   {name}";
    }

    void OpenVariables(uint id, bool clearFilter = true, bool remember = true)
    {
        if (index < 0) return;
        if (tab != 3) SwitchTab(3);
        if (remember && syncKey is uint last && last != id) syncBack.Push(last);
        syncKey = id;
        focusedComponent = null;
        if (clearFilter) filter.Text = "";
        reveal = true;
        displayed = null;
        UpdateInspector(recording.At(index));
        variableView.ScrollToLine(0);
    }

    void FocusComponent(string component)
    {
        focusedComponent = component;
        filter.Text = "";
        displayed = null;
        UpdateInspector(recording.At(index));
        variableView.ScrollToLine(0);
    }

    void FollowLink(string action)
    {
        if (index < 0 || tab != 3 || action.Length < 2) return;
        if (action[0] == 'c') { FocusComponent(action[1..]); return; }
        if (!uint.TryParse(action[1..], out uint id)) return;
        var frame = recording.At(index);
        switch (action[0])
        {
            case 't' when id < recording.Count:
                Jump((int)id);
                break;
            case 'n' when frame.Sync?.ContainsKey(id) == true:
                OpenVariables(id);
                break;
            case 'i':
                var pickup = frame.Ground.Values.FirstOrDefault(p => p.Pickup?.Serial == id);
                if (pickup != null && frame.Sync?.ContainsKey(pickup.Id) == true)
                    OpenVariables(pickup.Id);
                else if (pickup != null || frame.Actors.Values.Any(a => a.Bag.Any(b => b.Serial == id)))
                {
                    SwitchTab(1);
                    itemKey = id;
                    returnFromItem = true;
                    UpdateInspector(frame);
                }
                else syncTitle.Text = $"本帧找不到物品 #{id}";
                break;
        }
    }

    void VerifyVariables(Recording source)
    {
        SwitchTab(3);
        var frame = source.At(index);
        UpdateInspector(frame);
        if (rows.Count != (frame.Sync?.Count ?? 0)) throw new InvalidOperationException("同步对象数异常");
        if (frame.Sync == null) return;
        int tests = 0, refs = 0;
        foreach (var entity in frame.Sync.Values)
        {
            if (frame.Actors.ContainsKey(entity.Id))
            {
                SwitchTab(0);
                selected = entity.Id;
                UpdateInspector(frame);
                if (!openHub.Visible) throw new InvalidOperationException("缺少玩家 ReferenceHub 入口");
                openHub.EmitSignal(Button.SignalName.Pressed);
                var root = variableView.GetParsedText();
                if (syncKey != entity.Id || !root.Contains("ReferenceHub") || !root.Contains("PlayerId"))
                    throw new InvalidOperationException("ReferenceHub 定位错误");
                foreach (var group in entity.Fields.Values.Where(s => s.At(index) >= 0)
                    .GroupBy(s => s.Field.Component.Split('.').Last()))
                {
                    if (group.Key == "ReferenceHub") continue;
                    FollowLink("c" + group.Key);
                    string text = variableView.GetParsedText();
                    if (!group.All(s => text.Contains(s.Field.Name)) || back.Disabled)
                        throw new InvalidOperationException("组件跳转失败 " + group.Key);
                    back.EmitSignal(Button.SignalName.Pressed);
                    if (root != variableView.GetParsedText()) throw new InvalidOperationException("组件返回失败");
                    refs++;
                }
            }
            foreach (var series in entity.Fields.Values)
            {
                int at = series.At(index);
                if (at < 0) continue;
                var sample = series.History[at];
                if (tests < 4 || sample.Links.Length > 0)
                {
                    OpenVariables(entity.Id);
                    if (!variableView.GetParsedText().Contains(series.Field.Name))
                        throw new InvalidOperationException("同步字段显示失败 " + series.Field.Name);
                    tests++;
                }
                foreach (var link in sample.Links)
                {
                    if (link.Kind == 1 && entity.Id != link.Id && frame.Sync.ContainsKey(link.Id))
                    {
                        FollowLink("n" + link.Id);
                        if (syncKey != link.Id) throw new InvalidOperationException("引用跳转失败");
                        OpenVariables(entity.Id);
                        refs++;
                    }
                    if (link.Kind == 2 && frame.Actors.Values.Any(a => a.Bag.Any(i => i.Serial == link.Id)))
                    {
                        FollowLink("i" + link.Id);
                        if (tab != 1 || itemKey != link.Id) throw new InvalidOperationException("物品跳转失败");
                        OpenVariables(entity.Id);
                        refs++;
                    }
                }
            }
        }
        var changed = frame.Sync.Values.FirstOrDefault(e => e.Fields.Values.Any(v => v.History.Count > 1));
        if (changed != null)
        {
            var series = changed.Fields.Values.First(v => v.History.Count > 1);
            OpenVariables(changed.Id);
            foreach (var sample in new[] { series.History[^1], series.History[0] })
            {
                FollowLink("t" + sample.Frame);
                if (index != sample.Frame || !variableView.GetParsedText().Contains(sample.Text))
                    throw new InvalidOperationException("同步字段跳转异常 " + series.Field.Name);
            }
        }
        GD.Print($"Sync: {frame.Sync.Count} objects, {tests} fields checked, {refs} reference jumps");
    }

    void EmptyVariables(Snapshot frame)
    {
        displayed = null;
        back.Disabled = focusedComponent == null && syncBack.Count == 0;
        syncTitle.Text = frame.Sync == null ? "无同步字段轨" : $"本帧 {frame.Sync.Count} 个网络对象";
        if (frame.PartialSync) syncTitle.Text = "部分字段 · " + syncTitle.Text;
        variableView.Text = frame.Sync == null ?
            "请打开新版服务端录制的 .take 或联读同名文件。旧录像和单独的 .npr 缺少完整的字段定义。" :
            rows.Count == 0 ? (frame.PartialSync ? "本帧未解析出匹配的字段。旧文件只有部分字段，完整定义随新版 .take 保存。" : "本帧没有匹配项。") :
            syncKey != null && filter.Text.Length == 0 ? $"对象 #{syncKey} 当前不在录制范围内或已销毁。" :
            "选择对象查看同步字段，双击定位。蓝色引用可跳转，‹ 和 › 可跳到该字段的上一次和下一次变化。";
    }

    void ShowVariables(Snapshot frame, Entry entry)
    {
        var obj = frame.Sync[entry.Key];
        string query = filter.Text.Trim();
        back.Disabled = focusedComponent == null && syncBack.Count == 0;
        syncTitle.Text = (frame.PartialSync ? "部分字段 · " : "") +
            (focusedComponent == null ? entry.Label : $"#{obj.Id}  ›  {focusedComponent}");
        syncTitle.TooltipText = entry.Label;
        if (obj == displayed && frame.Sync == displayedSet && query == displayedFilter && index >= firstValid && index <= lastValid) return;
        var scroll = variableView.GetVScrollBar();
        double position = obj == displayed && query == displayedFilter ? scroll.Value : 0;
        displayed = obj;
        displayedSet = frame.Sync;
        displayedFilter = query;
        firstValid = 0;
        lastValid = int.MaxValue;
        variableView.Clear();
        bool all = query.Length == 0 || entry.Label.Contains(query, StringComparison.OrdinalIgnoreCase);
        void Text(string value, string color)
        {
            variableView.PushColor(new Color(color));
            variableView.AddText(value);
            variableView.Pop();
        }
        void Link(string text, string action)
        {
            variableView.PushMeta(action);
            Text(text, "66cfff");
            variableView.Pop();
        }

        var visible = new List<SyncSeries>();
        foreach (var series in obj.Fields.Values)
        {
            int at = series.At(index);
            var history = series.History;
            if (at + 1 < history.Count) lastValid = Math.Min(lastValid, history[at + 1].Frame - 1);
            if (at < 0) continue;
            var sample = history[at];
            firstValid = Math.Max(firstValid, sample.Frame);
            visible.Add(series);
        }

        static string Component(SyncSeries s) => s.Field.Component.Split('.').Last();
        var groups = visible.GroupBy(Component).OrderBy(g => g.Key == "ReferenceHub" ? 0 : 1).ToArray();
        if (all && focusedComponent == null && entry.Owner != null)
        {
            Text($"ReferenceHub  #{obj.Id}    ", "75ded1");
            var pid = visible.FirstOrDefault(s => s.Field.Name == "PlayerId") ??
                visible.FirstOrDefault(s => s.Field.Name == "_playerId");
            Text("PlayerId  " + (pid?.History[pid.At(index)].Text.Replace("Value=", "") ?? "未录到") + "\n", "f5cc8a");
            foreach (var g in groups)
            {
                if (g.Key == "ReferenceHub") continue;
                var member = visible.FirstOrDefault(s => s.Field.Component == "ReferenceHub" && s.Field.Type == g.Key);
                string alias = g.Key switch
                {
                    "PlayerRoleManager" => "roleManager",
                    "PlayerAuthenticationManager" => "authManager",
                    "Transform" => "transform",
                    _ => member?.Field.Name ?? g.Key
                };
                Link(alias, "c" + g.Key);
                variableView.AddText("    ");
            }
            variableView.AddText("\n\n");
        }

        int slot = -1;
        string component = null;
        foreach (var group in groups)
        foreach (var series in group)
        {
            if (focusedComponent != null && focusedComponent != group.Key) continue;
            int at = series.At(index);
            var history = series.History;
            var sample = history[at];
            var f = series.Field;
            bool Match(string text) => text.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (!all && !Match(f.Component) && !Match(f.DeclaringType) && !Match(f.Name) &&
                !Match(f.Type) && !Match(sample.Text)) continue;
            if (slot != series.Slot || component != f.Component)
            {
                slot = series.Slot;
                component = f.Component;
                Text((slot == 255 ? "" : $"[{slot}]  ") + component + "\n", "75ded1");
            }
            var name = f.DeclaringType == f.Component ? f.Name : f.DeclaringType.Split('.').Last() + "." + f.Name;
            Text(name, "edf5ff");
            Text("   " + f.Type, "99acc0");
            string source = f.Source ?? (f.Component == "ReferenceHub" && f.Name != "_playerId" ? "服务端" : null);
            if (source != null) Text("  ·  " + source, "85acac");
            if (history.Count > 1)
            {
                Text("     ", "99acc0");
                if (at > 0) Link("‹ ", "t" + history[at - 1].Frame);
                Link(Stamp(recording.Time(sample.Frame)), "t" + sample.Frame);
                if (at + 1 < history.Count) Link(" ›", "t" + history[at + 1].Frame);
            }
            Text("\n    " + sample.Text, "f5cc8a");
            foreach (var link in sample.Links.Distinct())
            {
                if (link.Kind == 2) Link($"   → 物品 #{link.Id}", "i" + link.Id);
                else if (link.Id == obj.Id)
                {
                    if (f.Component == "ReferenceHub" && f.Name != "PlayerCameraReference" && groups.Any(g => g.Key == f.Type))
                        Link("   → " + f.Type, "c" + f.Type);
                    else Text(f.Component == "ReferenceHub" ? "   无已录字段" : "   当前对象", "9ba9b6");
                }
                else if (frame.Sync.TryGetValue(link.Id, out var target))
                    Link("   → " + SyncName(target, frame), "n" + link.Id);
                else Text($"   #{link.Id} 本帧不可用", "9ba9b6");
            }
            variableView.AddText("\n\n");
        }
        if (slot < 0) variableView.AddText("本帧没有可显示的同步字段。");
        scroll.SetDeferred("value", position);
    }
}
