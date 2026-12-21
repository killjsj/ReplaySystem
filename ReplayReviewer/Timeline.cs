using Godot;
using System;
using System.Collections.Generic;

namespace ReplayReviewer;

internal partial class Timeline : Control
{
    public Recording Source;
    public ulong Speaker;
    public bool Voice;
    public Action<int> Jump;
    double cursorMs;
    ColorRect cursor;
    public override void _Ready()
    {
        cursor = GetNode<ColorRect>("Cursor");
        Resized += () => CursorMs = cursorMs;
    }
    public double CursorMs
    {
        set
        {
            cursorMs = value;
            cursor.Visible = Source != null;
            if (Source != null) cursor.Position = new(Math.Clamp(X(value), 0, Math.Max(0, Size.X - 2)), 0);
        }
    }
    readonly List<(int Start, int End)> ranges = new();
    public static Color Tint(Mark mark) => new(mark switch
    {
        Mark.Shot => "ffc865", Mark.Hit or Mark.Damage => "ff727e",
        Mark.World => "83adff", Mark.Role => "be98f8", _ => "55dec3"
    });

    public void SetSpeaker(ulong id)
    {
        Speaker = id;
        ranges.Clear();
        if (Source != null && Source.Voices.TryGetValue(id, out var packets))
            foreach (var p in packets)
            {
                if (ranges.Count == 0 || p.Ms - ranges[^1].End > 140) ranges.Add((p.Ms, p.Ms + 10));
                else ranges[^1] = (ranges[^1].Start, p.Ms + 10);
            }
        QueueRedraw();
    }

    float X(double ms) => (float)(ms / Math.Max(1, Source.Duration) * Size.X);
    public override void _Draw()
    {
        DrawRect(new(Vector2.Zero, Size), new Color("152738"));
        if (Source == null) return;
        for (int i = 1; i < 20; i++)
            DrawLine(new(Size.X * i / 20, 0), new(Size.X * i / 20, Size.Y), new Color("304459"));
        if (Voice)
        {
            foreach (var range in ranges)
                DrawRect(new(X(range.Start), 4, Math.Max(3, X(range.End) - X(range.Start)), Size.Y - 8), new Color("58e5c5"));
            if (ranges.Count == 0)
                DrawString(GetThemeDefaultFont(), new(8, 19), "无语音", fontSize: 13);
        }
        else
            foreach (var e in Source.Events)
            {
                float top = e.Kind switch { Mark.World or Mark.Role => 0, Mark.Item => 9, _ => 18 };
                DrawRect(new(X(e.Ms), top, 3, 9), Tint(e.Kind));
            }
    }

    public override void _GuiInput(InputEvent input)
    {
        if (Source == null || Source.Count == 0 || input is not InputEventMouse mouse) return;
        double t = Math.Clamp(mouse.Position.X / Size.X, 0, 1) * Source.Duration;
        double nearest = 7 * Source.Duration / Size.X;
        int index = Source.Find(t);
        string tip = Main.Stamp(t);
        if (Voice)
        {
            foreach (var range in ranges)
                if (Math.Abs(range.Start - t) <= nearest || (range.Start <= t && t <= range.End))
                {
                    index = Source.Find(Math.Max(0, range.Start - 100));
                    tip = $"{Source.SpeakerLabel(Speaker)}   {Main.Stamp(range.Start)} – {Main.Stamp(range.End)}";
                    break;
                }
        }
        else
            foreach (var e in Source.Events)
            {
                double delta = Math.Abs(e.Ms - t);
                if (delta > nearest) continue;
                nearest = delta;
                index = e.Index;
                tip = $"{Main.Stamp(e.Ms)}   {e.Text}";
            }
        TooltipText = tip;
        if (input is InputEventMouseButton { Pressed: true, ButtonIndex: MouseButton.Left }) Jump?.Invoke(index);
    }
}

