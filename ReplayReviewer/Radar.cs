using Godot;
using System;
using System.Collections.Generic;
using System.Linq;

namespace ReplayReviewer;

internal partial class Radar : Control
{
    Snapshot frame;
    Recording recording;
    int index;
    uint selected;
    byte waypoint;
    Vector2 center;
    float zoom = 5;
    bool autoFit = true;
    public readonly MapLayer Map = new();
    bool Local => waypoint != 0;
    public bool ShowMap = true, Pickups, WorldView, SameFloor;
    float? level;
    public Action<uint> SelectActor;

    static Vector2 Point(Vector3 p) => new(p.X, -p.Z);
    Vector2 WorldPoint(Vector3 p) => Point(p) + (Local ? Vector2.Zero : Map.Offset(p.Y));
    Vector2 Project(Vector2 p) => Size / 2 + (p - center) * zoom;
    bool VisibleHeight(float y) => Local || (Map.Contains(y) && (level == null || Math.Abs(y - level.Value) <= 6));
    IEnumerable<Actor> VisibleActors => frame.Actors.Values.Where(a => a.Pos.HasValue &&
        a.Waypoint == waypoint && VisibleHeight(a.Pos.Value.Y));

    public void Display(Recording source, int i, uint id)
    {
        recording = source;
        index = i;
        selected = id;
        frame = source?.Count > 0 ? source.At(i) : null;
        var focus = frame?.Actors.GetValueOrDefault(id);
        if (Map.Update(frame, focus)) { autoFit = true; Tip(""); }
        level = SameFloor && focus?.Pos is Vector3 pos && Map.Contains(pos.Y) ? pos.Y : null;
        byte wp = WorldView ? (byte)0 : focus?.Pos != null ? focus.Waypoint :
            frame?.Actors.Values.Where(a => a.Pos.HasValue).GroupBy(a => a.Waypoint)
                .OrderByDescending(g => g.Count()).FirstOrDefault()?.Key ?? 0;
        if (wp != waypoint) autoFit = true;
        waypoint = wp;
        if (autoFit && (Local || !ShowMap || !Map.Available || baseKey.Revision != Map.Revision || baseKey.Local != Local))
            Fit();
        else 
            Refresh();
    }

    public void Fit()
    {
        autoFit = true;
        FitBounds();
        Refresh();
    }

    void FitBounds()
    {
        if (Size.X < 1) return;
        if (!Local && ShowMap && Map.Bounds() is Rect2 map)
        {
            center = map.GetCenter();
            zoom = Math.Max(.05f, Math.Min((Size.X - 48) / map.Size.X, (Size.Y - 92) / map.Size.Y));
            return;
        }
        if (frame == null) return;
        var points = VisibleActors.Select(a => WorldPoint(a.Pos.Value)).ToArray();
        if (points.Length == 0) points = frame.World.Values.Where(o => VisibleHeight(o.Pos.Y)).Select(o => WorldPoint(o.Pos)).ToArray();
        if (points.Length == 0) return;
        var bounds = new Rect2(points[0], Vector2.Zero);
        foreach (var p in points) bounds = bounds.Expand(p);
        center = bounds.GetCenter();
        zoom = Math.Clamp(Math.Min(Size.X / (bounds.Size.X + 18), Size.Y / (bounds.Size.Y + 18)), .01f, 30);
    }

    Control grid;
    Node2D rooms, world, ground;
    readonly record struct Target(Vector2 Point, string Tip, MapObject Object = null, uint Actor = 0);
    readonly List<Target> actors = new(), objects = new(), items = new();
    public Action<string> Hover;
    public Action<MapObject> SelectObject;
    public bool Toys = true, OffPlan, Spread = true;
    Vector3? highlight;
    Vector2 press;
    bool down, dragging;
    string lastTip = "";
    (int Revision, float Zoom, bool Show, bool Local) baseKey;
    (object, float?, bool, bool) worldKey;
    (object, float?, bool) groundKey;

