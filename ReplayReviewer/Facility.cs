using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Godot;

namespace ReplayReviewer;

// Local import contains the prefab order, spawn weights, glyphs and icon references.
// Keep generation independent of Godot scene nodes for server comparison tests.
internal sealed class Facility
{
    internal sealed record Prefab(string Label, int Name, int Shape, int Zone, string Icon,
        int Min, int Max, float Weight, float Adjacent, bool Special);
    internal sealed record Cell(int X, int Z, int Shape, int[] Specific, float[] Angles);
    internal sealed record Zone(int Id, float Height, float X, float Z, float Turn, Prefab[] Rooms, Cell[][] Atlases);
    internal sealed record Room(Prefab Type, Vector2 Center, float Height, float Angle)
    {
        public Vector2 Size => Type.Zone == 4 ? new(84.16f, 127.66f) : new(15, 15);
        public string Title => Type.Label.Replace("LCZ_", "").Replace("HCZ_", "").Replace("EZ_", "").Replace('_', ' ');
    }

    public readonly List<Room> Rooms = new();
    public readonly int Seed;
    public Facility(string manifest, int seed)
    {
        Seed = seed;
        var zones = JsonSerializer.Deserialize<Zone[]>(File.ReadAllBytes(manifest));
        var random = new Random(seed);
        Vector2 checkpoint = default;
        foreach (var zone in zones)
        {
            if (zone.Id == 4)
            {
                // 079's surface sprite has fixed world bounds independent of the prefab origin.
                Rooms.Add(new(zone.Rooms.Single(), new(-4.37f, 2.81f), zone.Height, 0));
                continue;
            }

            // Consume one draw per rotation (even a singleton), then shuffle. Changing
            // this order changes all subsequent room picks, including other zones.
            var cells = zone.Atlases[random.Next(zone.Atlases.Length)]
                .Select(c => (Cell: c, Angle: c.Angles[random.Next(c.Angles.Length)])).ToArray();
            var offset = new Vector2(zone.X, -zone.Z);
            if (zone.Id is 2 or 3)
            {
                var pair = cells.Where(p => p.Cell.Shape == 2 && p.Cell.Specific.Contains(13)).ToArray();
                if (pair.Length != 2) throw new InvalidDataException("缺少 HCZ / EZ 检查点");
                var middle = (Center(pair[0].Cell) + Center(pair[1].Cell)) / 2;
                if (zone.Id == 2) checkpoint = middle;
                else offset += checkpoint - middle;
            }
            for (int i = cells.Length - 1; i > 0; i--)
            {
                int j = random.Next(i + 1);
                (cells[i], cells[j]) = (cells[j], cells[i]);
            }
            var used = new int[zone.Rooms.Length];
            var placed = new Dictionary<(int, int), int>();
            var pool = new List<(int Index, float Cumulative)>();
            foreach (var (cell, angle) in cells)
            {
                int selected = -1;
                float total = 0;
                pool.Clear();
                for (int i = 0; i < zone.Rooms.Length; i++)
                {
                    var candidate = zone.Rooms[i];
                    if (candidate.Special != (cell.Specific.Length > 0) ||
                        (candidate.Special && !cell.Specific.Contains(candidate.Name)) ||
                        candidate.Shape != cell.Shape || used[i] >= candidate.Max) continue;
                    if (used[i] < candidate.Min) { selected = i; break; }

                    float weight = candidate.Weight;
                    foreach (var (dx, dz) in Neighbors)
                        if (placed.TryGetValue((cell.X + dx, cell.Z + dz), out int neighbor) && neighbor == i)
                            weight *= candidate.Adjacent;
                    total += weight;
                    pool.Add((i, total));
                }
                if (selected < 0)
                {
                    if (total <= 0) throw new InvalidDataException($"房间规则不匹配 {zone.Id}/{cell.X}/{cell.Z}");
                    double roll = random.NextDouble() * total;
                    selected = pool.First(x => roll <= x.Cumulative).Index;
                }
                used[selected]++;
                placed.Add((cell.X, cell.Z), selected);
                Rooms.Add(new(zone.Rooms[selected], Center(cell) + offset, zone.Height, (angle + zone.Turn) % 360));
            }
        }
    }
    static readonly (int, int)[] Neighbors = [(0,1), (0,-1), (1,0), (-1,0)];
    static Vector2 Center(Cell c) => new(c.X * 15, -c.Z * 15);
}
