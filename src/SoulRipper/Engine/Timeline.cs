using SoulRipper.Machines;

namespace SoulRipper;

// Sound-chip writes grouped by frame, in bus order, with optional intra-frame
// 44.1 kHz sample offsets (used by Mega Drive YM2612 DAC streams).
internal sealed class Timeline
{
    private const int TailFrames = 60;   // about a second

    public List<List<(uint Address, byte Value)>> Frames { get; } = new();
    public List<List<int>> Offsets { get; } = new();

    public int Count => Frames.Count;

    private (int Count, List<List<(uint, byte)>> Frames)? tail;

    public ulong FrameHash(int frame)
    {
        var h = 1469598103934665603UL;
        foreach (var (a, v) in Frames[frame])
            h = (h ^ ((ulong)a << 8 | v)) * 1099511628211UL;
        return h;
    }

    // Writes of `frame` that the reference did not make in its same frame
    // (multiset difference, order preserved). Concurrent music cancels out.
    // Past its end the reference is taken to keep writing as in its last
    // second, which is what a silenced driver keeps doing: otherwise a sound
    // that outlasts it (SMB2's title music) never ends and loops on the idle
    // writes. Any frame of that second will do: SML's idle driver writes twice
    // in one frame of 14, and against the last frame alone those second
    // writes made Can-Can loop on silence.
    public List<(uint Address, byte Value)> DiffFrame(int frame, Timeline reference) =>
        DiffFrameWithOffsets(frame, reference).Writes;

    public (List<(uint Address, byte Value)> Writes, List<int> Offsets) DiffFrameWithOffsets(int frame, Timeline reference)
    {
        var mine = Frames[frame];
        var mineOff = frame < Offsets.Count ? Offsets[frame] : null;
        if (reference.Count == 0)
            return (mine.ToList(), mineOff?.ToList() ?? Enumerable.Repeat(0, mine.Count).ToList());
        if (frame < reference.Count)
            return Except(mine, mineOff, reference.Frames[frame]);

        (List<(uint, byte)> Writes, List<int> Offsets)? best = null;
        foreach (var idle in reference.Tail())
        {
            var diff = Except(mine, mineOff, idle);
            if (best == null || diff.Writes.Count < best.Value.Writes.Count) best = diff;
            if (best.Value.Writes.Count == 0) break;
        }
        return best!.Value;
    }

    private static (List<(uint Address, byte Value)> Writes, List<int> Offsets) Except(
        List<(uint Address, byte Value)> mine, List<int>? mineOff, List<(uint Address, byte Value)> other)
    {
        var pool = new Dictionary<(uint, byte), int>();
        var hasPsg = false;
        foreach (var w in other)
        {
            if (w.Address == SoundChip.MegaDrivePsg) hasPsg = true;
            else pool[w] = pool.GetValueOrDefault(w) + 1;
        }
        if (!hasPsg)
        {
            for (var i = 0; i < mine.Count; i++)
                if (mine[i].Address == SoundChip.MegaDrivePsg) { hasPsg = true; break; }
        }

        // SN76489 PSG uses one port for latch+data pairs: subtracting individual
        // bytes can strip a latch and apply the leftover data byte to the wrong
        // channel. Cancel PSG writes only as complete latch+data commands.
        HashSet<int>? cancelledPsg = null;
        if (hasPsg)
        {
            var psgPool = new Dictionary<string, int>();
            foreach (var cmd in PsgCommands(other))
                psgPool[cmd.Key] = psgPool.GetValueOrDefault(cmd.Key) + 1;
            cancelledPsg = new HashSet<int>();
            foreach (var cmd in PsgCommands(mine))
            {
                if (psgPool.TryGetValue(cmd.Key, out var n) && n > 0)
                {
                    psgPool[cmd.Key] = n - 1;
                    cancelledPsg.UnionWith(cmd.Indices);
                }
            }
        }

        var result = new List<(uint, byte)>();
        var offsets = new List<int>();
        for (var i = 0; i < mine.Count; i++)
        {
            var w = mine[i];
            if (w.Address == SoundChip.MegaDrivePsg)
            {
                if (cancelledPsg is not null && cancelledPsg.Contains(i)) continue;
            }
            else if (pool.TryGetValue(w, out var n) && n > 0)
            {
                pool[w] = n - 1;
                continue;
            }
            result.Add(w);
            offsets.Add(mineOff is not null && i < mineOff.Count ? mineOff[i] : 0);
        }
        return (result, offsets);
    }

    // Groups SN76489 PSG writes into atomic commands: each latch byte (bit 7 = 1)
    // plus any following data bytes (bit 7 = 0) before the next latch.
    private static List<(string Key, List<int> Indices)> PsgCommands(List<(uint Address, byte Value)> writes)
    {
        var cmds = new List<(string Key, List<int> Indices)>();
        var bytes = new List<byte>();
        var indices = new List<int>();
        void Flush()
        {
            if (bytes.Count == 0) return;
            cmds.Add((Convert.ToHexString(bytes.ToArray()), indices));
            bytes = new List<byte>();
            indices = new List<int>();
        }
        for (var i = 0; i < writes.Count; i++)
        {
            var (a, v) = writes[i];
            if (a != SoundChip.MegaDrivePsg) continue;
            if ((v & 0x80) != 0)
                Flush();
            bytes.Add(v);
            indices.Add(i);
            if ((v & 0x80) == 0 && bytes.Count == 1)
                Flush(); // orphan leading data byte with no latch in this frame
        }
        Flush();
        return cmds;
    }

    // The distinct frames of the timeline's last second.
    private List<List<(uint, byte)>> Tail()
    {
        if (tail is { } cached && cached.Count == Count)
            return cached.Frames;

        var start = Math.Max(0, Count - TailFrames);
        var frames = Enumerable.Range(start, Count - start).DistinctBy(FrameHash).Select(f => Frames[f]).ToList();
        tail = (Count, frames);
        return frames;
    }
}

// Records sound-chip writes of a machine frame by frame.
internal static class Recorder
{
    public static Timeline Record(IMachine m, int frames, Func<int, bool>? afterFrame = null) =>
        Extend(m, new Timeline(), frames, afterFrame);

    // Runs up to `frames` more frames, appending to `timeline`; `afterFrame`
    // returns false to stop early.
    public static Timeline Extend(IMachine m, Timeline timeline, int frames, Func<int, bool>? afterFrame = null)
    {
        List<(uint, byte)>? current = null;
        List<int>? currentOffsets = null;
        var previous = m.Write;
        m.Write = (a, v, pc) =>
        {
            previous?.Invoke(a, v, pc);
            if (m.Chip.Owns(a))
            {
                current!.Add((a, v));
                currentOffsets!.Add(m.FrameSampleOffset);
            }
        };
        try
        {
            for (var i = 0; i < frames; i++)
            {
                current = new List<(uint, byte)>();
                currentOffsets = new List<int>();
                timeline.Frames.Add(current);
                timeline.Offsets.Add(currentOffsets);
                m.RunFrames(1);
                if (afterFrame != null && !afterFrame(timeline.Count - 1))
                    break;
            }
        }
        finally
        {
            m.Write = previous;
        }
        return timeline;
    }
}
