using System;
using System.Collections.Generic;
using Mirror;
using PlayerRoles.FirstPersonControl;
using PlayerRoles.FirstPersonControl.NetworkMessages;
using RelativePositioning;
using UnityEngine;

namespace ReplaySystem
{
    // Decode only the server's outgoing FPC format. Invoking the game's
    // FpcPositionMessage reader would apply the packet to live hubs.
    internal struct Motion
    {
        public Vector3 Position;
        public float Yaw, Pitch;
        public byte Flags;

        static readonly Dictionary<uint, Motion> Samples = new();
        static int batch = -1;
        static int receivers;

        public static void Clear()
        {
            Samples.Clear();
            batch = -1;
        }

        public static Motion From(FirstPersonMovementModule module) => new()
        {
            Position = module.Position,
            Yaw = module.MouseLook.CurrentHorizontal,
            Pitch = module.MouseLook.CurrentVertical,
            Flags = (byte)((int)module.SyncMovementState | (module.IsGrounded ? 128 : 0))
        };

        public static Motion Get(uint id, FirstPersonMovementModule module) =>
            Samples.TryGetValue(id, out var sample) ? sample : From(module);

        public static void Observe(ArraySegment<byte> packet)
        {
            int id = packet.Array[packet.Offset] | (packet.Array[packet.Offset + 1] << 8);
            if (id != NetworkMessages.GetId<FpcPositionMessage>()) return;
            int frame = Time.frameCount;
            if (batch != frame)
            {
                Samples.Clear();
                batch = frame;
                receivers = 0;
            }
            // Two distinct views usually cover both senders. Hidden players
            // are filled from authoritative state when the take is written.
            if (++receivers > 2) return;
            using var reader = NetworkReaderPool.Get(packet);
            reader.ReadUShort();
            int count = reader.ReadUShort();
            for (int i = 0; i < count; i++)
            {
                int player = reader.ReadRecyclablePlayerId().Value;
                byte flags = reader.ReadByte();
                bool moved = (flags & 64) != 0, turned = (flags & 32) != 0;
                var relative = moved ? reader.ReadRelativePosition() : default;
                ushort h = 0, v = 0;
                if (turned)
                {
                    h = reader.ReadUShort();
                    v = reader.ReadUShort();
                }
                if (!ReferenceHub.TryGetHub(player, out var hub) ||
                    !(hub.roleManager.CurrentRole is IFpcRole role)) continue;
                var f = role.FpcModule;
                if (!f.ModuleReady) continue;
                if (!Samples.TryGetValue(hub.netId, out var sample)) sample = From(f);
                sample.Flags = (byte)(flags & 159);
                if (moved) sample.Position = relative.Position;
                if (turned)
                {
                    byte waypoint = moved ? relative.WaypointId : f.RelativePosition.WaypointId;
                    sample.Yaw = WaypointBase.GetWorldRotation(waypoint,
                        Quaternion.Euler(0, h * (360f / 65535), 0)).eulerAngles.y;
                    sample.Pitch = v * (176f / 65535) - 88f;
                }
                Samples[hub.netId] = sample;
            }
        }
    }
}
