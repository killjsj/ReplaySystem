using Godot;
using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace ReplayReviewer;

public partial class Main : MarginContainer
{
    FileDialog picker;
    Radar radar;
    Timeline events, voice;
    Label title, status, clock;
    RichTextLabel details;
    ItemList players, log;
    HSlider slider;
    OptionButton speed, speaker;
    OptionButton zone;
    LineEdit seed;
    Button switchLog;
    bool messages;
    int messageIndex = -1;
    CheckButton listen;
    Button play;
    AudioStreamPlayer audio;
    VoiceTrack track;
    readonly double[] rates = [.25, .5, 1, 2, 4, 8];
    Recording recording;
    int index = -1, pageStart = -1;
    bool playing, loading;
    double position;
    uint selected;
    Shot inspected;
    ulong[] speakers = [];

    public override void _Ready()
    {
        GetWindow().MinSize = new(960, 650);
        picker = GetNode<FileDialog>("%Picker");
        radar = GetNode<Radar>("%Radar");
        zone = GetNode<OptionButton>("%Zone");
        seed = GetNode<LineEdit>("%Seed");
        switchLog = GetNode<Button>("%SwitchLog");
        foreach (string name in new[] { "自动区域", "轻收容 LCZ", "重收容 HCZ / 入口 EZ", "地表 SZ", "其他层", "设施全图" })
            zone.AddItem(name);
        zone.Select(5);
        radar.Map.Choice = 5;
        zone.ItemSelected += row =>
        {
            radar.Map.Choice = (int)row;
            if (row != 0 && recording?.Network == true) GetNode<CheckButton>("%WorldView").ButtonPressed = true;
            radar.Display(recording, index, selected);
            radar.Fit();
        };
        seed.TextSubmitted += _ => Generate();
        GetNode<Button>("%Generate").Pressed += Generate;
        switchLog.Pressed += () =>
        {
            messages = !messages;
            ConfigureLog();
            ShowAt(index, position);
        };
        title = GetNode<Label>("%Title");
        status = GetNode<Label>("%Status");
        clock = GetNode<Label>("%Clock");
        details = GetNode<RichTextLabel>("%Details");
        events = GetNode<Timeline>("%Events");
        voice = GetNode<Timeline>("%Voice");
        voice.Voice = true;
        voice.Jump = events.Jump = Jump;
        players = GetNode<ItemList>("%Players");
        log = GetNode<ItemList>("%Log");
        play = GetNode<Button>("%Play");
        speed = GetNode<OptionButton>("%Speed");
        speaker = GetNode<OptionButton>("%Speaker");
        listen = GetNode<CheckButton>("%Listen");
        slider = GetNode<HSlider>("%Seek");
        audio = GetNode<AudioStreamPlayer>("%Audio");
        GetNode<Button>("%Open").Pressed += () => picker.PopupCenteredRatio(.75f);
        GetNode<Button>("%Fit").Pressed += radar.Fit;
        GetNode<CheckButton>("%WorldView").Toggled += on => { radar.WorldView = on; if (index >= 0) DrawActors(); radar.Fit(); };
        GetNode<CheckButton>("%Floor").Toggled += on => { radar.SameFloor = on; if (index >= 0) DrawActors(); radar.Fit(); };
        GetNode<CheckButton>("%ShowMap").Toggled += on => { radar.ShowMap = on; radar.Fit(); };
        GetNode<CheckButton>("%Pickups").Toggled += on => { radar.Pickups = on; radar.Refresh(); };
        GetNode<CheckButton>("%OffPlan").Toggled += on => { radar.OffPlan = on; radar.Refresh(); };
        GetNode<CheckButton>("%Toys").Toggled += on => { radar.Toys = on; radar.Refresh(); };
        GetNode<Button>("%Prev").Pressed += () => Step(-1);
        GetNode<Button>("%Next").Pressed += () => Step(1);
        play.Pressed += Toggle;
        foreach (double rate in rates) speed.AddItem(rate + " ×");
        speed.Select(2);
        slider.ValueChanged += ms => Seek(ms, true);
        log.ItemSelected += row =>
        {
            int entry = pageStart + (int)row;
            if (messages) JumpMessage(entry);
            else
            {
                var e = recording.Events[entry];
                Jump(e.Index);
                if (e.Shot != null) Inspect(e.Shot);
            }
        };
        log.ItemActivated += row =>
        {
            if (!messages && recording.Events[pageStart + (int)row].Shot is Shot shot)
            {
                Inspect(shot);
                ShowShot();
            }
        };
        GetNode<Button>("%Inspect").Pressed += ShowShot;
        InitInspector();
        radar.SelectActor = id => { if (tab == 3) OpenVariables(id); else Select(id); };
        speaker.ItemSelected += row => { SelectSpeaker((int)row); if (speakers[row] < Recording.SpeakerBase) Select((uint)speakers[row]); };
        listen.Toggled += on => { if (on) Sync(true); else audio.Stop(); };
        picker.FilesSelected += Open;
        GetWindow().FilesDropped += Open;
        string folder = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.ApplicationData),
            "SCP Secret Laboratory", "LabAPI", "configs", "ReplaySystem", "Replays");
        if (Directory.Exists(folder)) picker.CurrentDir = folder;
        string[] args = OS.GetCmdlineUserArgs();
        if (args.Length > 1 && args[0] == "--verify") Verify(args[1..]);
        else if (args.Length > 0) Open(args);
    }

    void Generate()
    {
        seed.ReleaseFocus();
        if (!int.TryParse(seed.Text, out int value) || value <= 0)
        {
            status.Text = "请输入 1 到 2147483647 的种子";
            return;
        }
        string error = radar.Map.Load(value);
        status.Text = error != "" ? error : recording == null ? $"地图预览    ·    种子 {value}" :
            recording.Seed == value ? recording.Info : $"手动地图 {value}    ·    录像种子 {recording.Seed}，位置可能不匹配";
        if (recording?.Network == true) GetNode<CheckButton>("%WorldView").ButtonPressed = true;
        GetNode<CheckButton>("%ShowMap").ButtonPressed = true;
        radar.Display(recording, index, selected);
        radar.Fit();
    }

    async void Open(string[] paths)
    {
        if (loading) return;
        if (paths.Length is < 1 or > 2) { status.Text = "请打开一份录像，或一对 .take 与 .npr"; return; }
        string path = paths[0];
        bool autoPair = GetNode<CheckButton>("%Pair").ButtonPressed;
        loading = true;
        Pause();
        status.Text = "正在索引录像…";
        try
        {
            var next = await Task.Run(() => Recording.Open(path, paths.ElementAtOrDefault(1), autoPair));
            if (IsInsideTree()) Bind(next, path);
        }
        catch (Exception e) { status.Text = "无法打开文件 · " + e.Message; }
        finally { loading = false; }
    }

    void Bind(Recording source, string path)
    {
        Inspect(null);
        recording = source;
        index = pageStart = -1;
        selected = 0;
        ResetInspector();
        title.Text = source.Paired && Path.GetFileNameWithoutExtension(path) == Path.GetFileNameWithoutExtension(source.Companion)
            ? Path.GetFileNameWithoutExtension(path) + "   ·   TAKE + NPR"
            : Path.GetFileName(path) + (source.Paired ? "  +  " + Path.GetFileName(source.Companion) : "");
        title.TooltipText = source.Paired ? path + "\n" + source.Companion : path;
        slider.SetValueNoSignal(0);
        slider.MaxValue = Math.Max(.001, source.Duration);
        zone.Select(source.Network ? 0 : 5);
        radar.Map.Choice = zone.Selected;
        seed.Text = source.Seed?.ToString() ?? "";
        string error = radar.Map.Load(source.Seed);
        status.Text = error != "" ? error : $"{source.Info}    ·    {source.Events.Count:N0} 个事件";
        status.TooltipText = status.Text;
        messages = source.Network || (source.Paired && Path.GetExtension(path).Equals(".npr", StringComparison.OrdinalIgnoreCase));
        switchLog.Visible = source.Paired;
        ConfigureLog();
        events.Source = voice.Source = source;
        events.QueueRedraw();
        events.CursorMs = voice.CursorMs = 0;
        GetNode<CheckButton>("%WorldView").Visible = source.Network;
        GetNode<CheckButton>("%WorldView").ButtonPressed = false;
        GetNode<CheckButton>("%Floor").Visible = GetNode<CheckButton>("%Pickups").Visible = !source.Network;
        GetNode<CheckButton>("%Floor").ButtonPressed = false;
        voice.Visible = listen.Visible = speaker.Visible = GetNode<Label>("%SpeakerTitle").Visible = !source.Network || source.Voices.Count > 0;
        listen.ButtonPressed = false;
        track = null;
        audio.Stream = null;
        speaker.Clear();
        speakers = source.Voices.Keys.Order().ToArray();
        foreach (ulong id in speakers)
            speaker.AddItem(source.SpeakerLabel(id));
        listen.Disabled = speaker.Disabled = speakers.Length == 0;
        if (speakers.Length > 0) SelectSpeaker(0);
        else { speaker.AddItem("无语音"); voice.SetSpeaker(0); }
        players.Clear();
        details.Text = "";
        if (source.Count > 0) ShowAt(0, 0);
        else
        {
            radar.Display(null, 0, 0);
            clock.Text = "无完整消息";
            SetCounts(0, 0, 0);
        }
        radar.Fit();
    }

    void ConfigureLog()
    {
        log.Clear();
        pageStart = messageIndex = -1;
        switchLog.Text = messages ? "查看事件" : "Messages";
        GetNode<Label>("%Section").Text = messages ?
            $"Messages   ·   {recording.Messages.Count:N0} 条   ·   方向 / 会话 / 连接 / Net ID / 通道 / 字节 / 消息类型" :
            "Timeline   ·   紫 角色   蓝 地图   绿 物品   黄 枪线   红 命中与伤害    ·    下轨为选中玩家或 SpeakerToy 的音频";
    }

    void Inspect(Shot shot)
    {
        inspected = shot;
        var button = GetNode<Button>("%Inspect");
        button.Visible = shot != null;
        if (shot != null) button.Text = $"射击参数   ·   {shot.Title}";
    }

    void ShowShot()
    {
        if (inspected == null) return;
        Pause();
        var label = GetNode<RichTextLabel>("%ShotDetails");
        label.Text = inspected.Describe();
        label.ScrollToLine(0);
        GetNode<AcceptDialog>("%ShotDialog").PopupCentered();
    }

    void SelectSpeaker(int row)
    {
        audio.Stop();
        listen.Disabled = row < 0;
        if (row < 0) listen.ButtonPressed = false;
        speaker.Select(row);
        voice.SetSpeaker(row < 0 ? 0 : speakers[row]);
        track = null;
        Sync(true);
    }

    void Sync(bool seek)
    {
        if (!listen.ButtonPressed || speakers.Length == 0) return;
        try
        {
            track ??= new VoiceTrack(recording.Voices[voice.Speaker]);
            if (playing) track.Sync(audio, position, rates[speed.Selected], seek);
        }
        catch (Exception e)
        {
            listen.ButtonPressed = false;
            status.Text = "无法解码语音 · " + e.Message;
        }
    }

    void Select(uint id)
    {
        selected = id;
        SwitchTab(0);
        zone.Select(0);
        radar.Map.Choice = 0;
        GetNode<CheckButton>("%WorldView").ButtonPressed = false;
        int row = Array.IndexOf(speakers, (ulong)id);
        if (speakers.Length > 0 && speaker.Selected != row) SelectSpeaker(row);
        DrawActors();
    }

    void DrawActors()
    {
        var frame = recording.At(index);
        radar.Display(recording, index, selected);
        UpdateInspector(frame);
    }

    public static string Stamp(double ms) => $"{(long)(ms / 60000):00}:{ms / 1000 % 60:00.000}";
    internal static string Describe(ReviewEvent e) => (e.Actor == 0 ? "" : Actor.DisplayId(e.Actor) + "   ") + e.Text;

    void ShowAt(int i, double ms, int exactMessage = -1)
    {
        position = ms;
        slider.SetValueNoSignal(ms);
        events.CursorMs = voice.CursorMs = ms;
        clock.Text = $"   {Stamp(ms)} / {Stamp(recording.Duration)}    {i + 1:N0} / {recording.Count:N0}";
        if (index != i)
        {
            index = i;
            DrawActors();
            int lastShot = Recording.LastAt(recording.Shots, i);
            var shot = lastShot < 0 ? null : recording.Shots[lastShot].Shot;
            if (shot != inspected) Inspect(shot);
        }
        else if (!messages && pageStart >= 0) return;
        int current = i;
        int total = recording.Count;
        if (messages)
        {
            total = recording.Messages.Count;
            current = exactMessage >= 0 ? exactMessage : recording.Network ? i : recording.MessageAt(ms);
            messageIndex = current;
            if (total == 0) return;
        }
        else
        {
            total = recording.Events.Count;
            current = Recording.LastAt(recording.Events, i);
            if (total == 0) return;
        }
        int start = Math.Max(0, current) / 200 * 200;
        if (start != pageStart || log.ItemCount == 0)
        {
            pageStart = start;
            log.Clear();
            for (int j = start; j < Math.Min(start + 200, total); j++)
            {
                if (messages)
                {
                    var m = recording.Messages[j];
                    log.AddItem($"{j + 1}    {Stamp(m.Ms)}    {(m.Incoming ? "入站" : "出站")}    S{m.Session}    C{m.Connection}    #{m.NetId}    CH{m.Channel}    {m.Size} B    {m.Id}    {m.Type}");
                }
                else
                {
                    var e = recording.Events[j];
                    log.AddItem($"{Stamp(e.Ms)}    {Describe(e)}");
                    log.SetItemCustomFgColor(j - start, Timeline.Tint(e.Kind));
                }
            }
        }
        if (current < 0) log.DeselectAll();
        else if (!log.IsSelected(current - start))
        {
            log.Select(current - start);
            log.EnsureCurrentIsVisible();
        }
    }

    void Pause()
    {
        playing = false;
        audio.Stop();
        play.Text = "  播放  ";
    }

    void Toggle()
    {
        if (recording == null || recording.Count == 0 || loading) return;
        if (playing) { Pause(); return; }
        if (position >= recording.Duration) ShowAt(0, 0);
        playing = true;
        play.Text = "  暂停  ";
        Sync(true);
    }

    void Step(int delta)
    {
        if (recording == null || recording.Count == 0 || loading) return;
        if (messages && recording.Messages.Count > 0)
            JumpMessage(Math.Clamp(messageIndex + delta, 0, recording.Messages.Count - 1));
        else Jump(Math.Clamp(index + delta, 0, recording.Count - 1));
    }

    void JumpMessage(int row)
    {
        if (loading) return;
        Pause();
        double ms = recording.Messages[row].Ms;
        ShowAt(recording.Network ? row : recording.Find(ms), ms, row);
    }

    void Jump(int i)
    {
        if (loading) return;
        Pause();
        ShowAt(i, recording.Time(i));
    }

    void Seek(double ms, bool manual)
    {
        if (recording == null || recording.Count == 0 || loading) return;
        ShowAt(recording.Find(ms), ms);
        Sync(manual);
    }

    public override void _Process(double delta)
    {
        if (!playing) return;
        Seek(Math.Min(recording.Duration, position + delta * 1000 * rates[speed.Selected]), false);
        if (position >= recording.Duration) Pause();
    }

    public override void _Input(InputEvent input)
    {
        if (seed.HasFocus() || filter.HasFocus() || picker.Visible || GetNode<AcceptDialog>("%ShotDialog").Visible ||
            input is not InputEventKey { Pressed: true } key) return;
        switch (key.Keycode)
        {
            case Key.Space when !key.Echo: Toggle(); break;
            case Key.Left: Step(-1); break;
            case Key.Right: Step(1); break;
            default: return;
        }
        GetViewport().SetInputAsHandled();
    }

    void Verify(string[] paths)
    {
        int failures = 0;
        foreach (string path in paths)
        {
            try
            {
                var s = new Recording(path);
                Bind(s, path);
                if (s.Seed > 0 && File.Exists(ProjectSettings.GlobalizePath("user://Map15/facility.json")) &&
                    !radar.Map.Available) throw new InvalidDataException(status.Text);
                if (s.Count > 0)
                {
                    Seek(s.Duration / 2, true);
                    for (int mode = 1; mode <= (s.Network ? 1 : 2); mode++)
                    {
                        SwitchTab(mode);
                        UpdateInspector(s.At(index));
                        if (rows.Count != players.ItemCount) throw new InvalidDataException("列表条数异常");
                        foreach (var entry in rows) ShowEntry(entry, s.At(index));
                    }
                    VerifyVariables(s);
                    SwitchTab(0);
                    UpdateInspector(s.At(index));
                    Step(-1);
                    Seek(s.Duration, true);
                    if (index != s.Count - 1) throw new InvalidDataException("Seek failed");
                }
                foreach (var e in s.Events.GroupBy(e => e.Kind).Select(g => g.First())) Jump(e.Index);
                int samples = s.Voices.Values.Sum(p => new VoiceTrack(p).Samples);
                var shots = s.Events.Where(e => e.Kind == Mark.Shot && e.Shot != null).Select(e => e.Shot).ToList();
                foreach (var shot in shots)
                    if (shot.Rays.Count == 0 || shot.Describe().Length == 0) throw new InvalidDataException("Missing shot data");
                GD.Print($"{Path.GetFileName(path)}: {s.Count} entries, {s.Events.Count} events, {samples} voice samples, {s.Voices.Keys.Count(k => k >= Recording.SpeakerBase)} controllers, {shots.Count} shots, {shots.Sum(s => s.Rays.Count)} rays");
                if (!s.Network && File.Exists(Path.ChangeExtension(path, ".npr")))
                {
                    var pair = Recording.Open(path);
                    Bind(pair, path);
                    if (pair.Paired && pair.Messages.Count > 0)
                    {
                        messages = true;
                        ConfigureLog();
                        JumpMessage(pair.Messages.Count / 2);
                        if (index != pair.Find(position) || log.ItemCount == 0) throw new InvalidDataException("消息定位失败");
                        VerifyVariables(pair);
                        GD.Print($"paired {pair.Messages.Count} messages");
                    }
                }
            }
            catch (Exception e) { GD.PrintErr($"{path}: {e}"); failures++; }
        }
        GetTree().Quit(failures == 0 ? 0 : 1);
    }
}

