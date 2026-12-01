using System.Text.Json.Nodes;

namespace SoulRipper;

// JSON encoding of what crosses the process boundary between the discovery
// orchestrator and its workers.
internal static class Wire
{
    public static JsonObject Encode(ProbeContext c) => new()
    {
        ["apu_pcs"] = Longs(c.ApuPcs.Select(x => (long)x)),
        ["min_sp"] = c.MinSp,
        ["max_sp"] = c.MaxSp,
        ["guarded"] = Longs(c.Guarded.Select(x => (long)x)),
        ["consumers"] = new JsonArray((c.Consumers ?? Array.Empty<ConsumerRule>())
            .Select(r => (JsonNode)Longs(new long[] { r.Address, r.Pc, r.IdleValue })).ToArray()),
        ["call_mode"] = c.CallMode,
        ["driver_reads"] = Longs((c.DriverReads ?? Array.Empty<uint>()).Select(x => (long)x)),
        ["driver_banks"] = new JsonArray((c.DriverBanks ?? Array.Empty<DriverBank>())
            .Select(b => (JsonNode)new JsonArray((long)b.Address, (long)b.Bytes)).ToArray()),
        ["rebase"] = c.Rebase is { } pokes
            ? new JsonArray(pokes.Select(p => (JsonNode)Longs(new long[] { p.Address, p.Value })).ToArray())
            : null,
        ["frozen"] = new JsonArray(c.Frozen.Select(kv => (JsonNode)Longs(new long[] { kv.Key, kv.Value })).ToArray()),
        ["checksum"] = c.BaseChecksum.ToString(),
    };

    public static ProbeContext DecodeContext(JsonNode n)
    {
        var rebase = n["rebase"]?.AsArray();
        var consumers = n["consumers"]?.AsArray()
            .Select(r => new ConsumerRule((uint)(long)r![0]!, (uint)(long)r[1]!, (byte)(long)r[2]!)).ToList();
        var driverBanks = n["driver_banks"]?.AsArray()
            .Select(b => new DriverBank((uint)(long)b![0]!, (uint)(long)b[1]!)).ToArray();
        return new ProbeContext(
            UInts(n["apu_pcs"]!),
            (long)n["min_sp"]!,
            (long)n["max_sp"]!,
            UInts(n["guarded"]!),
            rebase?.Select(p => ((uint)(long)p![0]!, (byte)(long)p[1]!)).ToList(),
            n["frozen"]!.AsArray().ToDictionary(p => (uint)(long)p![0]!, p => (byte)(long)p![1]!),
            ulong.Parse((string)n["checksum"]!),
            consumers ?? new List<ConsumerRule>(),
            (bool?)n["call_mode"] ?? false,
            n["driver_reads"] is { } dr ? UInts(dr) : Array.Empty<uint>(),
            driverBanks ?? Array.Empty<DriverBank>());
    }

    public static JsonObject Encode(AddressReport r) => new()
    {
        ["a"] = (long)r.Address,
        ["base"] = r.BaseValue,
        ["r"] = new JsonArray(r.Responses.Select(x => (JsonNode)new JsonArray(
            x.Value, x.Signature.ToString(), x.Consumed, x.Restored)).ToArray()),
        ["c"] = Longs(r.Consumers.Select(x => (long)x)),
        ["call"] = r.IsCall,
    };

    public static AddressReport DecodeAddress(JsonNode n) => new(
        (uint)(long)n["a"]!,
        (byte)(int)n["base"]!,
        n["r"]!.AsArray().Select(x => new Response(
            (byte)(int)x![0]!, ulong.Parse((string)x[1]!), (bool)x[2]!, (bool)x[3]!)).ToList(),
        n["c"] is { } c ? UInts(c) : Array.Empty<uint>(),
        (bool?)n["call"] ?? false);

    public static JsonObject Encode(Sound s)
    {
        var hasOffsets = s.WriteOffsets is { Count: > 0 } off && off.Any(o => o > 0);
        var obj = new JsonObject
        {
            ["a"] = (long)s.Address,
            ["v"] = s.Value,
            ["kind"] = s.Kind,
            ["end"] = s.End,
            ["frames"] = s.Frames,
            ["loop_start"] = s.LoopStart,
            ["loop_frames"] = s.LoopFrames,
            ["channels"] = Ints(s.Channels),
            ["hash"] = s.Hash.ToString(),
            ["init"] = new JsonArray(s.Init.Select(w => (JsonNode)Longs(new long[] { w.Address, w.Value })).ToArray()),
            ["writes"] = new JsonArray(s.Writes.Select((w, i) => (JsonNode)(hasOffsets
                ? Longs(new long[] { w.Frame, w.Address, w.Value, s.WriteOffsets![i] })
                : Longs(new long[] { w.Frame, w.Address, w.Value }))).ToArray()),
            ["samples"] = new JsonArray((s.Samples ?? new()).Select(b =>
                (JsonNode)new JsonArray(b.Frame, (long)b.Address, Convert.ToBase64String(b.Data))).ToArray()),
            ["call"] = s.IsCall,
        };
        return obj;
    }

    public static Sound DecodeSound(JsonNode n)
    {
        var rawWrites = n["writes"]!.AsArray();
        var writes = new List<(int, uint, byte)>(rawWrites.Count);
        List<int>? offsets = null;
        for (var i = 0; i < rawWrites.Count; i++)
        {
            var x = rawWrites[i]!.AsArray();
            writes.Add(((int)x[0]!, (uint)(long)x[1]!, (byte)(int)x[2]!));
            if (x.Count > 3)
            {
                offsets ??= Enumerable.Repeat(0, rawWrites.Count).ToList();
                offsets[i] = (int)x[3]!;
            }
        }
        return new Sound(
            (uint)(long)n["a"]!,
            (byte)(int)n["v"]!,
            (string)n["kind"]!,
            (string)n["end"]!,
            (int)n["frames"]!,
            (int?)n["loop_start"],
            (int?)n["loop_frames"],
            n["channels"]!.AsArray().Select(x => (int)x!).ToArray(),
            ulong.Parse((string)n["hash"]!),
            n["init"]!.AsArray().Select(x => ((uint)(long)x![0]!, (byte)(int)x[1]!)).ToList(),
            writes,
            n["samples"]?.AsArray().Select(x => ((int)x![0]!, (uint)(long)x[1]!, Convert.FromBase64String((string)x[2]!))).ToList(),
            (bool?)n["call"] ?? false,
            offsets);
    }

    private static JsonArray Ints(IEnumerable<int> values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static JsonArray Longs(IEnumerable<long> values) => new(values.Select(v => (JsonNode)v).ToArray());

    private static uint[] UInts(JsonNode n) => n.AsArray().Select(x => (uint)(long)x!).ToArray();
}
