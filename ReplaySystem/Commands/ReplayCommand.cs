using System;
using System.Globalization;
using System.Linq;
using CommandSystem;

namespace ReplaySystem
{
    [CommandHandler(typeof(RemoteAdminCommandHandler))]
    [CommandHandler(typeof(GameConsoleCommandHandler))]
    public sealed partial class Director : ParentCommand, IUsageProvider
    {
        public override string Command => "replay";
        public override string[] Aliases { get; } = new[] { "take" };
        public override string Description => "Record or play a take. Enter replay for all commands.";
        public string[] Usage => new[] { string.Join("/", AllCommands.Where(c => c is ReplaySubcommand).Select(c => c.Command)), "[arguments]", "[@id before command]" };

        // LabAPI populates the tree from CommandHandler attributes. Other callers
        // can create the same tree without relying on the plugin loader.
        public static Director Create()
        {
            var parent = new Director();
            parent.LoadGeneratedCommands();
            return parent;
        }

        public override void LoadGeneratedCommands()
        {
            void Add(ICommand command)
            {
                if (!TryGetCommand(command.Command, out _)) RegisterCommand(command);
            }
            Add(new ListCommand());
            Add(new InfoCommand());
            Add(new PrepareCommand());
            Add(new RecordCommand());
            Add(new PlayCommand());
            Add(new AddCommand());
            Add(new ActListCommand());
            Add(new DelayCommand());
            Add(new ActiveCommand());
            Add(new StatusCommand());
            Add(new StopCommand());
            Add(new PauseCommand());
            Add(new ResumeCommand());
            Add(new SeekCommand());
            Add(new SpeedCommand());
            Add(new LoopCommand());
            Add(new LiveFireCommand());
            Add(new TracersCommand());
            Add(new DummyModeCommand());
            Add(new VoiceCommand());
            Add(new RpcLogCommand());
            Add(new PeersCommand());
            Add(new ForwardCommand());
        }

        protected override bool ExecuteParent(ArraySegment<string> arguments, ICommandSender sender, out string response)
        {
            if (!sender.CheckPermission(PlayerPermissions.FacilityManagement, out response)) return false;
            if (arguments.Count > 0 && arguments.Array[arguments.Offset].StartsWith("@", StringComparison.Ordinal))
            {
                string verb = arguments.Count > 1 ? arguments.Array[arguments.Offset + 1] : "status";
                if (TryGetCommand(verb, out var command) && command is ReplaySubcommand sub)
                    return sub.ExecuteFor(arguments.Array[arguments.Offset], arguments.Skip(2).ToArray(), sender, out response);
            }
            bool help = arguments.Count == 0 || arguments.Array[arguments.Offset] == "?";
            response = (help ? "" : "Unknown subcommand.\n") + "Usage: replay [@id] <command> [arguments]\n" +
                string.Join("\n", AllCommands.Select(c => c.Command + " " + string.Join(" ", ((IUsageProvider)c).Usage) + "  - " + c.Description));
            return help;
        }

        static Playback FindPlayback(string selector)
        {
            if (!selector.StartsWith("@", StringComparison.Ordinal) ||
                !int.TryParse(selector.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                throw new ArgumentException("Expected @id.");
            return playing.FirstOrDefault(p => p.Id == id) ?? throw new ArgumentException($"Unknown replay @{id}");
        }

        abstract class ReplaySubcommand : ICommand, IUsageProvider
        {
            public abstract string Command { get; }
            public abstract string Description { get; }
            public string[] Aliases => Array.Empty<string>();
            public virtual string[] Usage => Array.Empty<string>();
            protected virtual int Minimum => Usage.Length;
            protected virtual int Maximum => Usage.Length;
            protected virtual bool Addressable => false;

            public bool Execute(ArraySegment<string> arguments, ICommandSender sender, out string response)
            {
                if (!sender.CheckPermission(PlayerPermissions.FacilityManagement, out response)) return false;
                return ExecuteFor(null, arguments.Array == null ? Array.Empty<string>() : arguments.ToArray(), sender, out response);
            }

            public bool ExecuteFor(string selector, string[] args, ICommandSender sender, out string response)
            {
                if (args.Length == 1 && args[0] == "?")
                {
                    response = $"replay {(Addressable ? "[@id] " : "")}{Command} {string.Join(" ", Usage)}\n{Description}";
                    return true;
                }
                if (selector != null && !Addressable || args.Length < Minimum || args.Length > Maximum)
                {
                    response = $"Usage: replay {Command} {this.DisplayCommandUsage()}".TrimEnd();
                    return false;
                }
                try
                {
                    response = Run(selector == null ? null : FindPlayback(selector), args, sender);
                    return true;
                }
                catch (Exception error) { response = error.Message; return false; }
            }

            protected abstract string Run(Playback selected, string[] args, ICommandSender sender);
            protected static Playback Current(Playback selected) =>
                selected ?? focus ?? throw new InvalidOperationException("No active playback.");
            protected static int Page(string[] args) => args.Length == 0 ? 1 : int.Parse(args[0], CultureInfo.InvariantCulture);
        }

        abstract class PlaybackCommand : ReplaySubcommand
        {
            protected override bool Addressable => true;
            protected override string Run(Playback selected, string[] args, ICommandSender sender)
            {
                var target = Current(selected);
                Apply(target, args);
                return Status(target);
            }
            protected abstract void Apply(Playback target, string[] args);
        }

        abstract class ToggleCommand : PlaybackCommand
        {
            public override string[] Usage => new[] { "on/off" };
            protected override void Apply(Playback target, string[] args)
            {
                if (args[0].Equals("on", StringComparison.OrdinalIgnoreCase)) Set(target, true);
                else if (args[0].Equals("off", StringComparison.OrdinalIgnoreCase)) Set(target, false);
                else throw new ArgumentException($"Usage: replay {Command} on/off");
            }
            protected abstract void Set(Playback target, bool enabled);
        }
    }
}
