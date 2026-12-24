using System.Diagnostics;
using ReplayReviewer;
using ReplaySystem;
using Godot;

if (args.FirstOrDefault() == "--roundtrip")
{
    foreach (var path in args.Skip(1))
    {
        using var input = new Take(path);
        var temp = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".take");
        try
        {
            using (var output = new Take(temp, input.Seed, input.Layout, input.Region))
                for (int i = 0; i < input.FrameCount; ++i)
                {
                    output.Append(input.TimeAt(i), input.Read(i));
                    if (i % 24 == 0) Thread.Sleep(8);
                }
            using var result = new Take(temp);
            Check(input.FrameCount == result.FrameCount && !result.Recovered, "complete file");
            for (int i = input.FrameCount - 1; i >= 0; --i)
                Check(input.TimeAt(i) == result.TimeAt(i) && input.Read(i).AsSpan().SequenceEqual(result.Read(i)), "frame mismatch");
            Console.WriteLine($"PASS {Path.GetFileName(path)} {input.FrameCount} frames {new FileInfo(path).Length} -> {new FileInfo(temp).Length}");
        }
        finally { File.Delete(temp); }
    }
    return;
}

if (args.FirstOrDefault() == "--hub")
{
    uint id = uint.Parse(args[2]);
    int ms = int.Parse(args[3]);
    var data = Recording.Open(args[1], autoPair: args.Length < 5);
    if (args.Length > 4 && data.Network)
    {
        using var reader = new Recorder.Player(args[1]);
        var kinds = new Dictionary<string, int>();
        reader.ReadUntil(TimeSpan.MaxValue, e =>
        {
            var kind = e.MessageType?.Split('.').Last() ?? "?";
            bool matches = e.Data.Length >= 6 && BitConverter.ToUInt32(e.Data, 2) == id;
            if (matches && kind == "EntityStateMessage")
            {
                using var packet = new Wire(e.Data);
                packet.Skip(6);
                using var body = packet.Block();
                ulong mask = NetworkPreview.Mask(body);
                for (int slot = 0; mask != 0; ++slot, mask >>= 1)
                {
                    if ((mask & 1) == 0) continue;
                    string label = $"slot {slot}";
                    kinds[label] = kinds.GetValueOrDefault(label) + 1;
                }
            }
            if (matches || kind.Contains("Player") || kind.Contains("Role") || kind.Contains("Spawn") || kind.Contains("Identity"))
            {
                var k = (matches ? "target " : "") + kind;
                kinds[k] = kinds.GetValueOrDefault(k) + 1;
            }
        }, copy: false);
        foreach (var k in kinds) Console.WriteLine($"{k.Key} {k.Value}");
    }
    int frame = data.Find(ms);
    var snapshot = data.At(frame);
    if (id == 0) id = snapshot.Actors.Keys.First();
    Console.WriteLine($"netId={id} index={frame} paired={data.Paired} actor={snapshot.Actors.ContainsKey(id)}");
    if (snapshot.Sync?.TryGetValue(id, out var obj) == true)
        foreach (var series in obj.Fields.Values)
        {
            int at = series.At(frame);
            if (at < 0) continue;
            string value = series.Field.Name is "_playerId" or "netId" or "CurItem" or "CurrentRole.RoleTypeId" or "PlayerId"
                or "roleManager" or "inventory" or "playerStats" or "Mode" or "IsDummy" ? series.History[at].Text : "";
            Console.WriteLine($"{series.Slot} {series.Field.Component}.{series.Field.Name} {value}");
        }
    return;
}

if (args.FirstOrDefault() == "--inspect")
{
    foreach (string path in args.Skip(1))
    {
        var recording = new Recording(path);
        var objects = recording.Frames.Select(f => f.Sync).Where(set => set != null).Distinct().SelectMany(set => set.Values).Distinct().ToArray();
        if (objects.Length != 0)
        {
            var fields = objects.SelectMany(o => o.Fields.Values).ToList();
            Console.WriteLine($"sync {objects.Length} objects, {fields.Count} fields, {fields.Select(f => f.Field).Distinct().Count()} definitions, " +
                $"{fields.Sum(f => f.History.Count - 1)} changes, {fields.Sum(f => f.History.Sum(h => h.Links.Length))} links, " +
                $"{fields.Count(f => f.History.Any(h => h.Text == "<unavailable>"))} unavailable");
            foreach (var series in fields.Where(f => f.History.Count > 1 || f.History[0].Links.Length > 0)
                .DistinctBy(f => f.Field).Take(8))
                Console.WriteLine($"  {series.Field.Component}.{series.Field.Name} ({series.Field.Type}) x{series.History.Count}");
        }
        var poses = recording.Frames.SelectMany(f => f.Actors.Values).Where(a => a.Role is 7 or 31)
            .GroupBy(a => a.Role).Select(g => $"{g.First().Title} {g.Count(a => a.Pos.HasValue)}/{g.Count()}");
        Console.WriteLine($"{Path.GetFileName(path)} {string.Join(", ", poses)} " +
            $"shots={recording.Events.Count(e => e.Kind == Mark.Shot)} measured={recording.Shots.Count} " +
            $"rays={recording.Shots.Sum(e => e.Shot.Rays.Count)} controllers={string.Join(",", recording.Voices.Keys.Where(k => k >= Recording.SpeakerBase).Select(k => k - Recording.SpeakerBase))}");
    }
    return;
}