    public override void _Ready()
    {
        grid = GetNode<Control>("Grid");
        rooms = GetNode<Node2D>("Rooms");
        world = GetNode<Node2D>("World");
        ground = GetNode<Node2D>("Ground");
        grid.Draw += DrawGrid;
        rooms.Draw += () =>
        {
            if (!Local && ShowMap && Map.Available) Map.Draw(rooms, GetThemeDefaultFont(), p => p * zoom, zoom);
        };
        world.Draw += DrawWorld;
        ground.Draw += () =>
        {
            items.Clear();
            if (frame != null && Pickups && !Local)
                foreach (var obj in frame.Ground.Values) Object(ground, obj, items);
        };
        Resized += () => { if (autoFit) Fit(); else Refresh(); };
        MouseExited += () => Tip("");
    }

    // Layer coordinates are zoomed map coordinates. Pan only changes their common origin.
    public void Refresh()
    {
        if (grid == null) return;
        var origin = Size / 2 - center * zoom;
        rooms.Position = world.Position = ground.Position = origin;
        var key = (Map.Revision, zoom, ShowMap, Local);
        bool changed = baseKey != key;
        if (changed) rooms.QueueRedraw();
        baseKey = key;
        if (changed || worldKey != (frame?.World, level, Toys, OffPlan)) world.QueueRedraw();
        if (changed || groundKey != (frame?.Ground, level, Pickups)) ground.QueueRedraw();
        worldKey = (frame?.World, level, Toys, OffPlan);
        groundKey = (frame?.Ground, level, Pickups);
        grid.QueueRedraw();
        QueueRedraw();
    }

    public void Highlight(Vector3? position)
    {
        if (highlight == position) return;
        highlight = position;
        QueueRedraw();
    }

    public void Locate(Vector3 position)
    {
        autoFit = false;
        center = WorldPoint(position);
        zoom = Math.Max(zoom, 16);
        Refresh();
    }

    void Tip(string text)
    {
        if (lastTip == text) return;
        Hover?.Invoke(lastTip = text);
    }

    Target Hit(Vector2 mouse)
    {
        float best = 14 * 14;
        Target hit = default;
        void Scan(List<Target> list, Vector2 p)
        {
            foreach (var target in list)
            {
                float d = p.DistanceSquaredTo(target.Point);
                if (d > best) continue;
                best = d;
                hit = target;
            }
        }
        var local = mouse - rooms.Position;
        Scan(objects, local);
        Scan(items, local);
        Scan(actors, mouse);
        return hit;
    }

    public override void _GuiInput(InputEvent input)
    {
        if (input is InputEventMouseMotion m)
        {
            if ((m.ButtonMask & MouseButtonMask.Left) == 0) down = dragging = false;
            if (down)
            {
                if (!dragging && m.Position.DistanceSquaredTo(press) < 16) return;
                autoFit = false;
                center -= (dragging ? m.Relative : m.Position - press) / zoom;
                dragging = true;
                Refresh();
                return;
            }
            var hit = Hit(m.Position);
            Tip(hit.Tip ?? (!Local && ShowMap ? Map.Hover(center + (m.Position - Size / 2) / zoom) : ""));
            return;
        }
        if (input is not InputEventMouseButton b) return;
        Tip("");
        if (b.ButtonIndex == MouseButton.Left)
        {
            if (b.Pressed)
            {
                press = b.Position;
                down = !b.DoubleClick;
                dragging = false;
                if (b.DoubleClick) Fit();
            }
            else
            {
                bool click = down && !dragging && b.Position.DistanceSquaredTo(press) < 16;
                down = dragging = false;
                if (!click) return;
                var hit = Hit(b.Position);
                if (hit.Actor != 0) SelectActor?.Invoke(hit.Actor);
                else if (hit.Object != null) SelectObject?.Invoke(hit.Object);
            }
        }
        else if (b.Pressed && b.ButtonIndex is MouseButton.WheelDown or MouseButton.WheelUp)
        {
            autoFit = false;
            float next = Math.Clamp(zoom * (b.ButtonIndex == MouseButton.WheelUp ? 1.25f : .8f), .01f, 160);
            center += (b.Position - Size / 2) * (1 / zoom - 1 / next);
            zoom = next;
            Refresh();
        }
    }

    static string DoorState(MapObject obj) => (obj.Broken ? "损坏" : obj.Open ? "打开" : "关闭") +
        (obj.Locks == 0 ? "" : $" 锁 {obj.Locks}");

