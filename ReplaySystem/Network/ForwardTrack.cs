using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Mirror;
using Logger = LabApi.Features.Console.Logger;

namespace ReplaySystem
{
    // Optional observer view. The diagnostic file contains both directions;
    // only self-contained client effects can be sent without remapping IDs.
    internal sealed class ForwardTrack : IDisposable
    {
        static readonly Dictionary<ushort,Type> supported = new()
        {
            [NetworkMessages.GetId<DrawableLine.DrawableLineMessage>()] = typeof(DrawableLine.DrawableLineMessage),
            [NetworkMessages.GetId<Hitmarker.HitmarkerMessage>()] = typeof(Hitmarker.HitmarkerMessage),
            [NetworkMessages.GetId<InventorySystem.Items.Firearms.BasicMessages.DamageIndicatorMessage>()] =
                typeof(InventorySystem.Items.Firearms.BasicMessages.DamageIndicatorMessage),
            [NetworkMessages.GetId<Subtitles.SubtitleMessage>()] = typeof(Subtitles.SubtitleMessage),
            [NetworkMessages.GetId<Cassie.CassieTtsPayload>()] = typeof(Cassie.CassieTtsPayload),
            [NetworkMessages.GetId<Utils.ExplosionUtils.GrenadeExplosionMessage>()] = typeof(Utils.ExplosionUtils.GrenadeExplosionMessage),
            [NetworkMessages.GetId<LightContainmentZoneDecontamination.DecontaminationAnnouncementMessage>()] =
                typeof(LightContainmentZoneDecontamination.DecontaminationAnnouncementMessage)
        };
        public static string Options => string.Join(", ", supported.Select(p => $"{p.Value.Name}={p.Key}"));

        sealed class Peer
        {
            public int Connection, Sent, Received;
            public uint NetId;
            public double First, Last;
        }

        sealed class Index
        {
            public readonly SortedDictionary<int,Peer> Peers = new();
            public readonly List<Recorder.Entry> Effects = new();
            public readonly List<Recorder.Entry> Combined = new();
            public string Error;

            public Index(string path, CancellationToken token)
            {
                try
                {
                    using var reader = new Recorder.Player(path);
                    // Consecutive equal payloads share a byte array, even across blocks.
                    // Seeing the same peer twice starts a second broadcast.
                    var recipients = new HashSet<int>();
                    Recorder.Entry first = null;
                    reader.ReadUntil(TimeSpan.MaxValue, packet =>
                    {
                        token.ThrowIfCancellationRequested();
                        if (!Peers.TryGetValue(packet.Session, out var peer))
                            Peers[packet.Session] = peer = new Peer
                            {
                                Connection = packet.ConnectionId,
                                First = packet.Time.TotalSeconds
                            };
                        peer.Last = packet.Time.TotalSeconds;
                        if (packet.NetId != 0) peer.NetId = packet.NetId;
                        if (packet.Incoming) { peer.Received++; return; }
                        peer.Sent++;
                        if (!supported.TryGetValue(packet.MessageId, out var type)) return;
                        if (packet.MessageType != null && type.FullName != packet.MessageType) return;
                        Effects.Add(packet);
                        if (first == null || first.Channel != packet.Channel || !ReferenceEquals(first.Data, packet.Data) ||
                            (packet.Time - first.Time).TotalMilliseconds >= 10 || !recipients.Add(packet.Session))
                        {
                            recipients.Clear();
                            recipients.Add(packet.Session);
                            Combined.Add(first = packet);
                        }
                    }, copy: false);
                }
                catch (OperationCanceledException) { }
                catch (Exception error) { Error = error.Message; }
            }
        }

        sealed class View
        {
            public HashSet<ushort> Types;
            public int? Session;
        }

        readonly Dictionary<NetworkConnectionToClient,View> viewers = new();
        readonly string path;
        readonly CancellationTokenSource cancel = new();
        Task<Index> loading;
        double previous = -1;
        int sent;

        public ForwardTrack(string path) => this.path = path;
        public bool Ready => loading?.Status == TaskStatus.RanToCompletion && loading.Result.Error == null;
        public string Stats => $"forwarding={viewers.Count} forwarded={sent} index=" +
            (loading == null ? "off" : !loading.IsCompleted ? "loading" : loading.Result.Error == null ? "ready" : "failed");

