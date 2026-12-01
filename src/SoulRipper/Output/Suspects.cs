namespace SoulRipper.Output;

// Flags sounds that are probably not real entries of the game's sound list.
internal static class Suspects
{
    // Request IDs index tables: valid IDs form a mostly contiguous run from the
    // lowest one, and values past a long silent gap read garbage pointers.
    public const int Gap = 8;

    // Shortest plausible real music loop (~0.5 s NTSC / 0.6 s PAL): shorter
    // loops classified as music (0.02-0.4 s) are stuck-note pointer garbage
    // (The NewZealand Story out-of-range $008C/$008E values) while preserving
    // brief 1-second menu or low-health loops.
    public const int MinMusicLoopFrames = 30;

    // Values past a long run of values that produced nothing new on the same
    // queue (garbage table reads), multi-bit values on bit-flag queues (two
    // effects requested at once), and unnamed garbage music (sub-second buzz
    // loops, or out-of-range / SFX-queue 240 s max-cap captures when the rip
    // already has real looping music). When a community rip lists the values
    // it requests on a queue, the other values of that queue are suspect.
    public static HashSet<Sound> Find(IEnumerable<Sound> sounds,
        IReadOnlyDictionary<uint, HashSet<byte>>? known = null,
        IReadOnlySet<string>? named = null)
    {
        var all = sounds.ToList();
        var suspects = new HashSet<Sound>();
        // Cross-queue deduplication can place Q's aliases on another twin
        // queue's sound (e.g. $008D_01..$008D_14 stored as aliases on $008C),
        // so collect every responding value for each queue across all sounds.
        var aliasesByQueue = all
            .SelectMany(s => s.Aliases.Select(ParseId))
            .GroupBy(p => p.Address)
            .ToDictionary(g => g.Key, g => g.Select(p => p.Value).ToHashSet());

        foreach (var group in all.GroupBy(s => s.Address))
        {
            if (known?.GetValueOrDefault(group.Key) is { } listed)
            {
                suspects.UnionWith(group.Where(s => !IsKnownOn(s, group.Key, listed, known)));
                continue;
            }
            var items = group.ToList();
            if (IsBitFlagQueue(items, group.Key))
            {
                suspects.UnionWith(items.Where(s => !IsPowerOfTwo(s.Value)));
                continue;
            }
            var responding = items.Select(s => s.Value)
                .Concat(aliasesByQueue.GetValueOrDefault(group.Key) ?? Enumerable.Empty<byte>())
                .Distinct().Order().ToList();
            // Single-queue drivers often keep music and SFX in separate ID
            // blocks with reserved space between them (e.g. Sega SMPS: $81-$93
            // music, gap $94-$9F, then $A0-$D0 SFX). Keep the first run plus
            // any later dense table of distinct sounds (>= 8 items covering
            // >= 75% of its span); sparse values past a gap remain suspect.
            var byValue = items.ToLookup(s => s.Value);
            var runs = SplitRuns(responding, Gap);
            var kept = new HashSet<byte>();
            for (var i = 0; i < runs.Count; i++)
            {
                var run = runs[i];
                if (i == 0)
                {
                    kept.UnionWith(run);
                    continue;
                }
                var distinctInRun = run.Count(v => byValue[v].Any());
                var span = run[^1] - run[0] + 1;
                if (distinctInRun >= 8 && distinctInRun * 4 >= span * 3)
                    kept.UnionWith(run);
            }
            suspects.UnionWith(items.Where(s => !kept.Contains(s.Value)));
        }

        // Flag unnamed garbage "music" once the rip already has real looping
        // music tracks: stuck-note buzz loops (< MinMusicLoopFrames), plus
        // 240 s unlooped max captures that sit on an SFX-only queue or outside
        // the value span of a queue's real looping tracks (preserving any real
        // unlooped track inside the table even offline).
        var realLoops = all.Where(s => s.Kind == "music" && s.End == "loop" && s.LoopFrames >= MinMusicLoopFrames).ToList();
        if (realLoops.Count >= 2)
        {
            var loopSpanByQueue = realLoops
                .GroupBy(s => s.Address)
                .ToDictionary(g => g.Key, g => (Min: g.Min(s => s.Value), Max: g.Max(s => s.Value)));
            foreach (var s in all)
            {
                if (s.Kind != "music" || IsNamed(s, named) || IsKnownAny(s, known))
                    continue;
                if (s.End == "loop" && s.LoopFrames < MinMusicLoopFrames)
                    suspects.Add(s);
                else if (s.End == "max"
                         && (!loopSpanByQueue.TryGetValue(s.Address, out var span)
                             || s.Value < span.Min || s.Value > span.Max))
                    suspects.Add(s);
            }
        }
        return suspects;
    }

    private static List<List<byte>> SplitRuns(List<byte> sorted, int maxGap)
    {
        var runs = new List<List<byte>>();
        foreach (var v in sorted)
        {
            if (runs.Count == 0 || v - runs[^1][^1] > maxGap)
                runs.Add(new List<byte> { v });
            else
                runs[^1].Add(v);
        }
        return runs;
    }

    private static bool IsKnownOn(Sound s, uint queue, HashSet<byte> listed, IReadOnlyDictionary<uint, HashSet<byte>> known) =>
        listed.Contains(s.Value)
        || s.Aliases.Any(a => ParseId(a) is var (addr, val) && (addr == queue ? listed.Contains(val) : known.TryGetValue(addr, out var other) && other.Contains(val)));

    private static bool IsKnownAny(Sound s, IReadOnlyDictionary<uint, HashSet<byte>>? known)
    {
        if (known is null) return false;
        if (known.TryGetValue(s.Address, out var own) && own.Contains(s.Value)) return true;
        return s.Aliases.Any(a => ParseId(a) is var (addr, val) && known.TryGetValue(addr, out var other) && other.Contains(val));
    }

    private static bool IsNamed(Sound s, IReadOnlySet<string>? named) =>
        named is not null && s.Aliases.Prepend(s.Id).Any(named.Contains);

    private static IEnumerable<byte> SameQueueAliases(Sound s, uint queue) =>
        s.Aliases.Select(ParseId).Where(p => p.Address == queue).Select(p => p.Value);

    private static (uint Address, byte Value) ParseId(string id)
    {
        var parts = id.Split('_');
        return (Convert.ToUInt32(parts[0], 16), Convert.ToByte(parts[1], 16));
    }

    private static bool IsPowerOfTwo(byte v) => v > 0 && (v & (v - 1)) == 0;

    // A queue where each bit requests one effect (SMB3 style): the single bits
    // all play distinct sounds and most multi-bit values repeat the sound of
    // one of their own bits.
    private static bool IsBitFlagQueue(List<Sound> group, uint queue)
    {
        var singles = group.Count(s => IsPowerOfTwo(s.Value));
        var multi = group.SelectMany(s => SameQueueAliases(s, queue).Select(v => (Owner: s, Value: v)))
            .Where(a => !IsPowerOfTwo(a.Value)).ToList();
        var ownBit = multi.Count(a => IsPowerOfTwo(a.Owner.Value) && (a.Value & a.Owner.Value) != 0);
        var others = multi.Count - ownBit + group.Count(s => !IsPowerOfTwo(s.Value));
        return singles >= 4 && ownBit > others;
    }
}