    void DrawWorld()
    {
        objects.Clear();
        if (frame == null || Local) return;
        var elevators = new Dictionary<Vector2I, List<MapObject>>();
        foreach (var obj in frame.World.Values)
        {
            if (obj.Kind == Kind.Toy ? !Toys : !ShowMap) continue;
            if (obj.Kind is Kind.Door or Kind.Fixture or Kind.Lift &&
                (!VisibleHeight(obj.Pos.Y) || !OffPlan && !Map.OnPlan(WorldPoint(obj.Pos)))) continue;
            if (obj.Kind == Kind.Lift || obj.Kind == Kind.Door &&
                (obj.Name.Contains("Floor") || obj.Name.Contains("CargoElevator")))
            {
                var key = (Vector2I)(WorldPoint(obj.Pos) * 10).Round();
                if (!elevators.TryGetValue(key, out var stack)) elevators[key] = stack = new();
                stack.Add(obj);
                continue;
            }
            Object(world, obj, objects);
        }
        foreach (var stack in elevators.Values)
        {
            var p = WorldPoint(stack[0].Pos) * zoom;
            float r = Math.Clamp(zoom * 2, 3, 9);
            world.DrawRect(new(p - Vector2.One * r, Vector2.One * r * 2), new Color("21394d"));
            world.DrawRect(new(p - Vector2.One * r, Vector2.One * r * 2), new Color("9ac9ed"), false, 1);
            if (r >= 6) world.DrawString(GetThemeDefaultFont(), p + new Vector2(-6, 5), "↕", fontSize: 13);
            string tip = "电梯   " + string.Join("   ·   ", stack.OrderByDescending(o => o.Pos.Y)
                .Select(o => $"Y {o.Pos.Y:0.#}  " + (o.Kind == Kind.Lift ? "轿厢" : DoorState(o))));
            objects.Add(new(p, tip));
        }
    }

    void Object(CanvasItem canvas, MapObject obj, List<Target> targets)
    {
        if (obj.Kind == Kind.Fixture && Map.Available && zoom < 8) return;
        if (obj.Kind == Kind.Door && zoom < 4 && Map.Available && !obj.Open && !obj.Broken && obj.Locks == 0) return;
        obj = frame.Resolve(obj);
        if (obj == null || obj.Hidden || !VisibleHeight(obj.Pos.Y)) return;
        var p = WorldPoint(obj.Pos) * zoom;
        string tip = $"{obj.Name}  #{obj.Id}   Y {obj.Pos.Y:0.0}";
        float angle = 0;
        if (obj.Rotation.IsNormalized())
        {
            var axis = obj.Rotation * Vector3.Right;
            angle = Point(axis).Angle();
        }
        switch (obj.Kind)
        {
            case Kind.Door:
                tip += "  " + DoorState(obj);
                var c = new Color(obj.Broken ? "7b8186" : obj.Locks != 0 ? "ff7584" : obj.Open ? "48dcad" : "edab65");
                var side = Vector2.Right.Rotated(angle) * Math.Clamp(zoom, 2, 60);
                float gap = obj.Broken ? .72f : 0;
                float width = zoom < 5 ? 1.5f : 3;
                if (obj.Open && !obj.Broken)
                {
                    var blue = obj.Locks == 0 ? new Color("59b6ff") : c;
                    canvas.DrawLine(p - side, p + side, blue, width, true);
                    canvas.DrawCircle(p - side, width, blue);
                    canvas.DrawCircle(p + side, width, blue);
                    break;
                }
                canvas.DrawLine(p - side, p - side * gap, c, width);
                canvas.DrawLine(p + side, p + side * gap, c, width);
                break;
            case Kind.Toy:
                if (obj.Shape < 0)
                {
                    canvas.DrawCircle(p, 5, new Color("b892ef"));
                    canvas.DrawCircle(p, 2, new Color("281733"));
                    break;
                }
                var size = Point(obj.Scale).Abs() * zoom;
                size = size.Clamp(5, 4000);
                canvas.DrawSetTransform(p, angle);
                var material = obj.Material ?? new Color("a173dc70");
                if (obj.Shape is 0 or 1 or 2)
                {
                    canvas.DrawSetTransform(p, angle, size / 2);
                    canvas.DrawCircle(Vector2.Zero, 1, material);
                }
                else
                {
                    canvas.DrawRect(new(-size / 2, size), material);
                    canvas.DrawRect(new(-size / 2, size), new Color("c3a1fb"), false, 1);
                }
                canvas.DrawSetTransform(Vector2.Zero);
                break;
            case Kind.Pickup: canvas.DrawCircle(p, 3, new Color("59b6ff")); break;
            case Kind.Projectile: canvas.DrawCircle(p, 4, new Color("ff8072")); break;
            default: canvas.DrawRect(new(p - Vector2.One * 2, Vector2.One * 4), new Color("61788a")); break;
        }
        targets.Add(new(p, tip, obj));
    }

