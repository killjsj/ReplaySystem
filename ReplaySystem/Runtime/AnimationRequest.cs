using System;
using System.Globalization;
using System.IO;
using LabApi.Features.Console;
using LabApi.Features.Wrappers;
using MapGeneration;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        sealed class AnimationRequest
        {
            public int Id, DummyMode;
            public ReplayArea Area;
            public ToyPlaybackMode ToyMode;
            public string Name;
            public Timeline Range;
            public bool Restore, LiveFire, Animation, Tracers;
            public Action<int> Completed;
        }

        static AnimationRequest queued;
        static bool queuedReady;

        static int QueueAnimation(string selected, Timeline range, double speed, bool restore,
            bool liveFire, bool animation, Action<int> completed, ToyPlaybackMode toyMode, int dummyMode, ReplayArea area, bool tracers)
        {
            if (queued != null) throw new InvalidOperationException("A map change is already pending");
            int id = checked(++nextId);
            string parameters = FormattableString.Invariant(
                $"animation1 {id} {range.Start} {range.End} {speed:R} {restore} {liveFire} {animation} {(int)toyMode} {dummyMode} {tracers}{area}");
            File.WriteAllLines(Pending, new[] { selected, parameters });
            queued = new AnimationRequest { Id = id, Name = selected, Completed = completed, Range = range,
                Restore = restore, Tracers = tracers, LiveFire = liveFire, Animation = animation, Area = area, ToyMode = toyMode, DummyMode = dummyMode };
            try
            {
                // A different seed cannot be applied to an already generated map.
                Round.Restart();
                return id;
            }
            catch
            {
                queued = null;
                File.Delete(Pending);
                throw;
            }
        }

        static void ReadAnimationRequest(string selected, string parameters, int duration)
        {
            var parts = parameters.Split(' ');
            var area = ReplayArea.Parse(ref parts, 11);
            if (parts.Length != 8 && parts.Length != 10 && parts.Length != 11) throw new InvalidDataException("Invalid pending animation");
            var culture = CultureInfo.InvariantCulture;
            int id = int.Parse(parts[1], culture);
            if (id <= 0 || id == int.MaxValue) throw new InvalidDataException("Invalid animation ID");
            var range = new Timeline(int.Parse(parts[2], culture), int.Parse(parts[3], culture), duration);
            range.SetSpeed(double.Parse(parts[4], NumberStyles.Float, culture));
            var toys = parts.Length >= 10 ? (ToyPlaybackMode)int.Parse(parts[8], culture) : ToyPlaybackMode.All;
            int dummy = parts.Length >= 10 ? int.Parse(parts[9], culture) : 0;
            ReplayApi.ValidateModes(toys, dummy);
            queued = new AnimationRequest
            {
                Id = id, Name = selected, Area = area, Range = range, ToyMode = toys, DummyMode = dummy, Restore = bool.Parse(parts[5]),
                Tracers = parts.Length == 11 && bool.Parse(parts[10]), LiveFire = bool.Parse(parts[6]), Animation = bool.Parse(parts[7]),
                Completed = queued?.Id == id && queued.Name == selected ? queued.Completed : null
            };
            nextId = Math.Max(nextId, id);
            queuedReady = true;
        }

        // MapGenerated may run before all objects have been spawned. Wait for
        // the normal update and consume the request once, without another restart.
        static void ResumeAnimation()
        {
            var request = queued;
            queuedReady = false;
            queued = null;
            Take input = null;
            try
            {
                input = new Take(TakeFile(request.Name));
                if (input.Seed != SeedSynchronizer.Seed) throw new InvalidOperationException("Unexpected map seed");
                var playback = Open(request.Name, input, request.Range, request.Animation, request.Id, request.ToyMode, request.Area);
                playback.Stage.DummyMode = request.DummyMode;
                input = null;
                playback.ApiOwned = true;
                playback.Stage.RestoreOnStop = request.Restore;
                playback.Stage.LiveFire = request.LiveFire;
                playback.Stage.Tracers = request.Tracers;
                playback.Completed = request.Completed;
                File.Delete(Pending);
                Logger.Info($"Resumed animation @{request.Id} {request.Name} on seed {SeedSynchronizer.Seed}");
            }
            catch (Exception ex) { Logger.Error($"Cannot resume animation {request.Name}: {ex}"); }
            finally { input?.Dispose(); }
        }
    }
}
