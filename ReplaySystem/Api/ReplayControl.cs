using System;
using LabApi.Features.Wrappers;
using UnityEngine;

namespace ReplaySystem
{
    public enum DummyPlaybackMode { RecordedOnly = 0, Damageable = 1 }

    /// <summary>Playback settings. All times are absolute seconds in the source.</summary>
    public sealed class ReplayOptions
    {
        public double StartSeconds { get; set; }
        public double? EndSeconds { get; set; }
        public double Speed { get; set; } = 1;
        public bool AnimationMode { get; set; } = true;
        public bool Restore { get; set; } = true;
        /// <summary>Allow effects on live players. Damage and deaths are never rolled back.</summary>
        public bool LiveFire { get; set; } = true;
        public bool Tracers { get; set; }
        /// <summary>Restart the round on seed mismatch. Defaults to using current terrain.</summary>
        public bool ResetSeed { get; set; }
        public ToyPlaybackMode ToyMode { get; set; }
        public DummyPlaybackMode DummyMode { get; set; }
        public Bounds[] Areas { get; set; }
        /// <summary>Only natural completion, after cleanup. Does not survive a process restart.</summary>
        public Action<int> OnCompleted { get; set; }
    }

    /// <summary>Metadata for a saved take. Areas is null for an unrestricted recording.</summary>
    public sealed class RecordingInfo
    {
        public string Name { get; internal set; }
        public int Seed { get; internal set; }
        public double DurationSeconds { get; internal set; }
        public int FrameCount { get; internal set; }
        public bool Recovered { get; internal set; }
        public bool HasMessages { get; internal set; }
        public Bounds[] Areas { get; internal set; }
        internal RecordingInfo() { }
    }

    /// <summary>Snapshot of one running or queued playback. Re-query to refresh.</summary>
    public sealed class PlaybackInfo
    {
        public int Id { get; internal set; }
        public string Name { get; internal set; }
        public bool ForwardReady { get; internal set; }
        public bool Queued { get; internal set; }
        public double StartSeconds { get; internal set; }
        public double EndSeconds { get; internal set; }
        public double PositionSeconds { get; internal set; }
        public double Speed { get; internal set; }
        public bool Paused { get; internal set; }
        public bool Loop { get; internal set; }
        public bool LiveFire { get; internal set; }
        public bool Tracers { get; internal set; }
        public bool AnimationMode { get; internal set; }
        public DummyPlaybackMode DummyMode { get; internal set; }
        public ToyPlaybackMode ToyMode { get; internal set; }
        public Bounds[] Areas { get; internal set; }
        internal PlaybackInfo() { }
    }

    public static partial class ReplayApi
    {
        public static bool IsReady => Director.Ready;
        public static bool IsIdle => Director.Idle;
        public static string RecordingName => Director.RecordingName;
        public static bool IsRecording => RecordingName != null && !IsIdle;
        public static string[] GetRecordings() => Director.SavedTakes();
        public static RecordingInfo GetRecordingInfo(string name) => Director.ReadInfo(name);
        public static string GetPeers(int id, int page = 1) => Director.PeerList(id, page);
        public static int[] GetPlaybackIds() => Director.PlaybackIds();
        public static bool TryGetPlayback(int id, out PlaybackInfo info) => Director.Inspect(id, out info);
        public static bool Pause(int id) => Director.Edit(id, t => t.Paused = true);
        public static bool Resume(int id) => Director.Edit(id, t => t.Resume());
        public static bool Seek(int id, double seconds) => Director.Edit(id, t => t.Seek(Director.SecondsToMs(seconds)));
        public static bool SetSpeed(int id, double speed) => Director.Edit(id, t => t.SetSpeed(speed));
        public static bool SetLoop(int id, bool loop) => Director.Edit(id, t => t.Loop = loop);
        public static bool SetLiveFire(int id, bool enabled) => Director.EditStage(id, (s,t) => s.LiveFire = enabled);
        public static bool SetTracers(int id, bool enabled) => Director.EditStage(id, (s,t) => s.Tracers = enabled);
        public static bool SetVoice(int id, bool enabled) => Director.EditStage(id, (s,t) => s.ToggleVoice(t, enabled));
        public static bool SetDummyMode(int id, DummyPlaybackMode mode)
        {
            ValidateModes(ToyPlaybackMode.All, (int)mode);
            return Director.EditStage(id, (s,t) => s.DummyMode = (int)mode);
        }
        public static bool IsReplayActor(Player player) => player != null && !player.IsDestroyed && Director.IsActor(player.ReferenceHub);
        /// <summary>Forward supported outgoing NPR effects to an authenticated observer. Use "off" to unsubscribe.</summary>
        public static string Forward(int id, Player observer, string types, int? session = null) =>
            Director.ForwardTo(id, observer, types, session);
        public static string ForwardableMessages => ForwardTrack.Options;
    }
}