    void DrawGrid()
    {
        grid.DrawRect(new(Vector2.Zero, Size), new Color("101e2c"));
        float meters = MathF.Pow(2, MathF.Ceiling(MathF.Log2(48 / zoom)));
        float spacing = meters * zoom;
        var origin = Size / 2 - center * zoom;
        var line = new Color("1c3445");
        for (float x = origin.X % spacing; x < Size.X; x += spacing) grid.DrawLine(new(x, 0), new(x, Size.Y), line);
        for (float y = origin.Y % spacing; y < Size.Y; y += spacing) grid.DrawLine(new(0, y), new(Size.X, y), line);
    }

    void DrawSpread(Shot shot)
    {
        if (!shot.HasAim || !VisibleHeight(shot.Origin.Y)) return;
        var start = Project(WorldPoint(shot.Origin));
        var forward = Point(shot.Axis);
        var (half, reach) = shot.PlanView();
        var edge = new Color("54dbc9");
        float radius = reach * zoom;
        if (radius < .5f) return;
        var fill = new Color(edge, .13f);
        if (half >= Mathf.Pi)
        {
            DrawCircle(start, radius, fill);
            DrawArc(start, radius, 0, Mathf.Tau, 80, edge, 1, true);
        }
        else if (radius * half > .05f)
        {
            int n = Mathf.Max(4, Mathf.CeilToInt(half * 32));
            var fan = new Vector2[n + 2];
            fan[0] = start;
            for (int i = 0; i <= n; i++)
                fan[i + 1] = start + Vector2.FromAngle(forward.Angle() + half * (2f * i / n - 1)) * radius;
            DrawColoredPolygon(fan, fill);
            DrawPolyline(fan, edge, 1, true);
            DrawLine(fan[^1], start, edge, 1, true);
        }
        if (!forward.IsZeroApprox())
            DrawDashedLine(start, start + forward * (shot.Range * zoom), new Color(edge, .8f), 1, 5);
    }