if (args.Length >= 2)
{
    foreach (string file in args.Skip(1))
    {
        int seed = int.Parse(Path.GetFileNameWithoutExtension(file).Split('-')[1]);
        var facility = new Facility(args[0], seed);
        var expected = File.ReadLines(file).Where(s => s[0] is '1' or '2' or '3')
            .Select(s => s.Replace("(Clone)", "").Replace("CHECKPOINT_EZ_HCZ_B", "HCZ_EZ_Checkpoint Part")
                .Replace("CHECKPOINT_EZ_HCZ_A", "HCZ_EZ_Checkpoint Part")).ToHashSet();
        var actual = facility.Rooms.Where(r => r.Type.Zone != 4).Select(r =>
            FormattableString.Invariant($"{r.Type.Zone}\t{r.Type.Name}\t{r.Type.Shape}\t{r.Center.X:F2}\t{-r.Center.Y:F2}\t{r.Angle:F0}\t{r.Type.Label}")).ToHashSet();
        Console.WriteLine($"{seed}: {actual.Intersect(expected).Count()} / {expected.Count} rooms match");
        foreach (string line in expected.Except(actual).Take(4)) Console.WriteLine("server " + line);
        foreach (string line in actual.Except(expected).Take(4)) Console.WriteLine("review " + line);
        Check(actual.SetEquals(expected), "server layout");
    }
}

static void Check(bool condition, string test)
{
    if (!condition) throw new InvalidDataException(test);
}

static byte[] Encode(Action<BinaryWriter> write)
{
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    write(writer);
    return stream.ToArray();
}

static void Block(BinaryWriter w, byte[] bytes)
{
    w.Write(bytes.Length + 1);
    w.Write(bytes);
}

static void Vec(BinaryWriter w, float x, float y, float z)
{
    w.Write(x); w.Write(y); w.Write(z);
}

static byte[] Frame(bool first) => Encode(w =>
{
    w.Write((ushort)1);
    w.Write(42u); w.Write((sbyte)14);
    Vec(w, 0, 60, 1); w.Write(0f); w.Write(0f); w.Write((ushort)0);
    w.Write(1);
    w.Write((byte)(first ? 0 : 1));
    int offset = (int)w.BaseStream.Position;
    w.Write(0x414d5449);
    Block(w, Encode(map =>
    {
        for (uint id = 1; id <= (first ? 3 : 2); id++)
        {
            map.Write((byte)1); map.Write(id);
            string key = id == 1 ? "map/1/Door/100/0/0" : "map/2/TextToy/0/0/0";
            map.Write((ushort)(key.Length + 1));
            map.Write(System.Text.Encoding.UTF8.GetBytes(key));
            map.Write(new byte[16]);
            Vec(map, id == 2 && !first ? 8 : id, 0, 0);
            Vec(map, 0, 0, 0); map.Write(1f); Vec(map, 1, 1, 1);
            map.Write((byte)1); map.Write((byte)0);
            map.Write(id == 1 ? -1 : 0);
            Block(map, BitConverter.GetBytes(id == 3 ? 2 : id == 1 && !first ? 1 : 0));
            Block(map, []);
        }
    }));
    w.Write(0d);
    Block(w, []); Block(w, []);
    Block(w, [8, 0, 42, 3, 0, 248, 255, 254, 8, 1, 255, 3, 0, 248, 255, 254]);
    Block(w, []);
    Block(w, first ? Encode(s =>
    {
        s.Write((byte)2); s.Write(1u); s.Write(42u); s.Write(0); s.Write((ushort)17);
        s.Write(41); s.Write(23u); s.Write(9u); s.Write(0); s.Write(0);
        Vec(s, 0, 0, 0); Vec(s, 0, 0, 1);
        foreach (float f in new float[] { 30, 33, .1f, .2f, 10, 45, .3f, .4f, .5f, .6f }) s.Write(f);
        s.Write(true);
        for (int n = 0; n < 2; n++)
        {
            s.Write((byte)1); s.Write(1u); Vec(s, 0, 0, 0); Vec(s, 0, 0, 1);
            s.Write((ushort)n);
            if (n == 1) Vec(s, 0, 0, 7);
        }
        s.Write((byte)0); s.Write(1u); s.Write(42u); s.Write(9u);
        s.Write(22.5f); s.Write(true); s.Write((byte)2);
    }) : []);
    Block(w, first ? [0, 17, 0, 1, 17, 0, 2, 17, 0] : []);
    for (int j = 0; j < 4; j++) Block(w, []);
    w.Write((ushort)1);
    w.Write(42u); w.Write((ushort)17); w.Write((ushort)2);
    w.Write((ushort)17); w.Write(41); w.Write((ushort)0);
    w.Write((ushort)18); w.Write(12); w.Write((ushort)(512 + 73));
    w.Write(0);
    w.Write((ushort)(first ? 2 : 0));
    if (first)
        foreach (int type in new[] { 22, 12 })
        {
            w.Write((uint)type); w.Write((ushort)(type + 100)); w.Write(type);
            Vec(w, 2, 60, 3); Vec(w, 0, 0, 0); w.Write(1f); Vec(w, 1, 1, 1);
            w.Write(.65f); w.Write((ushort)(type == 22 ? 40 : 0));
            if (type == 12) { w.Write((byte)129); w.Write(.75f); }
        }
    w.Write((ushort)(first ? 0 : 1));
    if (!first) w.Write(22u);
    w.Write(offset);
});

