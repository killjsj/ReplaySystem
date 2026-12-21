using System;
using System.Reflection;
using System.Collections.Generic;
using HarmonyLib;
using InventorySystem.Items.Pickups;
using InventorySystem.Items.ThrowableProjectiles;
using Mirror;
using PlayerRoles;
using PlayerStatsSystem;
using Footprinting;
using RelativePositioning;
using UnityEngine;

namespace ReplaySystem
{
    // The first bounce is predicted locally and never appears in a public RPC.
    // Snapshot it and the server's lookahead without dequeuing or rerunning physics.
    internal static class Scp018Track
    {
        static readonly FieldInfo Previous = AccessTools.Field(typeof(Scp018Physics), "_prevBounce");
        static readonly FieldInfo Next = AccessTools.Field(typeof(Scp018Physics), "_nextBounce");
        static readonly FieldInfo Queue = AccessTools.Field(typeof(Scp018Physics), "_buffer");
        static readonly FieldInfo Buffer = AccessTools.Field(Queue.FieldType, "_buffer");
        static readonly FieldInfo Oldest = AccessTools.Field(Queue.FieldType, "_oldestItem");
        static readonly FieldInfo Newest = AccessTools.Field(Queue.FieldType, "_newestItem");
        static readonly FieldInfo Time = AccessTools.Field(Next.FieldType, "Time");
        static readonly FieldInfo Point = AccessTools.Field(Next.FieldType, "RelPos");
        static readonly FieldInfo Vertical = AccessTools.Field(Next.FieldType, "VerticalSpeed");
        static readonly Func<Scp018Projectile, bool> IgnoreFriendlyFire =
            AccessTools.MethodDelegate<Func<Scp018Projectile, bool>>(AccessTools.PropertyGetter(typeof(Scp018Projectile), "IgnoreFriendlyFire"));
        const string Method = "System.Void InventorySystem.Items.ThrowableProjectiles.Scp018Projectile::SendPhysicsModuleRpc(System.ArraySegment`1<System.Byte>)";
        internal static readonly ushort Hash = unchecked((ushort)Mirror.Extensions.GetStableHashCode(Method));

        internal static void Write(NetworkWriter w, Scp018Projectile ball)
        {
            w.WriteUInt(ball.netId);
            if (!(ball.PhysicsModule is Scp018Physics physics))
            {
                w.WriteBool(false);
                var body = (ball.PhysicsModule as PickupStandardPhysics)?.Rb;
                w.WriteVector3(body == null ? Vector3.zero : body.linearVelocity);
                w.WriteVector3(body == null ? Vector3.zero : body.angularVelocity);
                return;
            }
            w.WriteBool(true);
            w.WriteVector3(ball.RecreatedVelocity);
            w.WriteUInt(ball.PreviousOwner.NetId);
            w.WriteBool(IgnoreFriendlyFire(ball));
            w.WriteFloat(ball.CurrentDamage);
            w.WriteDouble((double)Time.GetValue(Previous.GetValue(physics)));
            var queue = Queue.GetValue(physics);
            var array = (Array)Buffer.GetValue(queue);
            long start = (long)Oldest.GetValue(queue) + 1, end = (long)Newest.GetValue(queue);
            int offset = w.Position;
            w.WriteUShort(0);
            ushort count = 0;
            bool Add(object bounce)
            {
                var point = ((RelativePosition)Point.GetValue(bounce)).Position;
                if (Director.RecordingArea?.Contains(point) == false) return false;
                w.WriteDouble((double)Time.GetValue(bounce));
                w.WriteVector3(point);
                w.WriteFloat((float)Vertical.GetValue(bounce));
                count++;
                return true;
            }
            if (Add(Next.GetValue(physics)))
                for (long i = start; i <= end && i - start < array.Length && count < ushort.MaxValue; i++)
                    if (!Add(array.GetValue((int)(i % array.Length)))) break;
            int finish = w.Position;
            w.Position = offset;
            w.WriteUShort(count);
            w.Position = finish;
        }

        internal static void Send(NetworkConnectionToClient conn, uint id, byte slot, NetworkWriter prediction)
        {
            using var payload = NetworkWriterPool.Get();
            payload.WriteArraySegmentAndSize(prediction.ToArraySegment());
            conn.Send(new RpcMessage { netId = id, componentIndex = slot, functionHash = Hash, payload = payload.ToArraySegment() });
        }
    }
    internal sealed partial class WorldStage
    {
        internal bool ResetBalls;
        int ballHits;

        sealed class Flyby
        {
            public int Frame = -1;
            public double Bounce;
            public Vector3 Position;
            public readonly HashSet<uint> Hit = new();
        }

        // Use the stock hitbox and damage handler. No live projectile or collision with the map.
        static class BallDamage
        {
            internal static readonly AccessTools.FieldRef<Scp018Projectile, float> Radius =
                AccessTools.FieldRefAccess<Scp018Projectile, float>("_flybyHitregRadius");
            internal static readonly AccessTools.FieldRef<Scp018Projectile, float> ScpMultiplier =
                AccessTools.FieldRefAccess<Scp018Projectile, float>("_scpDamageMultiplier");
            internal static readonly Action<Scp018DamageHandler, Footprint> SetOwner =
                AccessTools.MethodDelegate<Action<Scp018DamageHandler, Footprint>>(AccessTools.PropertySetter(typeof(Scp018DamageHandler), "Attacker"));
            internal static readonly FieldInfo Velocity = AccessTools.Field(typeof(Scp018DamageHandler), "_ballImpactVelocity");
            internal static readonly FieldInfo Logs = AccessTools.Field(typeof(Scp018DamageHandler), "_serverLogsText");
        }

