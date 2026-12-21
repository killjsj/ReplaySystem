using Godot;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ReplayReviewer;

internal sealed class MapLayer
{
    readonly Dictionary<string, ImageTexture> textures = new();
    readonly Dictionary<string, Bitmap> masks = new();
    public int Revision { get; private set; }
    Facility map;
    int floor = 1;
    readonly Dictionary<int, Vector2> offsets = new();
    readonly Dictionary<int, Rect2> panels = new();
    public int Choice;
    public bool Available => map != null;
    public bool Overview => floor == 5 && Available;
    public Vector2 Offset(float height) => Overview ? offsets.GetValueOrDefault(Floor(height)) : Vector2.Zero;
    public string Legend => floor switch
    {
        1 => "LCZ   轻收容区", 2 => "HCZ   重收容区   /   EZ   入口区",
        3 => "SZ   地表", 5 => "设施全图", _ => "其他区域"
    };
    public IEnumerable<Facility.Room> Rooms => map == null ? [] :
        map.Rooms.Where(r => Contains(r.Height));
    public static int Floor(float y) => y switch { >= 200 => 3, >= 50 => 1, >= -200 and < -35 => 2, _ => 4 };
    public bool Contains(float y) => Overview ? Floor(y) != 4 : Floor(y) == floor;

    public string Load(int? seed)
    {
        coverage.Clear();
        Revision++;
        floor = 1;
        if (seed == null || seed <= 0) { map = null; return ""; }
        if (map?.Seed == seed) return "";
        map = null;
        string folder = ProjectSettings.GlobalizePath("user://Map15");
        var manifest = Path.Combine(folder, "facility.json");
        if (!File.Exists(manifest)) return "缺少本机地图资源，请运行 Tools/ReviewerMap/ImportMap.ps1";
        try
        {
            var next = new Facility(manifest, seed.Value);
            foreach (var room in next.Rooms)
            {
                var name = Path.GetFileName(room.Type.Icon);
                if (textures.ContainsKey(name)) continue;
                using var image = Image.LoadFromFile(Path.Combine(folder, name));
                if (image == null || image.IsEmpty()) throw new InvalidDataException(name);
                var mask = new Bitmap();
                mask.CreateFromImageAlpha(image, .1f);
                masks[name] = mask;
                image.GenerateMipmaps();
                textures[name] = ImageTexture.CreateFromImage(image);
            }
            panels.Clear();
            offsets.Clear();
            float left = 0;
            foreach (var group in next.Rooms.GroupBy(r => Floor(r.Height)).OrderBy(g => g.Key))
            {
                var rect = group.Select(r => new Rect2(r.Center - r.Size / 2, r.Size)).Aggregate((a,b) => a.Merge(b));
                offsets[group.Key] = new Vector2(left - rect.Position.X, -rect.GetCenter().Y);
                panels[group.Key] = new Rect2(rect.Position + offsets[group.Key], rect.Size);
                left += rect.Size.X + 25;
            }
            map = next;
            return "";
        }
        catch (Exception ex) { return "地图导入异常 · " + ex.Message; }
    }

    public bool Update(Snapshot frame, Actor focus)
    {
        int next = Choice == 5 && !Available ? 0 : Choice;
        if (next == 0)
        {
            if (focus?.Pos is Vector3 p) next = Floor(p.Y);
            else next = frame?.Actors.Values.Where(a => a.Pos != null && a.Waypoint == 0)
                .GroupBy(a => Floor(a.Pos.Value.Y)).OrderByDescending(g => g.Count())
                .Select(g => g.Key).FirstOrDefault() ?? 0;
        }
        if (next == 0 || floor == next) return false;
        coverage.Clear();
        Revision++;
        floor = next;
        return true;
    }

    public Rect2? Bounds()
    {
        Rect2? bounds = null;
        foreach (var room in Rooms)
        {
            var rect = new Rect2(room.Center + Offset(room.Height) - room.Size / 2, room.Size);
            bounds = bounds?.Merge(rect) ?? rect;
        }
        return bounds;
    }

    public void Draw(CanvasItem canvas, Font font, Func<Vector2, Vector2> project, float zoom)
    {
        if (Overview)
            foreach (var (id, rect) in panels)
            {
                string title = id switch { 1 => "LCZ", 2 => "HCZ   /   EZ", _ => "SZ" };
                var p = project(rect.Position);
                canvas.DrawString(font, p - new Vector2(0, 7), title, HorizontalAlignment.Center,
                    rect.Size.X * zoom, 13, new Color("8bb4ce"));
            }
        foreach (var room in Rooms)
        {
            var center = project(room.Center + Offset(room.Height));
            var size = room.Size * zoom;
            var texture = textures[Path.GetFileName(room.Type.Icon)];
            var tint = new Color(room.Type.Zone switch
            {
                1 => "65bcb4", 2 => "789fc2", 3 => "c8a774", _ => "8aafbe"
            });
            canvas.DrawSetTransform(center, Mathf.DegToRad(room.Angle));
            canvas.DrawTextureRect(texture, new(-size / 2, size), false, new Color(tint, .72f));
            canvas.DrawSetTransform(Vector2.Zero);
            if (room.Type.Name == 0 || room.Type.Zone == 4 || size.X < 25) continue;
            string label = room.Title.Split('_', ' ')[0];
            if (label is "ChkpA" or "ChkpB" or "ChkpC") label = "CP-" + label[^1];
            if (label == "ClassDSpawn") label = "D";
            if (label == "EZ" || label == "HCZ") label = "CP";
            int px = Math.Clamp((int)size.X / 4, 10, 15);
            var textSize = font.GetStringSize(label, fontSize: px);
            if (textSize.X > size.X - 3) continue;
            var at = center + new Vector2(-textSize.X / 2, px * .35f);
            canvas.DrawStringOutline(font, at, label, fontSize: px, size: 4, modulate: new Color("0c2232"));
            canvas.DrawString(font, at, label, fontSize: px, modulate: new Color("f3fbff"));
        }
    }

    readonly Dictionary<Vector2, bool> coverage = new();
    public bool OnPlan(Vector2 point)
    {
        if (!Available || floor == 4) return true;
        if (coverage.TryGetValue(point, out var match)) return match;
        // Door origins can lie just inside a seam between two 079 sprites.
        bool result = RoomAt(point) != null ||
            RoomAt(point + Vector2.Right * .75f) != null || RoomAt(point - Vector2.Right * .75f) != null ||
            RoomAt(point + Vector2.Down * .75f) != null || RoomAt(point - Vector2.Down * .75f) != null;
        if (coverage.Count >= 8192) coverage.Clear();
        return coverage[point] = result;
    }

    public string Hover(Vector2 point)
    {
        var room = RoomAt(point);
        return room == null ? "" : $"{room.Title}    ·    {room.Angle:0}°    ·    X {room.Center.X:0.#}  Z {-room.Center.Y:0.#}";
    }

    Facility.Room RoomAt(Vector2 point)
    {
        foreach (var room in Rooms)
        {
            var delta = point - (room.Center + Offset(room.Height));
            if (Math.Abs(delta.X) > room.Size.X / 2 || Math.Abs(delta.Y) > room.Size.Y / 2) continue;
            var uv = delta.Rotated(-Mathf.DegToRad(room.Angle)) / room.Size + Vector2.One * .5f;
            if (uv.X < 0 || uv.Y < 0 || uv.X >= 1 || uv.Y >= 1) continue;
            var mask = masks[Path.GetFileName(room.Type.Icon)];
            if (mask.GetBitv((Vector2I)(uv * mask.GetSize())))
                return room;
        }
        return null;
    }
}