static void CheckSyncHistory()
{
    var decoder = new SyncPreview();
    var snapshots = new Snapshot[5];
    for (int i = 0; i < snapshots.Length; i++)
    {
        using var reader = new Wire(Encode(w =>
        {
            void Text(string s)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(s);
                w.Write((ushort)(bytes.Length + 1)); w.Write(bytes);
            }
            if (i is 0 or 4)
            {
                w.Write((byte)1); w.Write(77u); Text("Toy");
            }
            if (i == 0)
            {
                w.Write((byte)2); w.Write((ushort)2);
                Text("LightSourceToy"); Text("AdminToyBase"); Text("ServerParentId"); Text("UInt32");
            }
            if (i is 0 or 2 or 4)
            {
                w.Write((byte)3); w.Write(77u); w.Write((byte)3); w.Write((ushort)2);
                Block(w, System.Text.Encoding.UTF8.GetBytes(i == 0 ? "netId 9" : "null"));
                w.Write((ushort)(i == 0 ? 1 : 0));
                if (i == 0) { w.Write((byte)1); w.Write(9u); }
            }
            if (i == 3) { w.Write((byte)0); w.Write(77u); }
        }));
        decoder.Read(reader, snapshots[i] = new Snapshot(), i);
    }
    var obj = snapshots[1].Sync[77];
    var series = obj.Fields.Values.Single();
    Check(series.At(1) == 0 && series.At(2) == 1 && series.History[0].Links.Single().Id == 9, "reference rewind");
    Check(series.Slot == 3 && obj.Matches("serverparent", 0) && obj.Matches("netid 9", 1) &&
        !obj.Matches("netid 9", 2), "search uses current field values");
    Check(!snapshots[3].Sync.ContainsKey(77) && snapshots[4].Sync[77].Fields.Values.Single().At(3) == -1,
        "remove and re-enter netId");
}

