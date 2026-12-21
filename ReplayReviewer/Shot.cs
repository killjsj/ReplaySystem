using System.Collections.Generic;
using System.Text;
using Godot;

namespace ReplayReviewer;

// ITMA tag 2. A shot owns every prescan ray (including misses) and damage report
// bearing its sequence number. PrimaryTarget is the aim hint, not a confirmed hit.
internal sealed class Shot(Wire r)
{
    public readonly uint Sequence = r.ReadUInt32(), Shooter = r.ReadUInt32();
    public readonly int Time = r.ReadInt32();
    public readonly ushort Serial = r.ReadUInt16();
    public readonly int Type = r.ReadInt32();
    readonly uint attachments = r.ReadUInt32(), primary = r.ReadUInt32();
    readonly int barrel = r.ReadInt32();
    readonly string module = r.Text(), shotEvent = r.Text();
    readonly Vector3 origin = r.Vec(), direction = r.Vec();
    readonly float baseDamage = r.Float(), damage = r.Float(), basePen = r.Float(), penetration = r.Float();
    readonly float full = r.Float(), falloff = r.Float();
    readonly float basic = r.Float(), bullet = r.Float(), total = r.Float(), spread = r.Float();
    readonly bool multipliers = r.ReadBoolean();
    public readonly List<(Vector3 Start, Vector3 Direction, Vector3[] Hits)> Rays = new();
    public readonly List<string> Damage = new();
    public float Range => full + falloff;
    public string Title => $"射击 {Sequence}   {TakePreview.Item(Type)} #{Serial}";

    public string Describe()
    {
        var text = new StringBuilder($"{Title}   ·   {Time} ms\n射手 #{Shooter}   预选目标 #{primary}   枪管 {barrel}\n");
        text.AppendLine($"{module} / {shotEvent}");
        text.AppendLine($"配件 0x{attachments:X8}   部位倍率 {(multipliers ? "开" : "关")}");
        text.AppendLine($"伤害 {baseDamage:0.###} → {damage:0.###}   穿透 {basePen:0.###} → {penetration:0.###}");
        text.AppendLine($"全伤 {full:0.##} m   衰减 {falloff:0.##} m");
        text.AppendLine($"散布 基础 {basic:0.###}°   弹丸 {bullet:0.###}°   合计 {total:0.###}°");
        if (spread != 0) text.AppendLine($"霰弹扩散 {spread:0.###}");
        foreach (string hit in Damage) text.AppendLine(hit);
        text.AppendLine($"瞄准起点 {origin}\n瞄准方向 {direction}");
        int n = 0;
        foreach (var ray in Rays)
        {
            text.AppendLine($"射线 {++n}   起点 {ray.Start}\n方向 {ray.Direction}");
            if (ray.Hits.Length == 0) text.AppendLine("无碰撞记录");
            foreach (var p in ray.Hits) text.AppendLine($"落点 {p}   {ray.Start.DistanceTo(p):0.00} m");
        }
        return text.ToString();
    }
}