        void Sweep(Binding link, int frame, double bounce, Vector3 position, Vector3 velocity, uint attacker,
            bool ignoreFF, float damage, bool liveFire)
        {
            var flight = link.Flight ??= new Flyby();
            if (flight.Frame == frame) return;
            var from = flight.Position;
            bool consecutive = flight.Frame >= 0 && frame == flight.Frame + 1;
            if (!consecutive || flight.Bounce != bounce) flight.Hit.Clear();
            flight.Frame = frame;
            flight.Position = position;
            flight.Bounce = bounce;
            if (!liveFire || !consecutive || !(damage > 0 && damage <= 1e5f) || (position - from).sqrMagnitude > 10000) return;
            var prefab = link.Model.GetComponent<Scp018Projectile>();
            ReferenceHub.TryGetHubNetID(attacker, out var owner);
            var footprint = new Footprint(owner);
            foreach (var col in Physics.OverlapCapsule(from, position, BallDamage.Radius(prefab), LayerMask.GetMask("Hitbox")))
            {
                if (!col.TryGetComponent<HitboxIdentity>(out var box) || !PlayerImpacts.Eligible(box.TargetHub) ||
                    Area?.Contains(box.TargetHub) == false || !flight.Hit.Add(box.NetworkId)) continue;
                float amount = box.TargetHub.IsSCP() ? damage * BallDamage.ScpMultiplier(prefab) : damage;
                var handler = new Scp018DamageHandler(prefab, amount, ignoreFF);
                BallDamage.SetOwner(handler, footprint);
                BallDamage.Velocity.SetValue(handler, velocity);
                BallDamage.Logs.SetValue(handler, "Replay SCP-018 thrown by: " + footprint.Nickname);
                if (box.Damage(amount, handler, position)) ballHits++;
            }
        }

        int bounceMessages;

        sealed class BallCursor
        {
            public double Last = double.NegativeInfinity, Scheduled;
            public byte Order;
            public int Frame = -1;
        }

        readonly HashSet<uint> ballLayouts = new();
        bool IsBall(WorldSnapshot state) => ballLayouts.Contains(state.Layout);

        internal void PlayBalls(ArraySegment<byte> data, IdentityMap map, int frame, double elapsed, double speed, bool liveFire)
        {
            ResetBalls = false;
            if (data.Count == 0) return;
            using var r = NetworkReaderPool.Get(data);
            using var w = NetworkWriterPool.Get();
            double clock = NetworkTime.time;
            while (r.Remaining > 0)
            {
                uint recorded = r.ReadUInt();
                bool active = r.ReadBool();
                var velocity = r.ReadVector3();
                var angular = active ? Vector3.zero : r.ReadVector3();
                uint owner = active ? map.Remap(r.ReadUInt()) : 0;
                bool ignoreFF = active && r.ReadBool();
                float damage = active ? r.ReadFloat() : 0;
                double bounce = active ? r.ReadDouble() : 0;
                int count = active ? r.ReadUShort() : 0;
                var points = r.ReadBytesSegment(count * 24);
                if (!bindings.TryGetValue(recorded, out var link) || link.BallViews == null ||
                    !cursor.Objects.TryGetValue(recorded, out var state) || state.Hidden) continue;
                if (active) Sweep(link, frame, bounce, state.WorldPosition, velocity, owner, ignoreFF, damage, liveFire);
                foreach (var pair in link.Views)
                {
                    if (pair.Value == null) continue;
                    var conn = pair.Key;
                    if (!link.BallViews.TryGetValue(conn, out var view))
                        link.BallViews[conn] = view = new BallCursor();
                    if (view.Frame == frame) continue;
                    view.Frame = frame;
                    if (!active || speed <= 0 || double.IsNegativeInfinity(view.Last))
                    {
                        var relative = new RelativePosition(state.WorldPosition);
                        w.Position = 0;
                        w.WriteByte(view.Order++);
                        w.WriteRelativePosition(relative);
                        w.WriteLowPrecisionQuaternion(new LowPrecisionQuaternion(
                            WaypointBase.GetRelativeRotation(relative.WaypointId, state.Rotation)));
                        if (speed > 0)
                        {
                            w.WriteVector3(velocity * (float)Math.Min(speed, 100));
                            w.WriteVector3(angular * (float)Math.Min(speed, 100));
                        }
                        Scp018Track.Send(conn, link.Id, (byte)link.BallSlot, w);
                        if (!active || speed <= 0) continue;
                    }
                    using var p = NetworkReaderPool.Get(points);
                    while (p.Remaining > 0)
                    {
                        double at = p.ReadDouble();
                        var position = p.ReadVector3();
                        float vertical = p.ReadFloat();
                        if (at <= view.Last) continue;
                        if (Area?.Contains(position) == false) break;
                        var relative = new RelativePosition(position);
                        double delay = (at - map.Time - elapsed) / speed;
                        if (relative.WaypointId == 0 || !(delay > 0 && delay < 86400) || !(Math.Abs(vertical) < 1e5)) continue;
                        w.Position = 0;
                        // Keep the original intervals when several samples are presented in one server tick.
                        double scheduled = double.IsNegativeInfinity(view.Last) ? clock + delay :
                            view.Scheduled + (at - view.Last) / speed;
                        if (scheduled <= clock) scheduled = clock + delay;
                        scheduled = Math.Max(Math.Max(scheduled, clock + .005), view.Scheduled + .0001);
                        w.WriteDouble(scheduled);
                        w.WriteRelativePosition(relative);
                        w.WriteFloat(vertical * (float)Math.Min(speed, 100));
                        if (w.Position != 19) continue;
                        Scp018Track.Send(conn, link.Id, (byte)link.BallSlot, w);
                        view.Last = at;
                        view.Scheduled = scheduled;
                        bounceMessages++;
                    }
                }
            }
        }
    }
}