    public override void _Draw()
    {
        actors.Clear();
        float meters = MathF.Pow(2, MathF.Ceiling(MathF.Log2(48 / zoom)));
        var font = GetThemeDefaultFont();
        if (frame == null)
        {
            if (Map.Available) DrawString(font, new(12, 22), Map.Legend, modulate: new Color("bdd3e3"));
            else DrawString(font, new(0, Size.Y / 2), "拖入录像文件，或输入种子生成地图", HorizontalAlignment.Center, Size.X, 20, new Color("91b2c6"));
            return;
        }
        if (!Local && highlight is Vector3 focus && VisibleHeight(focus.Y))
            DrawArc(Project(WorldPoint(focus)), 12, 0, Mathf.Tau, 32, new Color("ffeaa6"), 2);
        string latest = null;
        Color latestColor = Colors.White;
        for (int i = Recording.LastAt(recording.Events, index); i >= 0; i--)
        {
            var e = recording.Events[i];
            if (recording.Time(index) - e.Ms > 100) break;
            if (e.Waypoint != waypoint) continue;
            frame.Actors.TryGetValue(e.Actor, out var actor);
            float? height = e.Height ?? actor?.Pos?.Y;
            if (height is float y && !VisibleHeight(y)) continue;
            var color = Timeline.Tint(e.Kind);
            if (e.Kind == Mark.Shot && e.Shot is Shot shot)
            {
                if (Spread) DrawSpread(shot);
                foreach (var ray in shot.Rays)
                {
                    if (!VisibleHeight(ray.Start.Y)) continue;
                    var offset = Map.Offset(ray.Start.Y);
                    var start = Project(Point(ray.Start) + offset);
                    if (ray.Hits.Length == 0)
                        DrawLine(start, Project(Point(ray.Start + ray.Direction * shot.Range) + offset), color, 1.5f, true);
                    foreach (var impact in ray.Hits)
                    {
                        var point = Project(Point(impact) + offset);
                        DrawLine(start, point, color, 2, true);
                        DrawCircle(point, 4, color);
                    }
                }
            }
            if (e.To is Vector2 to)
            {
                var offset = height.HasValue && !Local ? Map.Offset(height.Value) : Vector2.Zero;
                var end = Project(to + offset);
                if (e.From is Vector2 from)
                {
                    if (e.Text.Contains("推算")) DrawDashedLine(Project(from + offset), end, color, 2, 6);
                    else DrawLine(Project(from + offset), end, color, 2, true);
                }
                if (e.Kind is Mark.Hit or Mark.Damage)
                {
                    DrawArc(end, 11, 0, Mathf.Tau, 24, color, 2);
                    if (zoom >= 4) DrawString(font, end + new Vector2(10, 22), e.Text, modulate: color);
                }
            }
            if (latest == null && e.Kind is Mark.Item or Mark.Damage or Mark.Shot or Mark.Hit)
            {
                latest = Main.Describe(e);
                latestColor = color;
            }
        }
        if (latest != null) DrawString(font, new(12, Size.Y - 10), latest, modulate: latestColor);
        var labels = new List<Rect2>();
        foreach (var a in VisibleActors.OrderByDescending(a => a.Id == selected))
        {
            var p = Project(WorldPoint(a.Pos.Value));
            if (p.X < 0 || p.Y < 0 || p.X > Size.X || p.Y > Size.Y) continue;
            var c = Color.FromHsv((a.Id % 10000) * .618034f % 1, .52f, 1);
            float radius = Math.Clamp(zoom, 3, 7);
            DrawLine(p, p + Vector2.Up.Rotated(Mathf.DegToRad(a.Yaw)) * radius * 2.8f, c, 2, true);
            if (a.Role == 31)
            {
                DrawSetTransform(p, Mathf.DegToRad(a.Yaw));
                DrawRect(new(-radius, -radius * 1.6f, radius * 2, radius * 3.2f), c);
                DrawLine(new(-radius, -radius * .8f), new(radius, -radius * .8f), Colors.Black, 2);
                DrawSetTransform(Vector2.Zero);
            }
            else
            {
                if (a.Role == 7)
                {
                    float facing = Mathf.DegToRad(a.Yaw) - Mathf.Pi / 2;
                    DrawArc(p, radius * 3, facing - .6f, facing + .6f, 16, c, 2, true);
                }
                DrawCircle(p, radius, c, antialiased: true);
            }
            if (a.Id == selected) DrawArc(p, radius + 4, 0, Mathf.Tau, 28, Colors.White, 2);
            string label = zoom < 4 ? Actor.DisplayId(a.Id) : $"{Actor.DisplayId(a.Id)}  {a.Name}";
            if (a.Role is 7 or 31) label += a.Role == 7 ? "  079" : "  混沌车";
            float width = font.GetStringSize(label, fontSize: 15).X;
            for (int offset = 0; offset < 6; offset++)
            {
                var at = p + new Vector2(11, -23 + (offset % 2 == 0 ? -offset : offset + 1) * 10);
                if (at.X + width > Size.X) at.X = p.X - 11 - width;
                var rect = new Rect2(at, new Vector2(width, 19));
                if (at.X < 0 || at.Y < 24 || at.Y + 19 > Size.Y - 28 || labels.Any(other => rect.Intersects(other))) continue;
                labels.Add(rect);
                if (offset != 0) DrawLine(p, rect.GetCenter(), new Color(c, .35f));
                DrawRect(rect, new Color("101e2cd0"));
                DrawString(font, at + new Vector2(0, 15), label, fontSize: 15, modulate: c);
                break;
            }
            actors.Add(new(p, a.Label, Actor: a.Id));
        }
        string summary = waypoint == 0 ? $"{Map.Legend}    ·    全图开门 {frame.Open}/{frame.Doors}" :
            $"WP {waypoint} 局部视图    ·    选中其他玩家切换参照点";
        DrawString(font, new(12, 22), $"X →   Z ↑    {meters} m / 格     {summary}", modulate: new Color("bdd3e3"));
    }
}


