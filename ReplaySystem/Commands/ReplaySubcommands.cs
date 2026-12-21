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

        [CommandHandler(typeof(Director))]
        sealed class RecordCommand : ReplaySubcommand
        {
            public override string Command => "record";
            public override string Description => "Record all or the union of one or more world boxes.";
            public override string[] Usage => new[] { "[name]", "[area x1 y1 z1 x2 y2 z2]..." };
            protected override int Maximum => 1 + 7 * Take.MaxRegions;
            protected override int Minimum => 0;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                var area = ReplayArea.Parse(ref args, 1);
                Record(args.Length == 0 ? NewName() : args[0], area);
                return Status();
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class PlayCommand : ReplaySubcommand
        {
            public override string Command => "play";
            public override string Description => "Play a recording or restart the matching playback.";
            public override string[] Usage => new[] { "name/last", "[startSeconds endSeconds]", "[signedSpeed]", "[area x1 y1 z1 x2 y2 z2]..." };
            protected override int Maximum => 4 + 7 * Take.MaxRegions;
            protected override int Minimum => 1;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                Play(args, false);
                return Status();
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class AddCommand : ReplaySubcommand
        {
            public override string Command => "add";
            public override string Description => "Play another instance of a recording.";
            public override string[] Usage => new[] { "name/last", "[startSeconds endSeconds]", "[signedSpeed]", "[area x1 y1 z1 x2 y2 z2]..." };
            protected override int Maximum => 4 + 7 * Take.MaxRegions;
            protected override int Minimum => 1;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                Play(args, true);
                return Status();
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class ActiveCommand : ReplaySubcommand
        {
            public override string Command => "active";
            public override string Description => "List playback IDs and their current positions.";
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                return playing.Count == 0 ? Status() : string.Join("\n", playing.Select(p =>
                    $"{(p == focus ? "*" : " ")}@{p.Id} {p.Name} primary={p.Stage.Primary} " +
                    $"{p.Timeline.Position / 1000:F3}s speed={p.Timeline.Speed} paused={p.Timeline.Paused}"));
            }
        }

        [CommandHandler(typeof(Director))]
        sealed class StatusCommand : ReplaySubcommand
        {
            public override string Command => "status";
            public override string Description => "Show recording or playback statistics.";
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender) =>
                Status(selected);
        }

        [CommandHandler(typeof(Director))]
        sealed class StopCommand : ReplaySubcommand
        {
            public override string Command => "stop";
            public override string Description => "Stop everything, just recording, all playback, or one playback.";
            public override string[] Usage => new[] { "[record/play/@id]" };
            protected override int Minimum => 0;
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                if (args.Length == 1)
                {
                    if (selected != null) throw new ArgumentException("Specify only one playback ID.");
                    if (args[0].Equals("record", StringComparison.OrdinalIgnoreCase)) { StopRecording(); return Status(); }
                    if (args[0].Equals("play", StringComparison.OrdinalIgnoreCase)) { StopPlaying(); return Status(); }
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
