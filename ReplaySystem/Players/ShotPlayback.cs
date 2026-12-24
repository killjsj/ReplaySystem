using System;
using System.Collections.Generic;
using System.IO;
using DrawableLine;
using InventorySystem.Items;
using LabApi.Features.Wrappers;
using Mirror;
using UnityEngine;

namespace ReplaySystem
{
    // A server frame may contain several trigger pulls, barrels and pellets.
    // Only original rays feed the game hit test. Recorded victims and damage
    // are diagnostic information, never instructions to hurt a player.
    internal sealed class ShotPlayback
    {
        internal sealed class Shot
        {
            public uint Sequence;
            public ushort Serial;
            public ItemType Weapon;
            public Dummy Shooter;
            public float Range;
            public readonly List<Ray> Rays = new();
            public bool Used;
        }

        readonly List<Shot> shots = new();
        public bool Visible;
        public int Drawn, Replayed;

        public Shot Next(ushort serial, Dummy actor, ItemType weapon)
        {
            foreach (var shot in shots)
            {
                if (shot.Used || shot.Serial != serial || shot.Shooter != actor || shot.Weapon != weapon) continue;
                shot.Used = true;
                Replayed += shot.Rays.Count;
                return shot;
            }
            return null;
        }

        public void Read(ArraySegment<byte> data, Dictionary<uint, Dummy> actors, ReplayArea area)
        {
            shots.Clear();
            if (data.Count == 0) return;
            using var r = NetworkReaderPool.Get(data);
            Shot shot = null;
            while (r.Remaining > 0)
            {
                byte kind = r.ReadByte();
                uint sequence = r.ReadUInt();
                if (kind == 0)
                {
                    r.ReadBytesSegment(14); // attacker, target, amount, firearm, hitbox
                    continue;
                }
                if (kind == 2)
                {
                    actors.TryGetValue(r.ReadUInt(), out var actor);
                    r.ReadInt(); // timestamp
                    shot = new Shot { Sequence = sequence, Serial = r.ReadUShort(), Weapon = (ItemType)r.ReadInt(), Shooter = actor };
                    r.ReadBytesSegment(12); // attachments, primary target, barrel
                    r.ReadString();
                    r.ReadString();
                    r.ReadBytesSegment(40); // camera pose, damage and penetration
                    shot.Range = r.ReadFloat() + r.ReadFloat();
                    r.ReadBytesSegment(17); // inaccuracy, spread and hitbox multipliers
                    shots.Add(shot);
                    continue;
                }
                if (kind != 1 || shot == null || sequence != shot.Sequence)
                    throw new InvalidDataException("Unexpected shot record");
                var start = r.ReadVector3();
                var direction = r.ReadVector3();
                int hits = r.ReadUShort();
                float distance = hits == 0 ? shot.Range : 0;
                for (int i = 0; i < hits; i++)
                    distance = Mathf.Max(distance, Vector3.Distance(start, r.ReadVector3()));
                if (shot.Shooter == null || shot.Shooter.IsDestroyed || area?.Contains(start) == false ||
                    !(start.sqrMagnitude < 1e12f) || !(Mathf.Abs(direction.sqrMagnitude - 1) < .01f)) continue;
                var ray = new Ray(start, direction);
                shot.Rays.Add(ray);
                if (!Visible || !(distance > 0 && distance < 1e6f)) continue;
                if (area != null) distance = area.ClipRay(ray, distance);
                if (distance <= 0) continue;
                NetworkServer.SendToReady(new DrawableLineMessage(.45f, Color.yellow,
                    new[] { start, ray.GetPoint(distance) }));
                Drawn++;
            }
        }
    }
}
