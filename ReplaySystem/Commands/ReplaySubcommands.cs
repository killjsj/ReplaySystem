using System;
using System.Globalization;
using System.Linq;
using CommandSystem;

namespace ReplaySystem
{
    public sealed partial class Director
    {
        [CommandHandler(typeof(Director))]
        sealed class ListCommand : ReplaySubcommand
        {
            public override string Command => "list";
            public override string Description => "List saved recordings.";
            public override string[] Usage => new[] { "[page=1]" };
            protected override int Minimum => 0;
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                ListTakes(Page(args));
        }

        [CommandHandler(typeof(Director))]
        sealed class InfoCommand : ReplaySubcommand
        {
            public override string Command => "info";
            public override string Description => "Show the recording duration and map seed.";
            public override string[] Usage => new[] { "name/last" };
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                Describe(args[0], false);
        }

        [CommandHandler(typeof(Director))]
        sealed class PrepareCommand : ReplaySubcommand
        {
            public override string Command => "prepare";
            public override string Description => "Prepare a recording's map seed for the next round.";
            public override string[] Usage => new[] { "name/last/off" };
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                Describe(args[0], true);
        }

        static double DelaySeconds(string value)
        {
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var delay) ||
                !(delay >= 0 && delay <= int.MaxValue))
                throw new ArgumentException("Delay must be a finite, non-negative number of seconds.");
            return delay;
        }

        static string StartCommand(string verb, string[] args, double? prefix = null)
        {
            double delay = prefix ?? 0;
            if (args.Length >= 2 && args[args.Length - 2].Equals("delay", StringComparison.OrdinalIgnoreCase))
            {
                if (prefix.HasValue) throw new ArgumentException("Specify the delay only once.");
                delay = DelaySeconds(args[args.Length - 1]);
                Array.Resize(ref args, args.Length - 2);
            }
            if (verb == "actlist")
            {
                if (args.Length != 0 && (args.Length != 1 || !args[0].Equals("start", StringComparison.OrdinalIgnoreCase)))
                    throw new ArgumentException("Expected replay actlist start [delay seconds].");
                return Launch(actions, delay);
            }
            return Launch(ParseActions(verb, args), delay, verb == "play");
        }

        abstract class StartActionCommand : ReplaySubcommand
        {
            protected override int Minimum => 1;
            protected override int Maximum => int.MaxValue;
            public override string[] Usage => new[] { "name/last", "[more.take ...]", "[startSeconds endSeconds]", "[signedSpeed]", "[area x1 y1 z1 x2 y2 z2]...", "[tracers on/off]", "[livefire on/off]", "[delay seconds]" };
            protected override string Run(Playback selected, string[] args, ICommandSender sender) => StartCommand(Command, args);
        }

        [CommandHandler(typeof(Director))]
        sealed class RecordCommand : StartActionCommand
        {
            public override string Command => "record";
            public override string Description => "Record all or the union of one or more world boxes.";
            public override string[] Usage => new[] { "[name]", "[area x1 y1 z1 x2 y2 z2]...", "[delay seconds]" };
            protected override int Minimum => 0;
        }

        [CommandHandler(typeof(Director))]
        sealed class PlayCommand : StartActionCommand
        {
            public override string Command => "play";
            public override string Description => "Play takes together. A single matching playback restarts. Use .take for numeric names.";
        }

        [CommandHandler(typeof(Director))]
        sealed class AddCommand : StartActionCommand
        {
            public override string Command => "add";
            public override string Description => "Play additional instances without restarting existing playbacks.";
        }

        [CommandHandler(typeof(Director))]
        sealed class DelayCommand : ReplaySubcommand
        {
            public override string Command => "delay";
            public override string Description => "Show a central countdown and start the requested actions together.";
            public override string[] Usage => new[] { "seconds", "play/record/actlist/add", "[arguments]" };
            protected override int Minimum => 2;
            protected override int Maximum => int.MaxValue;
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                StartCommand(args[1].ToLowerInvariant(), args.Skip(2).ToArray(), DelaySeconds(args[0]));
        }

        [CommandHandler(typeof(Director))]
        sealed class ActListCommand : ReplaySubcommand
        {
            public override string Command => "actlist";
            public override string Description => "Edit the shared action list. Use add play <name> or add record [name].";
            public override string[] Usage => new[] { "list/add/remove/clear/start", "[play/record or 1-based index]", "[arguments or delay seconds]" };
            protected override int Minimum => 0;
            protected override int Maximum => int.MaxValue;
            static string ListActions() => actions.Count == 0 ? "Action list empty." :
                string.Join("\n", actions.Select((action, i) => $"{i + 1}. {action}"));

            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                switch (args.Length == 0 ? "list" : args[0].ToLowerInvariant())
                {
                    case "list" when args.Length <= 1: return ListActions();
                    case "add" when args.Length >= 2:
                        string verb = args[1].ToLowerInvariant();
                        if (verb != "play" && verb != "record") break;
                        var entries = ParseActions(verb, args.Skip(2).ToArray());
                        if (verb == "record" && actions.Any(x => x.IsRecord))
                            throw new ArgumentException("Only one record action is allowed. Remove the current output first.");
                        using (var check = new ActionBatch(false)) check.Prepare(entries, false);
                        actions.AddRange(entries);
                        return ListActions();
                    case "remove" when args.Length == 2:
                        if (!int.TryParse(args[1], out int index) || index < 1 || index > actions.Count)
                            throw new ArgumentException("Unknown action number. Use replay actlist list.");
                        actions.RemoveAt(index - 1);
                        return ListActions();
                    case "clear" when args.Length == 1:
                        actions.Clear();
                        return ListActions();
                    case "start": return StartCommand(Command, args);
                }
                throw new ArgumentException("Usage: replay actlist list | add play/record ... | remove <number> | clear | start [delay seconds]");
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class ActiveCommand : ReplaySubcommand
        {
            public override string Command => "active";
            public override string Description => "List active playbacks, recording and countdown.";
            protected override string Run(Playback selected, string[] args, ICommandSender sender) => ActiveStatus();
        }

        [CommandHandler(typeof(Director))]
        sealed class StatusCommand : ReplaySubcommand
        {
            public override string Command => "status";
            public override string Description => "Show recording or playback statistics.";
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                Status(selected) + (selected == null && delayed != null ? "\n" + DelayStatus() : "");
        }

        [CommandHandler(typeof(Director))]
        sealed class StopCommand : ReplaySubcommand
        {
            public override string Command => "stop";
            public override string Description => "Stop everything, just recording, all playback, or one playback.";
            public override string[] Usage => new[] { "[record/play/delay/@id]" };
            protected override int Minimum => 0;
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                if (args.Length == 1)
                {
                    if (selected != null) throw new ArgumentException("Specify only one playback ID.");
                    if (args[0].Equals("delay", StringComparison.OrdinalIgnoreCase))
                        return CancelDelay() ? "Countdown cancelled." : "No countdown active.";
                    if (args[0].Equals("record", StringComparison.OrdinalIgnoreCase))
                    {
                        if (delayed?.Output != null) CancelDelay();
                        StopRecording();
                        return Status();
                    }
                    if (args[0].Equals("play", StringComparison.OrdinalIgnoreCase))
                    {
                        if (delayed?.Inputs.Count > 0) CancelDelay();
                        StopPlaying();
                        return Status();
                    }
                    selected = FindPlayback(args[0]);
                }
                if (selected == null) { Stop(); return Status(); }
                Close(selected);
                return $"Stopped @{selected.Id}. Active={playing.Count}";
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class PauseCommand : PlaybackCommand
        {
            public override string Command => "pause";
            public override string Description => "Pause playback.";
            protected override void Apply(Playback target, string[] args) =>
                target.Timeline.Paused = true;
        }

        [CommandHandler(typeof(Director))]
        sealed class ResumeCommand : PlaybackCommand
        {
            public override string Command => "resume";
            public override string Description => "Resume playback.";
            protected override void Apply(Playback target, string[] args) =>
                target.Timeline.Resume();
        }

        [CommandHandler(typeof(Director))]
        sealed class SeekCommand : PlaybackCommand
        {
            public override string Command => "seek";
            public override string Description => "Move to an absolute time in seconds.";
            public override string[] Usage => new[] { "seconds (absolute)" };
            protected override void Apply(Playback target, string[] args) =>
                target.Timeline.Seek(Milliseconds(args[0]));
        }

        [CommandHandler(typeof(Director))]
        sealed class SpeedCommand : PlaybackCommand
        {
            public override string Command => "speed";
            public override string Description => "Set signed playback speed. Zero pauses playback.";
            public override string[] Usage => new[] { "signedRate (0=pause)" };
            protected override void Apply(Playback target, string[] args) =>
                target.Timeline.SetSpeed(double.Parse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture));
        }

        [CommandHandler(typeof(Director))]
        sealed class LoopCommand : PlaybackCommand
        {
            public override string Command => "loop";
            public override string Description => "Toggle looping.";
            protected override void Apply(Playback target, string[] args) =>
                target.Timeline.Loop = !target.Timeline.Loop;
        }

        [CommandHandler(typeof(Director))]
        sealed class DummyModeCommand : PlaybackCommand
        {
            public override string Command => "dummymode";
            public override string Description => "0 follows the recording. 1 allows killing actors until their next recorded role assignment.";
            public override string[] Usage => new[] { "0/1" };
            protected override void Apply(Playback target, string[] args)
            {
                if (args[0] != "0" && args[0] != "1") throw new ArgumentException("Usage: replay dummymode 0/1");
                target.Stage.DummyMode = args[0] == "1" ? 1 : 0;
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class LiveFireCommand : ToggleCommand
        {
            public override string Command => "livefire";
            public override string Description => "Enable or disable replay effects on live players.";
            protected override void Set(Playback target, bool enabled) =>
                target.Stage.LiveFire = enabled;
        }

        [CommandHandler(typeof(Director))]
        sealed class TracersCommand : ToggleCommand
        {
            public override string Command => "tracers";
            public override string Description => "Show recorded shot rays to all players independently of livefire.";
            protected override void Set(Playback target, bool enabled) => target.Stage.Tracers = enabled;
        }

        [CommandHandler(typeof(Director))]
        sealed class VoiceCommand : ToggleCommand
        {
            public override string Command => "voice";
            public override string Description => "Enable or disable recorded voice.";
            protected override void Set(Playback target, bool enabled) =>
                target.Stage.ToggleVoice(target.Timeline, enabled);
        }

        [CommandHandler(typeof(Director))]
        sealed class RpcLogCommand : ToggleCommand
        {
            public override string Command => "rpclog";
            public override string Description => "Log original and remapped RPC identifiers.";
            protected override void Set(Playback target, bool enabled) =>
                target.Stage.Events.LogMappings = enabled;
        }

        [CommandHandler(typeof(Director))]
        sealed class PeersCommand : ReplaySubcommand
        {
            public override string Command => "peers";
            public override string Description => "List recorded connections.";
            public override string[] Usage => new[] { "[page=1]" };
            protected override int Minimum => 0;
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                PeerList(Current(selected).Id, Page(args));
        }

        [CommandHandler(typeof(Director))]
        sealed class ForwardCommand : ReplaySubcommand
        {
            public override string Command => "forward";
            public override string Description => "Forward selected message types to your own connection.";
            public override string[] Usage => new[] { "type1,type2/list/off", "[sessionId]" };
            protected override int Minimum => 1;
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                if (args.Length == 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase)) return ForwardTrack.Options;
                var caller = LabApi.Features.Wrappers.Player.Get(sender);
                return ForwardTo(Current(selected).Id, caller, args[0],
                    args.Length == 2 ? int.Parse(args[1], CultureInfo.InvariantCulture) : (int?)null);
            }
        }
    }
}
