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
    public Vector3 Origin => origin;
    public Vector3 Axis => direction.Normalized();

    // RandomizeRay samples a vector in a unit ball and applies Z-X-Y Euler
    // rotations. On the straight path in angle space the largest eigenvalue
    // of the rotation metric is 1 + |sin(x)|. Bound the angular travel, rather
    // than treating the configured inaccuracy as an exact circular cutoff.
    public float ConeDegrees
    {
        get
        {
            var a = Mathf.Abs(total);
            var upper = a * Mathf.Sqrt(1 + Mathf.Sin(Mathf.DegToRad(Mathf.Min(a, 90))));
            return Mathf.Min(180, upper + Mathf.Abs(spread));
        }
    }
    public bool HasAim => Axis.IsFinite() && !Axis.IsZeroApprox() && origin.IsFinite() &&
        Range > 0 && float.IsFinite(Range) && float.IsFinite(ConeDegrees);
    public float Deviation(Vector3 ray) => Mathf.RadToDeg(Axis.AngleTo(ray));
    public float RadiusAt(float depth) => depth * Mathf.Tan(Mathf.DegToRad(ConeDegrees));
    public string EstimateNote => module == "MultiBarrelHitscan" ? "仅基础散布，未计各枪管的位置和方向偏移" :
        spread != 0 ? "霰弹按单位模板估算，录像未保存弹丸模板" :
        module == "DisruptorHitregModule" ? "仅射线方向，未计球形检测半径" : "按开枪时的总散布估算";

    // Project the cone onto the XZ map. Steep shots occupy a wider range
    // of azimuths. Once the cone includes a pole it can point in any azimuth.
    public (float HalfAngle, float Reach) PlanView()
    {
        float angle = Mathf.DegToRad(ConeDegrees);
        float pitch = Mathf.Asin(Mathf.Clamp(Mathf.Abs(Axis.Y), 0, 1));
        float reach = Range * Mathf.Cos(Mathf.Max(0, pitch - angle));
        float half = pitch + angle >= Mathf.Pi / 2 ? Mathf.Pi :
            Mathf.Asin(Mathf.Clamp(Mathf.Sin(angle) / Mathf.Cos(pitch), 0, 1));
        return (half, reach);
    }

    // Angular offsets on the inspection target. Unity's forward axis is +Z.
    public Vector2 Offset(Vector3 ray)
    {
        var right = Vector3.Up.Cross(Axis).Normalized();
        if (right.IsZeroApprox()) right = Vector3.Right;
        var up = Axis.Cross(right);
        var offset = new Vector2(right.Dot(ray), -up.Dot(ray));
        if (offset.IsZeroApprox()) return Axis.Dot(ray) < 0 ? Vector2.Right * 180 : Vector2.Zero;
        return offset.Normalized() * Deviation(ray);
    }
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
        if (HasAim)
        {
            text.AppendLine($"估算半角 {ConeDegrees:0.###}°   {EstimateNote}");
            if (ConeDegrees < 90)
            {
                float depth = Mathf.Min(10, Range * Mathf.Cos(Mathf.DegToRad(ConeDegrees)));
                text.AppendLine($"沿瞄准轴 {depth:0.##} m 处的散布半径约 {RadiusAt(depth) * 100:0.##} cm");
            }
            text.AppendLine("范围未考虑墙体和目标遮挡，不能单凭偏离判定作弊。");
        }
        foreach (string hit in Damage) text.AppendLine(hit);
        text.AppendLine($"瞄准起点 {origin}\n瞄准方向 {direction}");
        int n = 0;
        foreach (var ray in Rays)
        {
            string angle = HasAim ? $"   偏角 {Deviation(ray.Direction):0.###}°" : "";
            text.AppendLine($"射线 {++n}{angle}   起点 {ray.Start}\n方向 {ray.Direction}");
            if (ray.Hits.Length == 0) text.AppendLine("无碰撞记录");
            foreach (var p in ray.Hits) text.AppendLine($"落点 {p}   {ray.Start.DistanceTo(p):0.00} m");
        }
        return text.ToString();
    }
}
