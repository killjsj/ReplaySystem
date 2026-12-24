using System;
using System.Linq;
using System.IO;
using LabApi.Features.Wrappers;
using MapGeneration;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        internal static bool Ready => Plugin.Harmony != null && !Idle && !IdleMode.IdleModeActive &&
            !awaitingGeneration && SeedSynchronizer.MapGenerated;
        internal static string RecordingName => recording == null ? null : name;
        internal static string[] SavedTakes() => Plugin.Harmony == null ? Array.Empty<string>() :
            Files().Where(f => f != RecordingName).ToArray();
        internal static RecordingInfo ReadInfo(string key)
        {
            if (Plugin.Harmony == null) throw new InvalidOperationException("ReplaySystem not ready");
            string selected = SelectTake(key);
            if (selected == RecordingName) throw new InvalidOperationException("Take is still recording");
            string path = TakeFile(selected);
            using var take = new Take(path);
            return new RecordingInfo
            {
                Name = selected, Seed = take.Seed, DurationSeconds = take.Duration / 1000d, FrameCount = take.FrameCount,
                Recovered = take.Recovered, Areas = ReplayArea.Limit(take, null)?.Bounds,
                HasMessages = File.Exists(Path.ChangeExtension(path, ".npr"))
            };
        }

        internal static string PeerList(int id, int page)
        {
            var p = playing.Find(x => x.Id == id) ?? throw new ArgumentException("Unknown playback ID", nameof(id));
            if (p.Stage.Area != null) throw new InvalidOperationException("Raw indexing requires unrestricted playback.");
            return p.Forward.Peers(page);
        }

        internal static int[] PlaybackIds() => playing.Select(p => p.Id)
            .Concat(queued == null ? Array.Empty<int>() : new[] { queued.Id }).ToArray();

        internal static int SecondsToMs(double seconds)
        {
            if (!(seconds >= 0 && seconds <= int.MaxValue / 1000d)) throw new ArgumentOutOfRangeException(nameof(seconds));
            return (int)Math.Round(seconds * 1000);
        }

        internal static bool Inspect(int id, out PlaybackInfo info)
        {
            info = null;
            var p = playing.Find(x => x.Id == id);
            if (p == null && queued?.Id != id) return false;
            var t = p?.Timeline ?? queued.Range;
            info = new PlaybackInfo
            {
                ForwardReady = p?.Forward.Ready == true,
                Id = id, Name = p?.Name ?? queued.Name, Queued = p == null,
                StartSeconds = t.Start / 1000d, EndSeconds = t.End / 1000d, PositionSeconds = t.Position / 1000d,
                Paused = t.Paused || Idle || p == null, Speed = t.Speed, Loop = t.Loop,
                LiveFire = p?.Stage.LiveFire ?? queued.LiveFire, AnimationMode = p?.Stage.Animation ?? queued.Animation,
                Tracers = p?.Stage.Tracers ?? queued.Tracers,
                DummyMode = (DummyPlaybackMode)(p?.Stage.DummyMode ?? queued.DummyMode),
                ToyMode = p?.Stage.ToyMode ?? queued.ToyMode, Areas = (p == null ? queued.Area : p.Stage.Area)?.Bounds
            };
            return true;
        }

        internal static bool Edit(int id, Action<Timeline> edit) => EditStage(id, (_, t) => edit(t));
        internal static bool EditStage(int id, Action<Stage, Timeline> edit)
        {
            var p = playing.Find(x => x.Id == id);
            if (p == null) return false;
            edit(p.Stage, p.Timeline);
            return true;
        }

        internal static string ForwardTo(int id, Player player, string selection, int? session)
        {
            var p = playing.Find(x => x.Id == id) ?? throw new ArgumentException("Unknown playback ID", nameof(id));
            if (p.Stage.Area != null) throw new InvalidOperationException("Raw forwarding requires unrestricted playback.");
            if (string.IsNullOrWhiteSpace(selection)) throw new ArgumentException("Missing message types", nameof(selection));
            return p.Forward.Select(player?.ConnectionToClient, selection, session);
        }
    }
}
