using System;
using System.Globalization;
using System.Collections.Generic;
using System.Linq;
using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerRoles.FirstPersonControl;
using UnityEngine;

namespace ReplaySystem
{
    // World coordinates, inclusive faces. A null area denotes an unrestricted take.
    internal sealed class ReplayArea
    {
        readonly (Vector3 Min, Vector3 Max)[] boxes;
        internal float[] Coordinates => boxes.SelectMany(b => new[] { b.Min.x, b.Min.y, b.Min.z, b.Max.x, b.Max.y, b.Max.z }).ToArray();
        internal Bounds[] Bounds => boxes.Select(b => new Bounds((b.Min + b.Max) * .5f, b.Max - b.Min)).ToArray();

        public ReplayArea(Vector3 a, Vector3 b) : this(new[] { (Vector3.Min(a,b), Vector3.Max(a,b)) }) { }

        ReplayArea((Vector3 Min, Vector3 Max)[] regions)
        {
            if (regions.Length == 0 || regions.Length > Take.MaxRegions)
                throw new ArgumentException("Expected 1 to " + Take.MaxRegions + " nonempty areas.");
            foreach (var (a,b) in regions)
                if (!(a.sqrMagnitude < 1e12f && b.sqrMagnitude < 1e12f && a.x < b.x && a.y < b.y && a.z < b.z))
                    throw new ArgumentException("Area requires finite corners with positive width, height and depth.");
            boxes = regions;
        }

        internal static ReplayArea From(Bounds[] bounds) => bounds == null ? null :
            new ReplayArea(bounds.Select(b => (b.min, b.max)).ToArray());

        public static ReplayArea Limit(Take take, ReplayArea requested)
        {
            var v = take.Region;
            if (v == null) return requested;
            var result = new HashSet<(Vector3, Vector3)>();
            for (int i = 0; i < v.Length; i += 6)
            {
                var a = new Vector3(v[i], v[i+1], v[i+2]);
                var b = new Vector3(v[i+3], v[i+4], v[i+5]);
                if (requested == null) { result.Add((a,b)); continue; }
                foreach (var box in requested.boxes)
                {
                    var min = Vector3.Max(a, box.Min);
                    var max = Vector3.Min(b, box.Max);
                    if (min.x < max.x && min.y < max.y && min.z < max.z) result.Add((min,max));
                    if (result.Count > Take.MaxRegions) throw new ArgumentException("Too many area intersections.");
                }
            }
            if (result.Count == 0) throw new ArgumentException("Area outside recording.");
            return new ReplayArea(result.ToArray());
        }

        public static ReplayArea Parse(ref string[] args, int maxArgs)
        {
            int at = args.Length;
            while (at >= 7 && args[at-7].Equals("area", StringComparison.OrdinalIgnoreCase)) at -= 7;
            if (at > maxArgs) throw new ArgumentException("Expected [area x1 y1 z1 x2 y2 z2] ...");
            if (at == args.Length) return null;
            var parts = args;
            float F(int i) => float.Parse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            Vector3 Point(int i) => new Vector3(F(i), F(i+1), F(i+2));
            var result = new List<(Vector3, Vector3)>();
            for (int i = at; i < args.Length; i += 7)
            {
                var a = Point(i+1);
                var b = Point(i+4);
                result.Add((Vector3.Min(a,b), Vector3.Max(a,b)));
            }
            Array.Resize(ref args, at);
            return new ReplayArea(result.ToArray());
        }

        public bool Contains(Vector3 p)
        {
            foreach (var (a,b) in boxes)
                if (p.x >= a.x && p.x <= b.x && p.y >= a.y && p.y <= b.y && p.z >= a.z && p.z <= b.z) return true;
            return false;
        }

        // Stop at the first gap in the union, including overlapping boxes.
        public float ClipRay(Ray ray, float length)
        {
            float end = 0;
            var intervals = new List<(float Start, float End)>();
            foreach (var (min, max) in boxes)
            {
                float lo = 0, hi = length;
                for (int i = 0; i < 3; i++)
                {
                    float p = ray.origin[i], d = ray.direction[i];
                    if (d == 0)
                    {
                        if (p < min[i] || p > max[i]) { hi = -1; break; }
                        continue;
                    }
                    float a = (min[i] - p) / d, b = (max[i] - p) / d;
                    lo = Mathf.Max(lo, Mathf.Min(a, b));
                    hi = Mathf.Min(hi, Mathf.Max(a, b));
                }
                if (lo <= hi) intervals.Add((lo, hi));
            }
            intervals.Sort();
            foreach (var interval in intervals)
            {
                if (interval.Start > end) break;
                end = Mathf.Max(end, interval.End);
            }
            return end;
        }

        public bool Contains(ReferenceHub hub)
        {
            if (hub == null) return false;
            var p = Player.Get(hub);
            if (p == null) return false;
            return p.RoleBase is IFpcRole role ? role.FpcModule.ModuleReady && Contains(role.FpcModule.Position) :
                StageWriter.TryPose(p, out var pos, out _) && Contains(pos);
        }

        public bool OwnsItem(ushort serial)
        {
            foreach (var p in Player.List)
                if (!p.IsDestroyed && !p.IsHost && !p.IsPrefab && p.Inventory.UserInventory.Items.ContainsKey(serial))
                    return Contains(p.ReferenceHub);
            return false;
        }

        public override string ToString() => string.Concat(boxes.Select(b => FormattableString.Invariant(
            $" area {b.Min.x:R} {b.Min.y:R} {b.Min.z:R} {b.Max.x:R} {b.Max.y:R} {b.Max.z:R}")));
    }
}
