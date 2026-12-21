using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using LabApi.Features.Console;
using LabApi.Events.Arguments.ServerEvents;
using LabApi.Features.Wrappers;
using MapGeneration;
using Mirror;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        static readonly Stopwatch Clock = new();
        static string directory, legacy, name;
        static Take recording;
        internal static ReplayArea RecordingArea { get; private set; }
        internal static ReplayArea ActorArea(ReferenceHub h) => playing.FirstOrDefault(p => p.Stage.Owns(h))?.Stage.Area;
        static readonly List<Playback> playing = new();
        static Playback focus;
        static int nextId;

        sealed class Playback : IDisposable
        {
            public readonly int Id;
            public readonly string Name;
            public readonly Take Source;
            public readonly Stage Stage;
            public readonly ForwardTrack Forward;
            public Timeline Timeline;
            public Action<int> Completed;
            public bool ApiOwned;
            readonly Stopwatch clock = new();
            double last;
            long appliedSeek;

            public Playback(string name, Take take, Timeline range, Door[] scene, bool matches, bool animation, int reservedId, ToyPlaybackMode toyMode, ReplayArea area)
            {
                Id = reservedId == 0 ? ++nextId : reservedId;
                nextId = Math.Max(nextId, Id);
                Name = name;
                Source = take;
                Timeline = range;
                string raw = Path.ChangeExtension(TakeFile(name), ".npr");
                Stage = new Stage(scene, matches, take, !animation && !Playing, $"@{Id} {name}", raw, animation, toyMode, area);
                Forward = new ForwardTrack(raw);
            }

            public void Restart(Timeline range)
            {
                Timeline = range;
                Stage.Restart();
                Forward.Restart();
                last = 0;
                appliedSeek = 0;
                clock.Reset();
            }

            public void Suspend() => clock.Stop();

            public void Tick()
            {
                double now = clock.Elapsed.TotalMilliseconds;
                // Present an explicit seek at its exact timestamp before advancing.
                // Otherwise the previous tick's elapsed time is counted after
                // the jump, while the first post-seek frame suppresses events.
                bool seeking = Timeline.Seeks != appliedSeek;
                double elapsed = seeking ? 0 : now - last;
                // While filming at ordinary rates, a slow server frame must
                // not discard an entire burst via Stage's catch-up guard.
                // A 500 ms slice contains at most 11 samples at 20 Hz.
                if (recording != null && !Timeline.Paused && !Timeline.Loop &&
                    Timeline.Speed > 0 && Timeline.Speed <= 4)
                    elapsed = Math.Min(elapsed, 500 / Timeline.Speed);
                Timeline.Advance(elapsed);
                Stage.Apply(Source, Timeline);
                Forward.Tick(Timeline, seeking);
                appliedSeek = Timeline.Seeks;
                last = seeking ? clock.Elapsed.TotalMilliseconds : last + elapsed;
                if (!Idle && !clock.IsRunning) clock.Start();
            }

            public void Dispose()
            {
                Forward.Dispose();
                try { Stage.Dispose(); }
                finally { Source.Dispose(); }
            }
        }

        internal static bool Replaying(PlayerRoles.Subroutines.SubroutineBase ability)
        {
            foreach (var playback in playing)
                if (playback.Stage.Actions.Owns(ability)) return true;
            return false;
        }

        internal static bool Playing => playing.Any(p => p.Stage.Primary);
        internal static bool IsActor(ReferenceHub hub) => playing.Any(p => p.Stage.Owns(hub));
        internal static bool Tracking => recording != null || playing.Count != 0;
        static ItemCapture inventory;
        internal static WorldCapture World => Idle ? null : inventory?.World;
        static RpcTrack activeEvents;
        internal static RpcTrack Events { get => Idle ? null : activeEvents; private set => activeEvents = value; }
        static ActionCapture activeActions;
        internal static ActionCapture Actions { get => Idle ? null : activeActions; private set => activeActions = value; }
        static VoiceCapture activeVoice;
        internal static VoiceCapture Voice { get => Idle ? null : activeVoice; private set => activeVoice = value; }
        internal static int Elapsed => (int)Clock.ElapsedMilliseconds;
        static Door[] doors;
        static int due;
        static bool auto, awaitingGeneration;

        static string NewName() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid();

        internal static void Arm(bool restarting)
        {
            SetIdle(IdleMode.IdleModeActive);
            directory = Path.Combine(LabApi.Loader.Features.Paths.PathManager.Configs.FullName, "ReplaySystem", "Replays");
            legacy = Path.Combine(LabApi.Loader.Features.Paths.PathManager.AppData.FullName, "ReplaySystem");
            Directory.CreateDirectory(directory);
            name = NewName();
            awaitingGeneration = restarting;
            auto = true;
        }

        static string Pending => Path.Combine(directory, "next-" + Server.Port + ".txt");

        internal static void Generating(MapGeneratingEventArgs args)
        {
            try
            {
                if (!args.IsAllowed || !File.Exists(Pending)) return;
                string selected = File.ReadLines(Pending).First().Trim();
                if (!Files().Contains(selected)) return;
                using var take = new Take(TakeFile(selected));
                args.Seed = take.Seed;
                Logger.Info($"Prepared {selected}, seed {take.Seed}");
            }
            catch (Exception e) { Logger.Error(e.ToString()); }
        }

        internal static void Generated(MapGeneratedEventArgs args)
        {
            awaitingGeneration = false;
            try
            {
                if (!File.Exists(Pending)) return;
                string[] lines = File.ReadAllLines(Pending);
                string selected = lines.First().Trim();
                if (!Files().Contains(selected)) return;
                using var take = new Take(TakeFile(selected));
                if (args.Seed != take.Seed)
                {
                    if (queued != null) Logger.Warn($"Animation @{queued.Id} could not start on seed {args.Seed}");
                    return;
                }
                if (lines.Length > 1 && lines[1].StartsWith("animation1 ", StringComparison.Ordinal))
                    ReadAnimationRequest(selected, lines[1], take.Duration);
                else File.Delete(Pending);
            }
            catch (Exception e) { Logger.Error(e.ToString()); }
            finally
            {
                // Another plugin can override the requested seed or a pending file
                // can be removed. Never leave an unstartable instance marked active.
                if (!queuedReady) queued = null;
            }
        }

        static void Begin(ReplayArea area = null)
        {
            if (Idle || IdleMode.IdleModeActive) throw new InvalidOperationException("Server is idle");
            if (!SeedSynchronizer.MapGenerated) throw new InvalidOperationException("Map not ready");
            doors = Stage.Doors();
            var path = Path.Combine(directory, name);
            Clock.Restart();
            if (area == null) Plugin.BeginPackets(path + ".npr", Clock);
            try { recording = new Take(path + ".take", SeedSynchronizer.Seed, Stage.Layout(doors), area?.Coordinates); RecordingArea = area; }
            catch { Plugin.StopPackets(); throw; }
            inventory = new ItemCapture();
            Events = new RpcTrack();
            Voice = new VoiceCapture();
            Actions = new ActionCapture();
            auto = false;
            // Existing clients may never receive another spawn or a dirty baseline.
            // Commit the snapshot before control returns to the caller of Record.
            try { Capture(0); }
            catch { FinishRecording(); throw; }
        }

        internal static void Stop()
        {
            StopRecording();
            StopPlaying();
        }

        internal static void StopRecording()
        {
            auto = false;
            if (recording != null && !Idle && SeedSynchronizer.MapGenerated)
            {
                try { Capture(Math.Max(recording.Duration + 1, (int)Clock.ElapsedMilliseconds)); }
                catch (Exception error) { Logger.Error(error.ToString()); }
            }
            FinishRecording();
        }

        static void FinishRecording()
        {
            WorldCapture.Dirty.Clear();
            Events = null;
            Voice = null;
            Actions = null;
            inventory = null;
            Motion.Clear();
            Plugin.StopPackets();
            Clock.Reset();
            var oldRecording = recording;
            recording = null;
            RecordingArea = null;
            doors = null;
            try { oldRecording?.Dispose(); }
            catch (Exception e) { Logger.Error("Could not finish take: " + e); }
        }

        static void StopPlaying()
        {
            while (playing.Count > 0) Close(playing[playing.Count - 1]);
        }

        static void Close(Playback playback)
        {
            bool primary = playback.Stage.Primary;
            try { playback.Dispose(); }
            catch (Exception e) { Logger.Error($"Replay @{playback.Id} cleanup: {e}"); }
            playing.Remove(playback);
            if (focus == playback) focus = playing.LastOrDefault();
            if (primary) playing.FirstOrDefault(p => !p.Stage.Animation)?.Stage.Promote();
        }

        internal static void Observe(ArraySegment<byte> packet)
        {
            if (recording == null) return;
            try { Motion.Observe(packet); }
            catch (Exception error)
            {
                Motion.Clear();
                Logger.Error(error.ToString());
            }
        }

        static void Capture(int now)
        {
            using var w = NetworkWriterPool.Get();
            StageWriter.Write(w, doors);
            inventory.Write(w, Events, Voice);
            recording.Append(now, w.ToArraySegment());
            Motion.Clear();
            due = now + 50;
        }

        internal static bool Idle { get; private set; }

        internal static void SetIdle(bool idle)
        {
            if (Idle == idle) return;
            Idle = idle;
            if (idle)
            {
                Clock.Stop();
                foreach (var p in playing) p.Suspend();
                Motion.Clear();
            }
            else if (recording != null)
            {
                due = 0;
                Clock.Start();
            }
        }

        internal static void Tick()
        {
            SetIdle(IdleMode.IdleModeActive);
            if (Idle) return;
            if (queuedReady && SeedSynchronizer.MapGenerated && !awaitingGeneration) ResumeAnimation();
            // Advance every playback at server frame rate. The recorder samples
            // the resulting scene separately, including the actors just posed.
            for (int i = 0; !Idle && i < playing.Count;)
            {
                var playback = playing[i];
                try
                {
                    playback.Tick();
                    if (playback.Timeline.Finished)
                    {
                        Close(playback);
                        try { playback.Completed?.Invoke(playback.Id); }
                        catch (Exception error) { Logger.Error($"Replay completion @{playback.Id}: {error}"); }
                    }
                    else i++;
                }
                catch (Exception e)
                {
                    Logger.Error($"Replay @{playback.Id} {playback.Name}: {e}");
                    playback.Stage.RestoreOnStop = true;
                    Close(playback);
                }
            }

            try
            {
                if (Idle) return;
                if (auto && !awaitingGeneration && SeedSynchronizer.MapGenerated)
                {
                    Begin();
                    return;
                }
                if (recording == null) return;
                int now = checked((int)Clock.ElapsedMilliseconds);
                if (now >= due) Capture(now);
            }
            catch (Exception error)
            {
                Logger.Error("Replay recording: " + error);
                StopRecording();
            }
        }

        static string TakeFile(string key)
        {
            string path = Path.Combine(directory, key + ".take");
            return File.Exists(path) ? path : Path.Combine(legacy, key + ".take");
        }

        static string[] Files() => Directory.GetFiles(directory, "*.take")
            .Concat(Directory.Exists(legacy) ? Directory.GetFiles(legacy, "*.take") : Array.Empty<string>())
            .OrderByDescending(File.GetLastWriteTimeUtc).Select(Path.GetFileNameWithoutExtension).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        static string SelectTake(string key)
        {
            var files = Files();
            // "last" must still find yesterday's take when automatic recording starts on boot.
            if (key == "last")
                return files.FirstOrDefault(f => recording == null || f != name)
                    ?? throw new ArgumentException("No saved take yet. Stop the current take first.");
            return files.FirstOrDefault(f => string.Equals(f, key, StringComparison.Ordinal))
                ?? throw new ArgumentException("Unknown take");
        }

        internal static void Record(string label, ReplayArea area = null)
        {
            if (Idle || IdleMode.IdleModeActive) throw new InvalidOperationException("Server is idle");
            if (awaitingGeneration || !SeedSynchronizer.MapGenerated) throw new InvalidOperationException("Map not ready");
            if (Plugin.Harmony == null) throw new InvalidOperationException("ReplaySystem not ready");
            if (label.Length == 0 || label.Length > 64 || label == "last" || label == "off" ||
                label.Any(c => !char.IsLetterOrDigit(c) && c != '-' && c != '_'))
                throw new ArgumentException("Use 1-64 letters, digits, underscores or hyphens. Names last and off are reserved");
            string path = Path.Combine(directory, label);
            if (File.Exists(TakeFile(label)) || File.Exists(path + ".npr"))
                throw new IOException("Name already used. Choose another take name.");
            StopRecording();
            name = label;
            Begin(area);
        }

        static string ListTakes(int page)
        {
            const int size = 15;
            var names = Files();
            int pages = Math.Max(1, (names.Length + size - 1) / size);
            if (page < 1 || page > pages) throw new ArgumentOutOfRangeException(nameof(page));
            return $"Takes {page}/{pages}\n" + string.Join("\n", names.Skip((page - 1) * size).Take(size)
                .Select(f => recording != null && name == f ? f + " (recording)" : f));
        }

        static int Milliseconds(string value) => checked((int)Math.Round(
            double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture) * 1000));

        static void PrepareSeed(string selected)
        {
            if (queued != null) throw new InvalidOperationException("An animation is waiting for a map change");
            File.WriteAllText(Pending, selected);
        }

        static string Describe(string requested, bool prepare)
        {
            if (prepare && requested == "off")
            {
                File.Delete(Pending);
                queued = null;
                queuedReady = false;
                return "Preparation cleared";
            }
            string selected = SelectTake(requested);
            if (recording != null && selected == name)
            {
                if (prepare) throw new InvalidOperationException("Stop this take before preparing it");
                return RecordingStatus() + " seed=" + recording.Seed;
            }
            using var take = new Take(TakeFile(selected));
            bool ready = !awaitingGeneration && SeedSynchronizer.MapGenerated;
            bool same = ready && take.Seed == SeedSynchronizer.Seed;
            if (prepare) PrepareSeed(selected);
            var info = $"{selected} seed={take.Seed} duration={take.Duration / 1000.0:F3}s recovered={take.Recovered}{ReplayArea.Limit(take, null)}";
            if (!ready) return info + (prepare ? " | Seed prepared for next map generation." : " | Map not ready.");
            if (same) return info + " | Same seed. Play now without restarting." +
                (prepare ? " Seed also prepared for next map generation." : "");
            return info + $" | Current seed={SeedSynchronizer.Seed}. Round restart required." +
                (prepare ? $" Seed prepared. After restart use replay play {selected}." : "");
        }

        static Timeline Range(string[] args, int duration)
        {
            int start = args.Length >= 3 ? Milliseconds(args[1]) : 0;
            int end = args.Length >= 3 ? Milliseconds(args[2]) : duration;
            var range = new Timeline(start, end, duration);
            if (args.Length == 2 || args.Length == 4)
                range.SetSpeed(double.Parse(args[args.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture));
            return range;
        }

        internal static bool HasPlayback(int id) => queued?.Id == id || playing.Any(p => p.Id == id);

        internal static bool StopPlayback(int id)
        {
            if (queued?.Id == id)
            {
                File.Delete(Pending);
                queued = null;
                queuedReady = false;
                return true;
            }
            var target = playing.Find(p => p.Id == id);
            if (target == null) return false;
            Close(target);
            return true;
        }

        internal static int StartAnimation(string key, ReplayOptions options, ReplayArea area)
        {
            if (!Ready) throw new InvalidOperationException("ReplaySystem or map not ready, or server idle");
            string selected = SelectTake(key);
            if (recording != null && selected == name) throw new InvalidOperationException("Take is still recording");
            var input = new Take(TakeFile(selected));
            try
            {
                var range = new Timeline(SecondsToMs(options.StartSeconds),
                    options.EndSeconds.HasValue ? SecondsToMs(options.EndSeconds.Value) : input.Duration, input.Duration);
                range.SetSpeed(options.Speed);
                if (input.Seed != SeedSynchronizer.Seed && options.ResetSeed)
                {
                    ReplayArea.Limit(input, area);
                    input.Dispose();
                    return QueueAnimation(selected, range, options.Speed, options.Restore, options.LiveFire, options.AnimationMode,
                        options.OnCompleted, options.ToyMode, (int)options.DummyMode, area);
                }
                var playback = Open(selected, input, range, options.AnimationMode, toyMode: options.ToyMode, area: area);
                playback.Stage.DummyMode = (int)options.DummyMode;
                playback.ApiOwned = true;
                playback.Stage.RestoreOnStop = options.Restore;
                playback.Stage.LiveFire = options.LiveFire;
                playback.Completed = options.OnCompleted;
                return playback.Id;
            }
            catch { input.Dispose(); throw; }
        }

        static Playback Open(string selected, Take input, Timeline range, bool animation = false, int reservedId = 0,
            ToyPlaybackMode toyMode = ToyPlaybackMode.All, ReplayArea area = null)
        {
            area = ReplayArea.Limit(input, area);
            var scene = animation ? Array.Empty<Door>() : Stage.Doors();
            bool matches = animation || input.Layout == 0 || input.Layout == Stage.Layout(scene);
            // Opening a saved source must not close the output take.
            var playback = new Playback(selected, input, range, scene, matches, animation, reservedId, toyMode, area);
            playing.Add(playback);
            focus = playback;
            return playback;
        }

        static void Play(string[] args, bool duplicate)
        {
            if (Idle || IdleMode.IdleModeActive) throw new InvalidOperationException("Server is idle");
            if (awaitingGeneration || !SeedSynchronizer.MapGenerated) throw new InvalidOperationException("Map not ready");
            var area = ReplayArea.Parse(ref args, 4);
            if (args.Length == 0) throw new ArgumentException("Missing recording name");
            string selected = SelectTake(args[0]);
            if (recording != null && selected == name)
                throw new InvalidOperationException("Take is still recording. Use replay stop record first.");
            var existing = duplicate ? null : playing.LastOrDefault(p => !p.ApiOwned && p.Name == selected &&
                p.Stage.Area?.ToString() == ReplayArea.Limit(p.Source, area)?.ToString());
            if (existing != null)
            {
                existing.Restart(Range(args, existing.Source.Duration));
                focus = existing;
                return;
            }
            var input = new Take(TakeFile(selected));
            try
            {
                var range = Range(args, input.Duration);
                if (input.Seed != SeedSynchronizer.Seed)
                {
                    // Prepare a stable name even for "last". Never abort the current take or restart a live round.
                    PrepareSeed(selected);
                    args[0] = selected;
                    string command = duplicate ? "add" : "play";
                    throw new InvalidOperationException($"Current seed={SeedSynchronizer.Seed}, required seed={input.Seed}. " +
                        $"Seed prepared. Restart the round, then run replay {command} {string.Join(" ", args)}{area}. Cancel with replay prepare off.");
                }
                Open(selected, input, range, area: area);
            }
            catch { input.Dispose(); throw; }
        }

        static string RecordingStatus() =>
            $"Recording {name} {recording.Duration / 1000.0:F2}s {activeEvents.Stats} unresolved={activeEvents.Unresolved} abilities={activeActions.Abilities} models={activeActions.Models} voicePackets={activeVoice.Count}{(Idle ? " idle=True" : "")}{RecordingArea}";

        static string Status(Playback target = null)
        {
            target ??= focus;
            if (target == null) return recording != null ? RecordingStatus() : auto ? "Waiting for map" : "Stopped";
            var timeline = target.Timeline;
            var stage = target.Stage;
            var source = target.Source;
            return $"@{target.Id} {target.Name} primary={stage.Primary} rpclog={stage.Events.LogMappings} {timeline.Position / 1000:F3}s [{timeline.Start / 1000.0:F3}, {timeline.End / 1000.0:F3}] " +
                $"speed={timeline.Speed.ToString("R", CultureInfo.InvariantCulture)} paused={timeline.Paused} loop={timeline.Loop}{(Idle ? " idle=True" : "")} recovered={source.Recovered} " +
                $"seed={source.Seed} animation={stage.Animation} restore={stage.RestoreOnStop} liveFire={stage.LiveFire} dummyMode={stage.DummyMode} toyMode={stage.ToyMode} fired={stage.Fired}{stage.Area} " +
                $"{target.Forward.Stats} {stage.Events.Stats} rpc={stage.Events.Sent} mappedArgs={stage.Events.MappedArguments} unresolved={stage.Events.Unresolved} items={stage.Events.ItemEvents} skipped={stage.Events.Skipped} " +
                $"templatesIgnored={stage.Events.Templates} {stage.Stats}" +
                (recording == null ? "" : "\n" + RecordingStatus());
        }
    }
}