CheckSyncHistory();
string stem = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
try
{
    using (var recorder = new Recorder(stem + ".npr", Stopwatch.StartNew(),
        new() { [11846] = "FpcPositionMessage", [7] = "AutosyncMessage", [9] = "VoiceChat.Networking.AudioMessage" }))
    {
        recorder.Record(1, 0, new byte[] { 70, 46, 1, 0, 255, 3, 64, 32, 0, 1, 0, 2, 0, 3 });
        recorder.Record(1, 0, new byte[] { 70, 46, 1, 0, 255, 3, 32, 0, 64, 0, 128 });
        recorder.Record(1, 0, new byte[] { 7,0,1,0,52,16,10,1,32,0,2,0,0,0,3,32,0,1,0,0,0,3 });
        foreach (int session in new[] { 1, 2 })
            recorder.RecordPacket(session, 0, new byte[] { 9, 0, 7, 3, 0, 248, 255, 254 }, false, session, 0);
    }
    var npr = new Recording(stem + ".npr");
    Check(npr.Voices[Recording.SpeakerBase + 7].Count == 1, "broadcast speaker deduplication");
    var actor = npr.At(1).Actors.Values.Single();
    Check(actor.Pos == new Vector3(1,2,3) && actor.Waypoint == 32 && Math.Abs(actor.Yaw - 90) < .01, "FPC delta");
    Check(npr.At(0).Actors.Values.Single().Yaw == 0, "NPR rewind");
    Check(npr.Events.Single().To == new Vector2(2,-3), "NPR tracer");
    using (var take = new Take(stem + ".take", 17))
    {
        take.Append(0, Frame(true));
        take.Append(50, Frame(false));
    }
    var data = new Recording(stem + ".take");
    var player = data.At(0).Sync[42];
    Check(player.Matches("ReferenceHub", 0) && player.Matches("PlayerRoleManager", 0) &&
        !player.Matches("_playerId", 0), "legacy player without spawn");
    var hub = new HubPackets();
    hub.Observe(data, new Recorder.Entry
    {
        Time = TimeSpan.FromMilliseconds(25), MessageType = "Mirror.EntityStateMessage",
        Data = Encode(w =>
        {
            w.Write((ushort)1); w.Write(42u);
            Block(w, Encode(body =>
            {
                body.Write(new byte[] { 250, 0, 0, 1 }); // component mask 1 << 16
                body.Write((byte)17); body.Write(0UL); body.Write(1UL); body.Write((byte)9);
            }));
        })
    });
    hub.Commit();
    var playerId = player.Fields.Values.Single(v => v.Field.Name == "_playerId");
    Check(playerId.At(0) == -1 && playerId.History[playerId.At(1)].Text == "9", "no future player ID on rewind");
    foreach (string extension in new[] { ".take", ".npr" })
    {
        var pair = Recording.Open(stem + extension);
        Check(pair.Paired && !pair.Network && pair.Messages.Count == 5 && pair.Count == 2 && pair.Seed == 17, "pair order");
        Check(pair.MessageAt(pair.Messages[^1].Ms) == 4 && pair.Find(49) == 0, "independent clocks");
        Check(!Recording.Open(stem + extension, autoPair: false).Paired, "single file");
    }
    Check(data.Voices[Recording.SpeakerBase + 42].Count == 2 &&
        data.Voices[Recording.SpeakerBase + 255].Last().Ms == 50, "speaker controllers");
    var shot = data.Events.Single(e => e.Kind == Mark.Shot).Shot;
    Check(shot.Rays.Count == 2 && shot.Rays[1].Hits.Single().Z == 7 && shot.Range == 55, "pellets");
    Check(shot.HasAim && shot.ConeDegrees > 1.1f && shot.ConeDegrees < 1.11f &&
        shot.Offset(Vector3.Back) == Vector2.Zero && shot.Offset(Vector3.Right).X == 90 &&
        shot.Offset(Vector3.Up).Y == -90, "spread and angular coordinates");
    var spreadPlan = shot.PlanView();
    Check(Math.Abs(spreadPlan.Reach - 55) < .001 && Math.Abs(Mathf.RadToDeg(spreadPlan.HalfAngle) -
        shot.ConeDegrees) < .001 && shot.RadiusAt(10) > .19f && shot.Describe().Contains("偏角"), "spread projection");
    Check(shot.Damage.Count == 1 && data.Events.Count(e => e.Kind == Mark.Item) == 3, "damage and use");
    Check(data.At(1).PartialSync && data.At(1).Sync[1].Matches("TargetState", 1), "legacy field decoding");
    Check(data.At(1).World[1].Open && !data.At(0).World[1].Open, "door");
    Check(data.At(1).Resolve(data.At(1).World[3]).Pos.X == 11, "toy hierarchy");
    Check(data.At(0).Resolve(data.At(0).World[3]).Pos.X == 5, "toy rewind");
    var bag = data.At(1).Actors[42].Bag;
    Check(bag[0].Held && bag[0].Serial == 17 && bag[1].State.Contains("73%"), "held and radio");
    Check(data.At(0).Ground[22].Pickup is { Serial: 122, Weight: .65f, Amount: 40 } &&
        !data.At(1).Ground.ContainsKey(22), "pickup delta and rewind");
    Check(data.At(1).Ground[12].Pickup is { Radio: 129, Battery: .75f }, "ground radio");
    Check(data.At(0).Resolve(data.At(0).World[3] with { Parent = 999 }) == null, "missing parent");
    // Exercise recovery of a compressed regional frame, including its trailer.
    string regional = stem + ".regional";
    float[] region = [1, 2, 3, 4, 5, 6];
    using (var take = new Take(regional, 17, 42, region))
    {
        take.Append(0, Frame(true));
        take.Append(50, Frame(false));
    }
    using (var output = File.Open(regional, FileMode.Open, System.IO.FileAccess.ReadWrite))
    {
        using var reader = new BinaryReader(output);
        output.Position = 40;
        Check(reader.ReadInt32() < 0, "compressed frame");
        output.SetLength(output.Length - 3);
    }
    using (var recovered = new Take(regional))
        Check(recovered.Recovered && recovered.Region.SequenceEqual(region) && recovered.FrameCount == 1 &&
            recovered.Read(0).SequenceEqual(Frame(true)), "regional crash recovery");
    Console.WriteLine("PASS ReplayReviewer");
}
finally
{
    File.Delete(stem + ".regional");
    File.Delete(stem + ".take");
    File.Delete(stem + ".npr");
}
