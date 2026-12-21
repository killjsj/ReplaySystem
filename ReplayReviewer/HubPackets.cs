using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReplaySystem;

namespace ReplayReviewer;

// SCPSL 15 player prefab. Only accept component layouts whose size check agrees
// with Mirror. Partial recordings can begin with deltas, without a SpawnMessage.
internal sealed class HubPackets
{
    internal readonly record struct Value(string Component, string Name, string Type, string Text);
    readonly Dictionary<SyncEntity, Dictionary<(int Slot, string Name), SyncSeries>> pending = new();

    public static List<Value> Read(Wire r, int slot, bool initial, int length)
    {
        var values = new List<Value>();
        if (slot is not (0 or 1 or 3 or 7 or 8 or 9 or 14 or 16 or 17 or 19 or 20))
        {
            r.Skip(length);
            return values;
        }
        long begin = r.BaseStream.Position;
        if (!initial && r.ReadUInt64() != 0) throw new InvalidDataException("Unexpected SyncObject mask");
        ulong bits = initial ? ulong.MaxValue : r.ReadUInt64();
        bool Has(int i) => (bits & (1UL << i)) != 0;
        void Field(int bit, string component, string name, string type)
        {
            if (!Has(bit)) return;
            string text = type switch
            {
                "String" => r.Text(),
                "UInt16" => r.ReadUInt16().ToString(),
                "Int32" => r.ReadInt32().ToString(),
                "Boolean" => r.ReadBoolean().ToString(),
                "Single" => r.Float().ToString("R"),
                "RecyclablePlayerId" => r.PlayerId().ToString(),
                _ => throw new InvalidDataException()
            };
            values.Add(new(component, name, type, text));
        }
        switch (slot)
        {
            case 0:
                Field(0, "ServerRoles", "_myText", "String");
                Field(1, "ServerRoles", "_myColor", "String");
                Field(2, "ServerRoles", "GlobalBadge", "String");
                Field(3, "ServerRoles", "GlobalBadgeSignature", "String");
                Field(4, "ServerRoles", "HideFromPlayerList", "Boolean");
                break;
            case 1:
                Field(0, "CharacterClassManager", "Pastebin", "String");
                Field(1, "CharacterClassManager", "MaxPlayers", "UInt16");
                Field(2, "CharacterClassManager", "RoundStarted", "Boolean");
                break;
            case 3:
                Field(0, "NicknameSync", "ViewRange", "Single");
                Field(1, "NicknameSync", "_customPlayerInfoString", "String");
                Field(2, "NicknameSync", "_playerInfoToShow", "Int32");
                Field(3, "NicknameSync", "_myNickSync", "String");
                Field(4, "NicknameSync", "_displayName", "String");
                break;
            case 7: Field(0, "PlayerAuthenticationManager", "SyncedUserId", "String"); break;
            case 8: Field(0, "EncryptedChannelManager", "ServerRandom", "String"); break;
            case 9: Field(0, "QueryProcessor", "OverridePasswordEnabled", "Boolean"); break;
            case 14: Field(0, "ServerTime", "timeFromStartup", "Int32"); break;
            case 16: Field(0, "ReferenceHub", "_playerId", "RecyclablePlayerId"); break;
            case 17: Field(0, "AspectRatioSync", "XScreenEdge", "Single"); break;
            case 19:
                if (Has(0)) r.Skip(6); // CurItem comes from the take, with its serial reference.
                Field(1, "Inventory", "_syncStaminaModifier", "Single");
                Field(2, "Inventory", "_syncMovementLimiter", "Single");
                Field(3, "Inventory", "_syncMovementMultiplier", "Single");
                Field(4, "Inventory", "_syncSprintMultiplier", "Single");
                break;
            case 20: Field(0, "SearchCoordinator", "_rayDistance", "Single"); break;
        }
        if (((r.BaseStream.Position - begin) & 255) != length) throw new InvalidDataException("Player component size");
        return values;
    }

    public void Observe(Recording take, Recorder.Entry e)
    {
        if (e.Incoming || e.Data.Length < 10 || e.MessageType == null) return;
        bool initial = e.MessageType.EndsWith("SpawnMessage", StringComparison.Ordinal);
        if (!initial && !e.MessageType.EndsWith("EntityStateMessage", StringComparison.Ordinal)) return;
        double ms = e.Time.TotalMilliseconds;
        int i = take.Find(ms);
        if (take.Time(i) < ms && ++i >= take.Count) return;
        var snapshot = take.At(i);
        uint id = BitConverter.ToUInt32(e.Data, 2);
        if (!snapshot.PartialSync || !snapshot.Actors.ContainsKey(id) || !snapshot.Sync.TryGetValue(id, out var obj)) return;
        try
        {
            using var message = new Wire(e.Data);
            message.Skip(6);
            if (initial) message.Skip(54);
            using var body = message.Block();
            if (message.Left != 0 || body.Left == 0) return;
            ulong mask = NetworkPreview.Mask(body);
            for (int slot = 0; mask != 0; slot++, mask >>= 1)
            {
                if ((mask & 1) == 0) continue;
                foreach (var v in Read(body, slot, initial, body.ReadByte()))
                {
                    if (!pending.TryGetValue(obj, out var fields)) pending.Add(obj, fields = new());
                    if (!fields.TryGetValue((slot, v.Name), out var series))
                        fields.Add((slot, v.Name), series = new((byte)slot, new(v.Component, v.Component, v.Name, v.Type, "NPR")));
                    if (series.History.Count > 0 && series.History[^1].Frame == i)
                        series.History.RemoveAt(series.History.Count - 1);
                    if (series.History.Count == 0 || series.History[^1].Text != v.Text)
                        series.History.Add(new(i, v.Text, []));
                }
            }
        }
        catch (Exception error) when (error is EndOfStreamException or InvalidDataException or OverflowException)
        {
            // Other builds may use a different prefab. Keep the original message row.
        }
    }

    public void Commit()
    {
        foreach (var (entity, fields) in pending)
        {
            int key = -1;
            foreach (var series in fields.Values)
            {
                if (entity.Fields.Values.Any(s => s.Field.Component == series.Field.Component &&
                    s.Field.Name == series.Field.Name)) continue;
                entity.Fields.Add(key--, series);
            }
        }
    }
}
