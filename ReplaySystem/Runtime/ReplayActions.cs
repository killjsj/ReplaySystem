using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using MapGeneration;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        static readonly List<ReplayAction> actions = new();
        internal static void ClearActions() => actions.Clear();

        static string TakeName(string value) => value.EndsWith(".take", StringComparison.OrdinalIgnoreCase)
            ? value.Substring(0, value.Length - 5) : value;

        sealed class ReplayAction
        {
            public string Label;
            public string[] Arguments;
            public ReplayArea Area;
            public bool? Tracers, LiveFire;
            public void Configure(Playback playback)
            {
                if (Tracers.HasValue) playback.Stage.Tracers = Tracers.Value;
                if (LiveFire.HasValue) playback.Stage.LiveFire = LiveFire.Value;
            }
            static string Flag(string key, bool? value) => value.HasValue ? $" {key} {(value.Value ? "on" : "off")}" : "";
            public bool IsRecord => Arguments == null;
            public override string ToString() => (IsRecord ? "record " + (Label ?? "(auto)") :
                "play " + string.Join(" ", Arguments)) + Area + Flag("tracers", Tracers) + Flag("livefire", LiveFire);
        }

        static ReplayAction[] ParseActions(string verb, string[] args)
        {
            if (verb == "record")
            {
                var region = ReplayArea.Parse(ref args, 1);
                string output = args.Length == 0 ? null : TakeName(args[0]);
                if (output != null) ValidateOutput(output);
                return new[] { new ReplayAction { Label = output, Area = region } };
            }
            if (verb != "play" && verb != "add") throw new ArgumentException("Expected play or record.");
            bool? tracers = null, liveFire = null;
            while (args.Length >= 3)
            {
                string option = args[args.Length - 2].ToLowerInvariant();
                if (option != "tracers" && option != "livefire") break;
                bool enabled = args[args.Length - 1].ToLowerInvariant() switch
                {
                    "on" => true, "off" => false, _ => throw new ArgumentException($"Expected {option} on/off.")
                };
                if (option == "tracers") tracers = enabled;
                else liveFire = enabled;
                Array.Resize(ref args, args.Length - 2);
            }
            var area = ReplayArea.Parse(ref args, int.MaxValue);
            if (args.Length == 0) throw new ArgumentException("Missing recording name.");
            // Bare numbers after the first name are still range/speed arguments.
            // Use 1.take 2.take for multiple numeric recording names.
            int count = 1;
            while (count < args.Length && !double.TryParse(args[count], NumberStyles.Float,
                CultureInfo.InvariantCulture, out _)) count++;
            if (args.Length - count > 3) throw new ArgumentException("Expected [startSeconds endSeconds] [signedSpeed].");
            var tail = args.Skip(count).ToArray();
            return args.Take(count).Select(key => new ReplayAction
            {
                Label = key, Area = area, Arguments = new[] { key }.Concat(tail).ToArray(),
                Tracers = tracers, LiveFire = liveFire
            }).ToArray();
        }

        sealed class ActionBatch : IDisposable
        {
            public sealed class Input
            {
                public string Name;
                public Take Source;
                public Timeline Timeline;
                public ReplayArea Area;
                public ReplayAction Action;
            }

            public readonly List<Input> Inputs = new();
            public string Output;
            ReplayArea outputArea;
            readonly bool restart;

            public string Description => string.Join(", ", Inputs.Select(x => "play " + x.Name)
                .Concat(Output == null ? Array.Empty<string>() : new[] { "record " + Output }));

            public ActionBatch(bool restart) { this.restart = restart; }

            // Hold the validated files until launch. In particular "last" cannot
            // change under a countdown if another recording finishes meanwhile.
            public void Prepare(IReadOnlyList<ReplayAction> plan, bool prepareSeed)
            {
                if (!Ready) throw new InvalidOperationException("ReplaySystem or map not ready, or server idle");
                if (plan.Count == 0) throw new ArgumentException("Empty action list. Use replay actlist add play/record ...");
                foreach (var action in plan)
                {
                    if (action.IsRecord)
                    {
                        if (Output != null) throw new ArgumentException("Only one recording output is supported.");
                        Output = action.Label ?? NewName();
                        outputArea = action.Area;
                        ValidateOutput(Output);
                        continue;
                    }
                    var selected = SelectTake(action.Label);
                    if (selected == RecordingName) throw new InvalidOperationException("Take is still recording. Use replay stop record first.");
                    var input = new Input { Name = selected, Source = new Take(TakeFile(selected)), Action = action };
                    Inputs.Add(input);
                    input.Timeline = Range(action.Arguments, input.Source.Duration);
                    input.Area = ReplayArea.Limit(input.Source, action.Area);
                    if (input.Source.Seed != Inputs[0].Source.Seed)
                        throw new InvalidOperationException("Cannot play recordings from different map seeds together.");
                }
                if (Inputs.Count == 0 || Inputs[0].Source.Seed == SeedSynchronizer.Seed) return;
                var first = Inputs[0];
                if (prepareSeed) PrepareSeed(first.Name);
                throw new InvalidOperationException($"Current seed={SeedSynchronizer.Seed}, required seed={first.Source.Seed}. " +
                    (prepareSeed ? "Seed prepared. Restart the round and retry. Cancel with replay prepare off."
                        : $"Use replay prepare {first.Name} before restarting."));
            }

            public string Start()
            {
                if (!Ready) throw new InvalidOperationException("ReplaySystem or map not ready, or server idle");
                if (Inputs.Count > 0 && Inputs[0].Source.Seed != SeedSynchronizer.Seed)
                    throw new InvalidOperationException("Map seed changed during countdown.");
                if (Output != null) ValidateOutput(Output);
                var previous = focus;
                var opened = new List<Playback>();
                try
                {
                    foreach (var input in Inputs)
                    {
                        var existing = restart && Inputs.Count == 1 ? playing.LastOrDefault(p => !p.ApiOwned &&
                            p.Name == input.Name && p.Stage.Area?.ToString() == input.Area?.ToString()) : null;
                        if (existing != null)
                        {
                            existing.Restart(input.Timeline);
                            input.Action.Configure(existing);
                            focus = existing;
                            return Status();
                        }
                        var playback = Open(input.Name, input.Source, input.Timeline, area: input.Action.Area);
                        opened.Add(playback);
                        input.Action.Configure(playback);
                        input.Source = null; // playback owns this file now
                    }
                    if (Output != null) Record(Output, outputArea);
                }
                catch
                {
                    for (int i = opened.Count - 1; i >= 0; i--) Close(opened[i]);
                    focus = previous;
                    throw;
                }
                return opened.Count <= 1 ? Status() : ActiveStatus();
            }

            public void Dispose()
            {
                foreach (var input in Inputs) input.Source?.Dispose();
            }
        }

        static string Launch(IReadOnlyList<ReplayAction> plan, double delay, bool restart = false)
        {
            if (delay > 0 && delayed != null) throw new InvalidOperationException("Countdown active. Use replay stop delay first.");
            var batch = new ActionBatch(restart);
            try
            {
                batch.Prepare(plan, true);
                if (delay == 0) return batch.Start();
                BeginDelay(batch, delay);
                return DelayStatus();
            }
            finally { if (delayed != batch) batch.Dispose(); }
        }

        static string ActiveStatus()
        {
            var rows = playing.Select(p =>
                $"{(p == focus ? "*" : " ")}@{p.Id} {p.Name} primary={p.Stage.Primary} " +
                $"{p.Timeline.Position / 1000:F3}s speed={p.Timeline.Speed} paused={p.Timeline.Paused}").ToList();
            if (recording != null) rows.Add(RecordingStatus());
            if (delayed != null) rows.Add(DelayStatus());
            return rows.Count == 0 ? Status() : string.Join("\n", rows);
        }
    }
}