        void Begin()
        {
            if (loading != null) return;
            if (!File.Exists(path)) throw new FileNotFoundException("Missing .npr for this take");
            var token = cancel.Token;
            loading = Task.Run(() => new Index(path, token));
        }

        public string Peers(int page)
        {
            Begin();
            if (!loading.IsCompleted) return "Indexing .npr in the background. Run peers again when index=ready.";
            var index = loading.Result;
            if (index.Error != null) throw new InvalidDataException(index.Error);
            int pages = Math.Max(1, (index.Peers.Count + 11) / 12);
            if (page < 1 || page > pages) throw new ArgumentOutOfRangeException(nameof(page));
            return $"Sessions {page}/{pages} (in/out relative to server)\n" +
                string.Join("\n", index.Peers.Skip((page - 1) * 12).Take(12).Select(p =>
                    $"{p.Key} conn={p.Value.Connection} netId={p.Value.NetId} in={p.Value.Received} out={p.Value.Sent} " +
                    $"{p.Value.First:F3}s..{p.Value.Last:F3}s"));
        }

        public string Select(NetworkConnectionToClient observer, string selection, int? session)
        {
            if (observer == null || !observer.isReady || !observer.isAuthenticated || observer.connectionId <= 0)
                throw new InvalidOperationException("Use in-game Remote Admin for your own connection");
            if (selection.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                viewers.Remove(observer);
                return "Forwarding disabled for your connection";
            }
            var types = new HashSet<ushort>();
            foreach (string name in selection.Split(','))
            {
                var match = supported.FirstOrDefault(p => p.Key.ToString() == name ||
                    p.Value.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
                    p.Value.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
                if (match.Value == null) throw new ArgumentException($"Cannot forward {name}. Available: {Options}");
                types.Add(match.Key);
            }
            Begin();
            if (loading.IsCompleted)
            {
                if (loading.Result.Error != null) throw new InvalidDataException(loading.Result.Error);
                if (session.HasValue && !loading.Result.Peers.ContainsKey(session.Value))
                    throw new ArgumentException("Unknown recorded session");
            }
            viewers[observer] = new View { Types = types, Session = session };
            return $"Forward to self: {selection} session={session?.ToString() ?? "all"} {Stats}";
        }

        public void Restart() => previous = -1;

        public void Tick(Timeline timeline, bool seeking)
        {
            double now = timeline.Position;
            double from = previous < 0 ? timeline.Start - .0001 : previous;
            if (previous < 0 && timeline.Paused && !timeline.Finished && !seeking && now == timeline.Start) return;
            previous = now;
            if (viewers.Count == 0 || !loading.IsCompleted || timeline.Reverse || seeking ||
                timeline.MultipleLoops || timeline.Paused && !timeline.Finished) return;
            var index = loading.Result;
            if (index.Error != null)
            {
                Logger.Warn("Replay forwarding stopped: " + index.Error);
                viewers.Clear();
                return;
            }
            foreach (var pair in viewers.ToArray())
            {
                var observer = pair.Key;
                if (!observer.isAuthenticated || !observer.isReady ||
                    !NetworkServer.connections.TryGetValue(observer.connectionId, out var live) || live != observer)
                {
                    viewers.Remove(observer);
                    continue;
                }
                try
                {
                    var entries = pair.Value.Session.HasValue ? index.Effects : index.Combined;
                    if (timeline.Wrapped)
                    {
                        Send(entries, observer, pair.Value, from, timeline.End);
                        Send(entries, observer, pair.Value, timeline.Start - .0001, now);
                    }
                    else Send(entries, observer, pair.Value, from, now);
                }
                catch (Exception error)
                {
                    viewers.Remove(observer);
                    Logger.Warn("Observer forwarding stopped: " + error.Message);
                }
            }
        }

        void Send(List<Recorder.Entry> entries, NetworkConnectionToClient observer, View view, double from, double to)
        {
            if (to <= from) return;
            int lo = 0, hi = entries.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (entries[mid].Time.TotalMilliseconds <= from) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo; i < entries.Count; i++)
            {
                var item = entries[i];
                if (item.Time.TotalMilliseconds > to) break;
                if (!view.Types.Contains(item.MessageId) || view.Session.HasValue && view.Session.Value != item.Session) continue;
                observer.Send(new ArraySegment<byte>(item.Data), item.Channel);
                sent++;
            }
        }

        public void Dispose()
        {
            cancel.Cancel();
            cancel.Dispose();
            viewers.Clear();
        }
    }
}
