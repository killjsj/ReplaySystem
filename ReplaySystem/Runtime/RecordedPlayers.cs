using System;
using System.Text;
using System.Collections.Generic;
using System.IO;
using Mirror;
using LabApi.Events.Arguments.PlayerEvents;
using LabApi.Features.Wrappers;

namespace ReplaySystem
{
    // Project just the public identity fields from the existing ITMB delta stream.
    // Keep a history per object so a rewind cannot show a later player's identity.
    internal sealed class RecordedPlayers
    {
        readonly Dictionary<ushort, string> fields = new();
        readonly Dictionary<uint, List<(int Index, string Field, string Value)>> changes = new();
        readonly ItemFrame skipped = new();
        int next;
        bool disabled;

        internal void Observe(int index, ArraySegment<byte> block)
        {
            if (index != next || disabled) return;
            next++;
            if (block.Count == 0) return;
            using var r = NetworkReaderPool.Get(block);
            while (r.Remaining > 0)
            {
                byte op = r.ReadByte();
                if (op == 2)
                {
                    ushort key = r.ReadUShort();
                    string type = r.ReadString();
                    r.ReadString();
                    string field = r.ReadString();
                    r.ReadString();
                    if (type == "ReferenceHub" && (field == "PlayerId" || field == "_playerId") ||
                        type == "CentralAuth.PlayerAuthenticationManager" && field == "SyncedUserId" ||
                        type == "ServerRoles" && field == "_myText" ||
                        type == "NicknameSync" && field == "_myNickSync") fields[key] = field;
                    continue;
                }
                uint id = r.ReadUInt();
                if (op == 0 || op == 1)
                {
                    if (op == 1) r.ReadString();
                    if (changes.TryGetValue(id, out var old)) old.Add((index, null, null));
                    continue;
                }
                if (op != 3) throw new InvalidDataException("Unknown sync field operation");
                r.ReadByte();
                ushort handle = r.ReadUShort();
                var data = r.ReadArraySegmentAndSize();
                r.ReadBytesSegment(5 * r.ReadUShort());
                if (!fields.TryGetValue(handle, out var name) || data.Count == 0) continue;
                string text = Encoding.UTF8.GetString(data.Array, data.Offset, data.Count);
                if (!changes.TryGetValue(id, out var rows)) changes.Add(id, rows = new());
                rows.Add((index, name, text == "null" || text == "<unavailable>" ? null : text.Trim('"')));
            }
        }

        public void Fill(Take take, int index, ReplayActorInfo actor)
        {
            if (disabled) return;
            while (next <= index)
            {
                using var reader = NetworkReaderPool.Get(ItemFrame.Extension(take.Read(next)));
                skipped.ReadTracks(reader, true);
                Observe(next, skipped.Sync);
            }
            if (!changes.TryGetValue(actor.NetId, out var rows)) return;
            foreach (var row in rows)
            {
                if (row.Index > index) break;
                switch (row.Field)
                {
                    case null: actor.PlayerId = null; actor.SyncedUserId = actor.Badge = null; break;
                    case "_playerId":
                    case "PlayerId":
                        if (int.TryParse(row.Value?.Replace("Value=", ""), out int pid)) actor.PlayerId = pid;
                        break;
                    case "_myText": actor.Badge = row.Value; break;
                    case "SyncedUserId": actor.SyncedUserId = row.Value; break;
                    case "_myNickSync": if (string.IsNullOrEmpty(actor.Nickname)) actor.Nickname = row.Value; break;
                }
            }
        }

        public void Disable(Exception ex)
        {
            disabled = true;
            LabApi.Features.Console.Logger.Warn("Replay identity data unavailable: " + ex.Message);
        }
    }

    public sealed partial class Director
    {
        internal static bool ActorInfo(Player player, out ReplayActorInfo info)
        {
            info = null;
            if (player == null || player.IsDestroyed) return false;
            foreach (var p in playing)
            {
                if (!p.Stage.ActorInfo(player.ReferenceHub, p.Source, out info)) continue;
                info.PlaybackId = p.Id;
                info.Recording = p.Name;
                return true;
            }
            return false;
        }

        static string Plain(string text) => (text ?? "").Replace('<', '＜').Replace('>', '＞').Replace('\r',' ').Replace('\n',' ');

        internal static void RequestedRaPlayerInfo(PlayerRequestedRaPlayerInfoEventArgs e)
        {
            if (!ActorInfo(e.Target, out var actor)) return;
            // Keep the RA data prefix. Clipboard fields must not retain the substitute's identity.
            var b = e.InfoBuilder;
            b.Clear().Append('$').Append(new RemoteAdmin.Communication.RaPlayer().DataId).Append(" <color=white>Nickname: ")
                .Append(Plain(actor.Nickname)).Append("\nReplay @").Append(actor.PlaybackId).Append(" · ")
                .Append(Plain(actor.Recording)).Append(" · netId ").Append(actor.NetId);
            e.PlayerIdBuilder.Clear();
            e.UserIdBuilder.Clear();
            e.IpBuilder.Clear();
            b.Append("\nPlayer ID: ");
            if (actor.PlayerId is int pid)
            {
                b.Append(pid).Append(" <link=CP_ID>Copy</link>");
                e.PlayerIdBuilder.Append(pid);
            }
            else b.Append("(not recorded)");
            b.Append("\nIP Address: ").Append(e.IsSensitiveInfo ? "(not recorded)" : "[REDACTED]");
            if (e.HasUserIdPerms)
            {
                b.Append("\nSynced User ID: ");
                if (!string.IsNullOrEmpty(actor.SyncedUserId))
                {
                    b.Append(Plain(actor.SyncedUserId)).Append(" <link=CP_USERID>Copy</link>");
                    e.UserIdBuilder.Append(actor.SyncedUserId);
                }
                else b.Append("(not recorded)");
            }
            if (!string.IsNullOrEmpty(actor.Badge)) b.Append("\nServer role: ").Append(Plain(actor.Badge));
            if (e.Player?.HasPermission(PlayerPermissions.GameplayData) == true)
            {
                b.Append("\nClass: ").Append(actor.Role);
                if (actor.Health.HasValue)
                    b.AppendFormat(" [HP: {0:0.#}] [AHP: {1:0.#}] [HS: {2:0.#}]", actor.Health, actor.ArtificialHealth, actor.HumeShield);
                b.Append("\nPosition: ").Append(actor.Position).Append("\nActive flag(s): ").Append(actor.Flags);
            }
            b.Append("</color>");
        }
    }
}
