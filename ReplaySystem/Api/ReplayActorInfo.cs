using LabApi.Features.Wrappers;
using PlayerRoles;
using PlayerStatsSystem;
using UnityEngine;

namespace ReplaySystem
{
    /// <summary>Recorded values at the currently presented frame. IDs belong to the original session.</summary>
    public sealed class ReplayActorInfo
    {
        public int PlaybackId { get; internal set; }
        public string Recording { get; internal set; }
        public uint NetId { get; internal set; }
        public int? PlayerId { get; internal set; }
        public string SyncedUserId { get; internal set; }
        public string Nickname { get; internal set; }
        public string Badge { get; internal set; }
        public RoleTypeId Role { get; internal set; }
        public Vector3 Position { get; internal set; }
        public float? Health { get; internal set; }
        public float? ArtificialHealth { get; internal set; }
        public float? HumeShield { get; internal set; }
        public AdminFlags? Flags { get; internal set; }
        internal ReplayActorInfo() { }
    }

    public static partial class ReplayApi
    {
        public static bool TryGetActorInfo(Player actor, out ReplayActorInfo info) => Director.ActorInfo(actor, out info);
    }
}
