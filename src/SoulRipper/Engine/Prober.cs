using SoulRipper.Machines;

namespace SoulRipper;

internal sealed class DiscoverySettings
{
    public int AnalysisFrames { get; init; } = 90;
    public int ProbeFrames { get; init; } = 8;
    public int DriverWindow { get; init; } = 0x1000;
    public int CallerWindow { get; init; } = 0x80;
    public int ReadsNearWindow { get; init; } = 0x20;
    public int ReadsNearFrames { get; init; } = 4;
    public int MaxCandidates { get; init; } = 768;
    public int ReferenceFrames { get; init; } = 900;
    public int MaxFrames { get; init; } = 60 * 240;
    public int QuietFrames { get; init; } = 60;
    public int MusicMinFrames { get; init; } = 150;
    public bool Rebase { get; init; } = true;
}

// A 4-byte code fingerprint captured at an APU-writing PC while the sound
// driver's bank is mapped, so bank-switched game code sharing the same CPU
// window ($8000-$BFFF NES, $4000-$7FFF GB) is not mistaken for the driver.
internal sealed record DriverBank(uint Address, uint Bytes);

// Where the sound driver is: the code that writes the sound chip, the stack
// range, the RAM the driver reads (candidate request bytes), and every RAM
// byte the driver touches while active (so GameOwnedRam never freezes it).
internal sealed record Analysis(uint[] ApuPcs, long MinSp, long MaxSp, List<uint> Candidates,
    DriverBank[]? DriverBanks = null, uint[]? DriverTouched = null);

internal sealed record Response(byte Value, ulong Signature, bool Consumed, bool Restored);

internal sealed record AddressReport(uint Address, byte BaseValue, List<Response> Responses, uint[]? ConsumerPcs = null, bool IsCall = false)
{
    public int Consumed => Responses.Count(r => r.Consumed);
    public int Restored => Responses.Count(r => r.Restored);
    public int Distinct => Responses.Select(r => r.Signature).Distinct().Count();
    public uint[] Consumers => ConsumerPcs ?? Array.Empty<uint>();

    // A sound request byte is read by the driver and then cleared or rewritten
    // by it, unlike channel state, which responds to pokes but keeps them.
    // Out-of-range IDs make many values respond alike, so only ratios count;
    // and a byte whose every value sounds the same is not choosing sounds.
    // A direct sound routine (Call) has no RAM byte to consume, so distinct
    // chip responses while touching the driver suffice.
    public bool IsTrigger => IsCall
        ? Responses.Count > 0 && Distinct > 1
        : Responses.Count > 0 && Consumed * 2 >= Responses.Count && Restored * 4 >= Responses.Count
          && (Distinct > 1 || Responses.Count == 1);
}

internal sealed record Sound(
    uint Address, byte Value, string Kind, string End, int Frames, int? LoopStart, int? LoopFrames,
    int[] Channels, ulong Hash, List<(uint Address, byte Value)> Init, List<(int Frame, uint Address, byte Value)> Writes,
    List<(int Frame, uint Address, byte[] Data)>? Samples = null, bool IsCall = false, List<int>? WriteOffsets = null)
{
    public static string FormatAddress(uint address) => address <= 0xFFFF ? $"{address:X4}" : $"{address:X6}";
    public static string IdOf(uint address, byte value) => $"{FormatAddress(address)}_{value:X2}";

    public string Id => IdOf(Address, Value);
    public List<string> Aliases { get; } = new();

    // Identifies what a sound plays; requests with the same hash are aliases.
    // Frames count from where the sound starts: a request byte the driver
    // copies to another before playing starts the same sound a frame later
    // (Link's Awakening's hJingle $FFF2 and wActiveJingle $D360), and that
    // delay does not make it another sound. Leading frames that only repeat
    // what every frame writes (its idle driver rewrites NR50 each frame,
    // which jingles keep) are not the start.
    public static ulong HashOf(int? loopStart, IEnumerable<(int Frame, uint Address, byte Value)> writes,
        IEnumerable<(int Frame, uint Address, byte[] Data)> samples)
    {
        var written = writes.ToList();
        var played = samples.ToList();
        var start = Start(written, played);
        var hash = 1469598103934665603UL ^ (ulong)(loopStart - start ?? -1);
        foreach (var (f, a, v) in written.Where(w => w.Frame >= start))
            hash = (hash ^ ((ulong)(f - start) << 32 | (ulong)a << 8 | v)) * 1099511628211UL;
        // The same writes play other sounds if the DMC samples differ.
        foreach (var (f, a, data) in played.Where(b => b.Frame >= start))
        {
            hash = (hash ^ ((ulong)(f - start) << 32 | (ulong)a << 8 | 0xC2)) * 1099511628211UL;
            foreach (var b in data)
                hash = (hash ^ b) * 1099511628211UL;
        }
        return hash;
    }

    // First frame that writes something not written in every frame, or
    // starts a sample.
    internal static int Start(List<(int Frame, uint Address, byte Value)> writes, List<(int Frame, uint Address, byte[] Data)> samples)
    {
        if (writes.Count == 0)
            return samples.Count == 0 ? 0 : samples.Min(b => b.Frame);
        var byFrame = writes.ToLookup(w => w.Frame, w => (w.Address, w.Value));
        var last = writes.Max(w => w.Frame);
        var always = byFrame[0].ToHashSet();
        for (var f = 1; f <= last && always.Count > 0; f++)
            always.IntersectWith(byFrame[f]);
        var first = Enumerable.Range(0, last + 1).FirstOrDefault(f => byFrame[f].Any(w => !always.Contains(w)));
        return samples.Count == 0 ? first : Math.Min(first, samples.Min(b => b.Frame));
    }
}

// A PC authorized to clear a guarded request byte back to its idle value
// (e.g. a fixed-bank dispatcher consuming a ring-buffer slot).
internal sealed record ConsumerRule(uint Address, uint Pc, byte IdleValue);

// Everything a prober needs to rebuild the same base state and run the same
// experiments as any other prober (in this or a worker process).
internal sealed record ProbeContext(
    uint[] ApuPcs, long MinSp, long MaxSp, uint[] Guarded,
    IReadOnlyList<(uint Address, byte Value)>? Rebase, Dictionary<uint, byte> Frozen, ulong BaseChecksum,
    IReadOnlyList<ConsumerRule>? Consumers = null, bool CallMode = false, uint[]? DriverReads = null,
    IReadOnlyList<DriverBank>? DriverBanks = null);

// Runs sound experiments on one machine: from a base state, poke a byte and
// watch what the sound chip does.
internal sealed class Prober
{
    private static readonly byte[] ProbeValues = { 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0x81, 0xA0 };
    private static readonly byte[] CallProbeValues = { 0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x20, 0x40, 0x80, 0xFF };

    private readonly IMachine m;
    private readonly object reachState;
    private readonly DiscoverySettings s;
    private object baseState;
    private ProbeContext ctx = new(Array.Empty<uint>(), uint.MaxValue, 0, Array.Empty<uint>(), null, new(), 0);
    private HashSet<uint> guarded = new();
    private HashSet<(uint Address, uint Pc, byte IdleValue)> consumers = new();
    private HashSet<uint> driverReads = new();
    private DriverBank[] driverBanks = Array.Empty<DriverBank>();
    private readonly Dictionary<uint, byte> guardValues = new();
    private (Timeline Timeline, uint[] StateRam, bool Silent)? reference;
    private bool guarding;
    private bool poking;

    public Prober(IMachine m, object reachState, DiscoverySettings s)
    {
        this.m = m;
        this.reachState = reachState;
        baseState = reachState;
        this.s = s;
        m.Write = OnWrite;
        m.FrameEnded = OnFrameEnded;
    }

    public IMachine Machine => m;

    // Rebuilds the base state the context describes; returns its checksum.
    public ulong Apply(ProbeContext context)
    {
        // The frozen game state is measured on the rebased state, so rebasing
        // runs unfrozen.
        ctx = context with { Frozen = new() };
        guarded = context.Guarded.ToHashSet();
        consumers = (context.Consumers ?? Array.Empty<ConsumerRule>())
            .Select(r => (r.Address, r.Pc, r.IdleValue)).ToHashSet();
        driverReads = (context.DriverReads ?? Array.Empty<uint>()).ToHashSet();
        driverBanks = (context.DriverBanks ?? Array.Empty<DriverBank>()).ToArray();
        reference = null;
        baseState = reachState;
        if (context.Rebase is { } pokes)
        {
            m.LoadState(reachState);
            foreach (var (address, value) in pokes)
                ApplyRequest(address, value);
            Isolated(() => m.RunFrames(120));
            baseState = m.SaveState();
        }
        ctx = context;
        m.LoadState(baseState);
        return Checksum();
    }

    // ---- analysis -----------------------------------------------------------
    // Locates the sound driver (code that writes the sound chip) and the RAM it
    // reads: the candidates for sound request bytes. When the driver lives in a
    // switchable bank (DuckTales, Capcom UNROM/MMC1), its request dispatcher
    // runs in the fixed bank right next to the call into the driver, so RAM
    // read near those external call sites is included too.
    public Analysis Analyze()
    {
        var pcs = new HashSet<uint>();
        var slotPc = new Dictionary<uint, uint>();
        var banks = new HashSet<DriverBank>();
        var callers = new HashSet<uint>();
        var seenStacks = new HashSet<(uint Pc, uint Sp)>();
        var readers = new Dictionary<uint, HashSet<uint>>();
        var writers = new Dictionary<uint, HashSet<uint>>();
        var readFrames = new Dictionary<uint, int>();
        var lastReadFrame = new Dictionary<uint, int>();
        var analysisFrame = 0;
        long minSp = uint.MaxValue, maxSp = 0;

        m.LoadState(baseState);
        Observed((a, _, pc) =>
        {
            if (m.IsWorkRam(a))
                Add(writers, a, pc);
            if (!m.Chip.Owns(a)) return;
            if (pcs.Add(pc) && !m.IsWorkRam(pc))
            {
                var slot = pc >> 12;
                if (!slotPc.TryGetValue(slot, out var probePc))
                    slotPc[slot] = probePc = pc;
                banks.Add(new DriverBank(probePc, CodeBytes(probePc)));
            }
            if (!seenStacks.Add((pc, m.StackPointer))) return;
            var current = pc;
            foreach (var (site, target) in m.CallStack())
            {
                if (Math.Abs((long)target - current) > s.DriverWindow) continue;
                if (Math.Abs((long)site - current) > s.DriverWindow)
                {
                    callers.Add(site);
                    break;
                }
                current = site;
            }
        }, (a, pc) =>
        {
            // Skip instruction fetches of code running from RAM.
            if (m.IsWorkRam(a) && (a < pc || a > pc + 3))
            {
                Add(readers, a, pc);
                if (!lastReadFrame.TryGetValue(a, out var lf) || lf != analysisFrame)
                {
                    lastReadFrame[a] = analysisFrame;
                    readFrames[a] = readFrames.GetValueOrDefault(a) + 1;
                }
            }
        }, () =>
        {
            for (var f = 0; f < s.AnalysisFrames; f++)
            {
                analysisFrame = f;
                m.RunFrames(1);
                minSp = Math.Min(minSp, m.StackPointer);
                maxSp = Math.Max(maxSp, m.StackPointer);
            }
        });

        driverBanks = banks.OrderBy(b => b.Address).ThenBy(b => b.Bytes).ToArray();
        ctx = ctx with { ApuPcs = pcs.Order().ToArray(), MinSp = minSp, MaxSp = maxSp, DriverBanks = driverBanks };
        var callerPcs = callers.Order().ToArray();
        // Polled driver bytes (read in the most frames) come first so large
        // transient data tables (such as Mega Drive Z80 DAC sample fetches)
        // never push polled sound queues past MaxCandidates.
        var inDriver = readers
            .Where(r => OffStack(r.Key) && (ctx.ApuPcs.Length == 0 || r.Value.Any(InDriverAddress)))
            .OrderByDescending(r => readFrames.GetValueOrDefault(r.Key))
            .ThenBy(r => r.Key)
            .Select(r => r.Key);
        var nearCaller = ctx.ApuPcs.Length == 0
            ? Enumerable.Empty<uint>()
            : readers
                .Where(r => OffStack(r.Key) && !r.Value.Any(InDriverAddress) && r.Value.Any(pc => Near(callerPcs, pc, s.CallerWindow)))
                .OrderByDescending(r => readFrames.GetValueOrDefault(r.Key))
                .ThenBy(r => r.Key)
                .Select(r => r.Key);
        var candidates = inDriver.Concat(nearCaller).Take(s.MaxCandidates).Order().ToList();
        var touched = ctx.ApuPcs.Length == 0
            ? Array.Empty<uint>()
            : readers.Where(r => r.Value.Any(InDriverAddress)).Select(r => r.Key)
                .Concat(writers.Where(w => w.Value.Any(InDriverAddress)).Select(w => w.Key))
                .Distinct().Order().ToArray();
        return new Analysis(ctx.ApuPcs, minSp, maxSp, candidates, driverBanks, touched);
    }

    private bool OffStack(uint a) => a < ctx.MinSp - 0x40 || a > ctx.MaxSp + 0x08;

    private bool InDriverAddress(uint pc) => Near(ctx.ApuPcs, pc, s.DriverWindow);

    private bool InDriver(uint pc) => InDriverAddress(pc) && DriverBankMapped(pc);

    // Checks that the sound driver's ROM bank is actually mapped into the
    // window around `pc`. Without this, game code in another switchable bank at
    // $8000-$BFFF (Mr. Gimmick intro banks $10/$1B-$1E, Journey to Silius) is
    // misclassified as driver code and its timers are never frozen. Prefer a
    // fingerprint in `pc`'s own 4 KB slot when one exists before falling back
    // to neighboring slots within DriverWindow.
    private bool DriverBankMapped(uint pc)
    {
        if (driverBanks.Length == 0 || m.IsWorkRam(pc))
            return true;
        var slot = pc >> 12;
        var anySameSlot = false;
        foreach (var b in driverBanks)
        {
            if (b.Address >> 12 != slot) continue;
            anySameSlot = true;
            if (CodeBytes(b.Address) == b.Bytes) return true;
        }
        if (anySameSlot)
            return false;
        var anyNear = false;
        foreach (var b in driverBanks)
        {
            if (Math.Abs((long)b.Address - pc) > s.DriverWindow) continue;
            anyNear = true;
            if (CodeBytes(b.Address) == b.Bytes) return true;
        }
        return !anyNear;
    }

    private uint CodeBytes(uint pc)
    {
        var p = pc <= 0xFFFF ? Math.Min(pc, 0xFFFCu) : Math.Min(pc, 0x00FF_FFFCu);
        return (uint)(m.Peek(p) | (m.Peek(p + 1) << 8)
            | (m.Peek(p + 2) << 16) | (m.Peek(p + 3) << 24));
    }

    private static bool Near(uint[] sorted, uint pc, int window)
    {
        if (sorted.Length == 0) return false;
        var i = Array.BinarySearch(sorted, pc);
        if (i >= 0) return true;
        i = ~i;
        return i < sorted.Length && (long)sorted[i] - pc <= window
               || i > 0 && (long)pc - sorted[i - 1] <= window;
    }

    private static void Add(Dictionary<uint, HashSet<uint>> map, uint key, uint pc)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = new HashSet<uint>();
        if (set.Count < 64) set.Add(pc);
    }

    // ---- probe and sweep ------------------------------------------------------
    // Pokes a few values into each byte (or invokes each candidate routine in
    // CallMode) and, if the sound chip reacts, tries all 256 values.
    public List<AddressReport> Sweep(IReadOnlyList<uint> candidates) =>
        ctx.CallMode ? SweepRoutines(candidates) : SweepRam(candidates);

    private List<AddressReport> SweepRam(IReadOnlyList<uint> candidates)
    {
        m.LoadState(baseState);
        var baseValues = candidates.ToDictionary(c => c, m.Peek);
        var refValues = candidates.ToDictionary(c => c, _ => new byte[s.ProbeFrames]);
        var probeReference = Recorder.Record(m, s.ProbeFrames, f =>
        {
            foreach (var c in candidates) refValues[c][f] = m.Peek(c);
            return true;
        });

        var reports = new List<AddressReport>();
        foreach (var c in candidates)
        {
            var baseValue = baseValues[c];
            var consumerPcs = new HashSet<uint>();
            var responses = ProbeValues.Where(v => v != baseValue)
                .Select(v => Probe(c, v, baseValue, probeReference, refValues[c], consumerPcs)).OfType<Response>().ToList();
            if (responses.Count > 0)
            {
                foreach (var v in Enumerable.Range(0, 256).Select(x => (byte)x))
                    if (v != baseValue && !ProbeValues.Contains(v) && (v != 0 || baseValue != 0)
                        && Probe(c, v, baseValue, probeReference, refValues[c], consumerPcs) is { } r)
                        responses.Add(r);
                responses = responses.OrderBy(r => r.Value).ToList();
            }
            reports.Add(new AddressReport(c, baseValue, responses, consumerPcs.Order().ToArray()));
        }
        return reports;
    }

    private List<AddressReport> SweepRoutines(IReadOnlyList<uint> routines)
    {
        m.LoadState(baseState);
        var probeReference = Recorder.Record(m, s.ProbeFrames);
        var reports = new List<AddressReport>();
        foreach (var r in routines)
        {
            var responses = CallProbeValues
                .Select(v => ProbeCall(r, v, probeReference)).OfType<Response>().ToList();
            if (responses.Count > 0)
            {
                foreach (var v in Enumerable.Range(0, 256).Select(x => (byte)x))
                    if (!CallProbeValues.Contains(v) && ProbeCall(r, v, probeReference) is { } hit)
                        responses.Add(hit);
                responses = responses.OrderBy(x => x.Value).ToList();
            }
            reports.Add(new AddressReport(r, 0, responses, IsCall: true));
        }
        return reports;
    }

    private Response? ProbeCall(uint address, byte value, Timeline probeReference)
    {
        Timeline t;
        var calledDriver = false;
        var touchedDriverRam = false;
        var touchedHardware = false;
        var externalRamWrites = new HashSet<uint>();
        var callWrites = new List<(uint Address, byte Value)>();
        var previous = m.Write;
        m.Write = (a, v, pc) =>
        {
            previous?.Invoke(a, v, pc);
            if (m.Chip.Owns(a))
                callWrites.Add((a, v));
            if (InDriver(pc) || m.Chip.Owns(a))
            {
                calledDriver = true;
                return;
            }
            if (m.IsWorkRam(a))
            {
                if (OffStack(a))
                {
                    externalRamWrites.Add(a);
                    if (driverReads.Contains(a))
                        touchedDriverRam = true;
                }
            }
            else if (OffStack(a))
            {
                // Non-sound hardware (mapper/bank registers, PPU, OAM, IO):
                // disqualifies pure bank-switch helpers (Journey to Silius $C6ED)
                // that never enter the sound driver.
                touchedHardware = true;
            }
        };
        try
        {
            m.LoadState(baseState);
            var returned = m.Call(address, value);
            m.Write = previous;
            // Accept routines that either enter the sound driver directly
            // without scribbling all over game WRAM (Kirby's Adventure $F826/
            // $F859) or only write a handful of RAM bytes including one the
            // driver/dispatcher reads, without touching non-sound hardware
            // (Mega Man 2 $C051, Journey to Silius $EA67, Mr. Gimmick $F2A3).
            // Rejects game object spawners (Kirby $CB78/$CBA2) and bank-switch
            // helpers (Journey to Silius $C6ED).
            var maxExternal = calledDriver ? 16 : 8;
            if (!returned || !(calledDriver || touchedDriverRam && !touchedHardware) || externalRamWrites.Count > maxExternal)
                return null;
            t = Recorder.Record(m, s.ProbeFrames);
            if (callWrites.Count > 0 && t.Count > 0)
                t.Frames[0].InsertRange(0, callWrites);
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            m.Write = previous;
        }

        var signature = 17UL;
        var differs = false;
        for (var f = 0; f < t.Count; f++)
        {
            var h = t.FrameHash(f);
            differs |= h != probeReference.FrameHash(f);
            signature = signature * 31 + h;
        }
        return differs ? new Response(value, signature, true, true) : null;
    }

    private Response? Probe(uint address, byte value, byte baseValue, Timeline probeReference, byte[] refValues, HashSet<uint> consumerPcs)
    {
        var values = new byte[s.ProbeFrames];
        var settle = Math.Min(4, values.Length);
        var writers = new HashSet<uint>();
        var frame = 0;
        var previous = m.Write;
        Timeline t;
        m.Write = (a, v, pc) =>
        {
            previous?.Invoke(a, v, pc);
            if (a == address && frame < settle && v != value && v == baseValue && refValues[frame] == baseValue)
                writers.Add(pc);
        };
        try
        {
            m.LoadState(baseState);
            Poke(address, value);
            t = Recorder.Record(m, s.ProbeFrames, f =>
            {
                values[f] = m.Peek(address);
                frame = f + 1;
                return true;
            });
        }
        catch (Exception)
        {
            return null;   // the poke crashed the machine
        }
        finally
        {
            m.Write = previous;
        }

        var signature = 17UL;
        var differs = false;
        for (var f = 0; f < t.Count; f++)
        {
            var h = t.FrameHash(f);
            differs |= h != probeReference.FrameHash(f);
            signature = signature * 31 + h;
        }
        if (!differs)
            return null;

        consumerPcs.UnionWith(writers);
        var consumed = values.Take(settle).Any(v => v != value);
        // Only counts as restored when the reference itself held the idle base
        // value: channel pitch bytes that change on their own during music
        // (DuckTales $037A) are overwritten with the next note, not consumed.
        var restored = Enumerable.Range(0, settle).Any(f => values[f] != value && values[f] == baseValue && refValues[f] == baseValue);
        return new Response(value, signature, consumed, restored);
    }

    // Work RAM bytes read near `pcs` in the current base state. After rebasing
    // a ring-buffer queue (DuckTales $C8-$CF), consuming the stop command
    // advances the read index so the dispatcher now reads the next slot.
    public List<uint> ReadsNear(IReadOnlyList<uint> pcs)
    {
        if (pcs.Count == 0) return new();
        var sorted = pcs.Distinct().Order().ToArray();
        var reads = new HashSet<uint>();
        m.LoadState(baseState);
        Observed(OnWrite, (a, pc) =>
        {
            if (m.IsWorkRam(a) && OffStack(a) && (a < pc || a > pc + 3) && Near(sorted, pc, s.ReadsNearWindow))
                reads.Add(a);
        }, () => Isolated(() => m.RunFrames(s.ReadsNearFrames)));
        m.LoadState(baseState);
        return reads.Order().ToList();
    }

    // Work RAM the driver reads or writes while it plays: its state. Code
    // near the driver also handles game state, so only the pages that hold
    // the request bytes count: drivers keep their state with them.
    public List<uint> DriverRam()
    {
        var pages = guarded.Select(a => a >> 8).ToHashSet();
        var touched = new HashSet<uint>();
        void Touch(uint a, uint pc)
        {
            if (pages.Contains(a >> 8) && m.IsWorkRam(a) && InDriver(pc) && OffStack(a) && (a < pc || a > pc + 3) && !guarded.Contains(a))
                touched.Add(a);
        }
        m.LoadState(baseState);
        Observed((a, _, pc) => Touch(a, pc), Touch, () => m.RunFrames(120));
        m.LoadState(baseState);
        return touched.Order().ToList();
    }

    public List<(uint, byte)> ValuesIn(object state, IEnumerable<uint> addresses)
    {
        m.LoadState(state);
        var values = addresses.Select(a => (a, m.Peek(a))).ToList();
        m.LoadState(baseState);
        return values;
    }

    // ---- silence ----------------------------------------------------------------
    // Silent = from frame 60 to 180 every frame makes the same writes (often
    // none, or the same register refreshes). A request that silences the base is the driver's "stop" command.
    public bool IsSilentAfter((uint Address, byte Value)? request)
    {
        const int from = 60, to = 180;
        try
        {
            m.LoadState(baseState);
            if (request is var (address, value)) ApplyRequest(address, value);
            var t = Isolated(() => Recorder.Record(m, to));
            // Drivers that run twice in some frames repeat their writes there.
            var first = t.Frames[from].ToHashSet();
            for (var f = from + 1; f < t.Count; f++)
                if (!first.SetEquals(t.Frames[f])) return false;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---- isolation ------------------------------------------------------------
    // The game's clock is frozen for captures: the RAM that game code (not the
    // driver) writes is put back to its base value after every frame, so
    // attract-mode, level and death timers never fire while the driver plays.
    // PAL tempo dividers (Mr. Gimmick's 5/4 divider $0060) live in game NMI
    // code too: when freezing game RAM changes a non-uniform per-frame driver
    // entry cadence (or stops a divided driver), bisect to leave only the
    // byte(s) controlling that cadence unfrozen.
    public Dictionary<uint, byte> GameOwnedRam()
    {
        var gameOwned = new HashSet<uint>();
        // On Mega Drive the Z80 is the dedicated sound coprocessor, so Z80 RAM
        // ($A00000-$A01FFF) belongs to sound rather than game timers; likewise
        // a 68000 driver's 1 KB RAM block around its queue and bytes touched by
        // the driver during Analyze hold dormant channel state that a title-to-
        // demo ClearRAM (Sonic 1) must not freeze. On NES/GB every byte written
        // by non-driver code is frozen as before.
        var isMd = m.Chip.Name == "md";
        var driverNow = isMd ? new HashSet<uint>(driverReads) : new HashSet<uint>();
        var mdDriverBlocks = isMd && !ctx.CallMode
            ? guarded.Where(g => g >= 0x00FF_0000).Select(g => g & ~0x3FFu).ToHashSet()
            : null;
        m.LoadState(baseState);
        Observed((a, _, pc) =>
        {
            if (!m.IsWorkRam(a) || !OffStack(a) || guarded.Contains(a))
                return;
            if (isMd && (a is >= 0x00A0_0000 and <= 0x00A0_1FFF
                         || mdDriverBlocks is not null && mdDriverBlocks.Contains(a & ~0x3FFu)))
                return;
            if (InDriver(pc))
                driverNow.Add(a);
            else
                gameOwned.Add(a);
        }, null, () => Isolated(() => m.RunFrames(300)));

        // On Mega Drive, never freeze bytes the sound driver itself read or
        // wrote (either while playing during Analyze or now): a title-to-demo
        // transition inside the 300-frame window (Sonic 1) clears WRAM from
        // game code and would otherwise freeze the dormant driver's channel state.
        if (isMd)
            gameOwned.ExceptWith(driverNow);

        m.LoadState(baseState);
        var frozen = gameOwned.Order().ToDictionary(a => a, m.Peek);
        if (frozen.Count > 0 && ctx.ApuPcs.Length > 0)
        {
            UnfreezeCadenceBytes(frozen);
            m.LoadState(baseState);
        }
        return frozen;
    }

    private void UnfreezeCadenceBytes(Dictionary<uint, byte> frozen)
    {
        // 24 frames cover 6 full cycles of a 5/4 divider and nearly 5 of 6/5,
        // short enough that attract-mode timers never fire yet long enough to
        // separate uniform 1x/frame drivers from fractional PAL dividers.
        // A real tempo divider enters the driver 1-2 times per frame; high
        // entry counts indicate interleaving rather than a divider.
        const int frames = 24;
        var unfrozen = DriverCadence(new(), frames);
        if (unfrozen.Total == 0 || unfrozen.Min == unfrozen.Max || unfrozen.Max > 8)
            return;
        var allFrozen = DriverCadence(frozen, frames);
        if (allFrozen.Total == unfrozen.Total)
            return;
        // Prefer staying frozen when a lag frame occurs (min == 0 while freezing
        // prevents the lag): only unfreeze bytes when the driver runs every frame
        // with extra divider ticks (min >= 1) or freezing stops the driver.
        if (unfrozen.Min == 0 && allFrozen.Total > 0)
            return;

        var keepers = new HashSet<uint>();
        FindCadenceBytes(frozen.Keys.ToList(), frozen, unfrozen.Total, frames, keepers);
        foreach (var a in keepers)
            frozen.Remove(a);
    }

    private void FindCadenceBytes(List<uint> candidates, Dictionary<uint, byte> all, int target,
        int frames, HashSet<uint> keepers)
    {
        // Tempo dividers need at most a couple of bytes; cap at 4 so a noisy
        // driver can never unfreeze wide swaths of game RAM.
        if (candidates.Count == 0 || keepers.Count >= 4)
            return;
        if (candidates.Count == 1)
        {
            var a = candidates[0];
            if (DriverCadence(new Dictionary<uint, byte> { [a] = all[a] }, frames).Total != target)
                keepers.Add(a);
            return;
        }
        var mid = candidates.Count / 2;
        var left = candidates.GetRange(0, mid);
        var right = candidates.GetRange(mid, candidates.Count - mid);
        if (DriverCadence(left.ToDictionary(a => a, a => all[a]), frames).Total != target)
            FindCadenceBytes(left, all, target, frames, keepers);
        if (DriverCadence(right.ToDictionary(a => a, a => all[a]), frames).Total != target)
            FindCadenceBytes(right, all, target, frames, keepers);
    }

    // Counts transitions from non-driver code into the driver over `frames`
    // frames with `frozen` restored at each frame end.
    private (int Total, int Min, int Max) DriverCadence(Dictionary<uint, byte> frozen, int frames)
    {
        var savedFrozen = ctx.Frozen;
        ctx = ctx with { Frozen = frozen };
        var total = 0;
        var min = int.MaxValue;
        var max = int.MinValue;
        var frameEntries = 0;
        var inDriver = false;

        var isMd = m.Chip.Name == "md";
        void Track(uint pc)
        {
            // On Mega Drive the Z80 sound CPU runs concurrently with the 68000
            // on its own VBlank independent of 68k game RAM; ignore Z80 PCs so
            // 68k/Z80 interleaving does not look like a 68k tempo divider.
            if (isMd && pc is >= 0x00A0_0000 and <= 0x00A0_1FFF)
                return;
            var now = InDriver(pc);
            if (now && !inDriver) frameEntries++;
            inDriver = now;
        }

        var prevFrameEnded = m.FrameEnded;
        m.FrameEnded = () =>
        {
            total += frameEntries;
            if (frameEntries < min) min = frameEntries;
            if (frameEntries > max) max = frameEntries;
            frameEntries = 0;
            inDriver = false;
            prevFrameEnded?.Invoke();
        };

        try
        {
            m.LoadState(baseState);
            Observed((a, v, pc) =>
            {
                OnWrite(a, v, pc);
                if (!poking) Track(pc);
            }, (_, pc) => Track(pc), () => Isolated(() => m.RunFrames(frames)));
        }
        finally
        {
            m.FrameEnded = prevFrameEnded;
            ctx = ctx with { Frozen = savedFrozen };
        }
        return (total, min, max);
    }

    // While isolated, the game's own writes to the request bytes are undone so
    // it cannot start other sounds, and its clock is frozen.
    private T Isolated<T>(Func<T> action)
    {
        guardValues.Clear();
        foreach (var a in guarded) guardValues[a] = m.Peek(a);
        guarding = true;
        try
        {
            return action();
        }
        finally
        {
            guarding = false;
        }
    }

    private void Isolated(Action action) => Isolated(() => { action(); return 0; });

    // Runs an experiment that watches the bus itself. The prober's own
    // observer is back afterwards even if the game crashes, so the experiment
    // does not go on watching the next one.
    private void Observed(Action<uint, byte, uint> write, Action<uint, uint>? read, Action action)
    {
        m.Write = write;
        m.Read = read;
        try
        {
            action();
        }
        finally
        {
            m.Read = null;
            m.Write = OnWrite;
        }
    }

    private void ApplyRequest(uint address, byte value)
    {
        if (ctx.CallMode)
        {
            if (!m.Call(address, value))
                throw new InvalidOperationException($"sound routine 0x{Sound.FormatAddress(address)}(0x{value:X2}) did not return");
            return;
        }
        Poke(address, value);
    }

    private void Poke(uint address, byte value)
    {
        poking = true;
        m.Poke(address, value);
        poking = false;
        guardValues[address] = value;
    }

    private void OnFrameEnded()
    {
        if (!guarding || ctx.Frozen.Count == 0)
            return;
        poking = true;
        foreach (var (a, v) in ctx.Frozen)
            m.Poke(a, v);
        poking = false;
    }

    private void OnWrite(uint address, byte value, uint pc)
    {
        // In CallMode, `guarded` holds ROM subroutine addresses (which overlap
        // cartridge MBC registers on GB), never RAM bytes to guard.
        if (!guarding || poking || ctx.CallMode || !guarded.Contains(address))
            return;
        if (InDriver(pc) || consumers.Contains((address, pc, value)))
        {
            guardValues[address] = value;
            return;
        }
        poking = true;
        m.Poke(address, guardValues[address]);
        poking = false;
    }

    private ulong Checksum()
    {
        var h = 1469598103934665603UL;
        foreach (var a in m.WorkRamAddresses())
            h = (h ^ m.Peek(a)) * 1099511628211UL;
        return h;
    }

    // ---- capture --------------------------------------------------------------
    // The untriggered run, the RAM that stays static in it (state a triggered
    // sound owns, so a repeat of it marks a loop) and whether it is silent.
    private (Timeline Timeline, uint[] StateRam, bool Silent) Reference()
    {
        if (reference is { } cached)
            return cached;

        m.LoadState(baseState);
        var ram = m.WorkRamAddresses().ToArray();
        var first = ram.Select(m.Peek).ToArray();
        var changed = new bool[ram.Length];
        var audible = false;
        var timeline = Isolated(() => Recorder.Record(m, s.ReferenceFrames, f =>
        {
            for (var i = 0; i < ram.Length; i++)
                changed[i] |= m.Peek(ram[i]) != first[i];
            audible |= f >= 30 && m.Audible;
            return true;
        }));
        reference = (timeline, ram.Where((_, i) => !changed[i]).ToArray(), !audible);
        return reference.Value;
    }

    // Records one request until its sound ends, loops or hits the time limit.
    public Sound Capture(uint address, byte value)
    {
        var (refTimeline, stateRam, refSilent) = Reference();
        m.LoadState(baseState);
        var init = m.Chip.InitWrites(m.ApuShadow);

        var timeline = new Timeline();
        // Any sound-chip writes made synchronously inside a direct routine call
        // belong at the start of frame 0 (and DMC sample starts must be caught
        // before ApplyRequest runs).
        var callWrites = new List<(uint Address, byte Value)>();
        var inCall = false;

        // DMC samples play from cartridge memory, which a VGM player lacks:
        // keep the bytes each sample start points at, as banked at that moment.
        // Which starts need loading depends on the loop, known only at the end.
        var played = new List<(int Frame, uint Address, byte[] Data)>();
        var last = new Dictionary<uint, byte[]>();
        var observer = m.Write;
        m.Write = (a, v, pc) =>
        {
            observer?.Invoke(a, v, pc);
            if (inCall && m.Chip.Owns(a))
                callWrites.Add((a, v));
            if (m.Chip.SampleStart(a, v, m.ApuShadow) is not { } sample)
                return;
            var sampleFrame = Math.Max(0, timeline.Count - 1);
            foreach (var (start, length) in SampleMemory.Ranges(sample.Address, sample.Length))
            {
                // Drivers restart the same sample often: share its bytes.
                var data = Read(start, length);
                if (last.TryGetValue(start, out var known) && known.AsSpan().SequenceEqual(data))
                    data = known;
                last[start] = data;
                played.Add((sampleFrame, start, data));
            }
        };

        var diffs = new List<List<(uint Address, byte Value)>>();
        var diffOffsets = new List<List<int>>();
        var active = new List<int>();             // running count of frames with new writes
        var states = new Dictionary<(ulong, ulong), int>();
        var hashes = new List<ulong>();
        var flatWrites = new List<(uint Address, byte Value)>();
        var frameWriteEnd = new List<int>();      // flatWrites.Count after each frame
        var lastActive = -1;
        var lastAudible = -1;
        var end = "max";
        int? loopStart = null, loopFrames = null;
        (int Start, int Length, int Until, int Cursor)? pending = null;   // loop awaiting confirmation

        // A request that crashes the machine must not leave the sample observer
        // chained for the next capture of this prober.
        try
        {
            inCall = ctx.CallMode;
            ApplyRequest(address, value);
            inCall = false;
            Isolated(() => Recorder.Extend(m, timeline, s.MaxFrames, f =>
            {
                if (f == 0 && callWrites.Count > 0)
                {
                    timeline.Frames[0].InsertRange(0, callWrites);
                    timeline.Offsets[0].InsertRange(0, Enumerable.Repeat(0, callWrites.Count));
                }
                var frameWrites = timeline.Frames[f];
                var curWriteStart = flatWrites.Count;
                var loopFrameHash = 1469598103934665603UL;
                foreach (var w in frameWrites)
                {
                    // Raw YM2612 DAC PCM stream ($2A) writes ~250 bytes/frame
                    // from the asynchronous Z80; a 1-sample phase shift across
                    // VBlank must not reject a real FM/PSG loop.
                    if (IsPcmStream(w.Address))
                        continue;
                    flatWrites.Add(w);
                    loopFrameHash = (loopFrameHash ^ ((ulong)w.Address << 8 | w.Value)) * 1099511628211UL;
                }
                frameWriteEnd.Add(flatWrites.Count);
                var (diff, dOff) = timeline.DiffFrameWithOffsets(f, refTimeline);
                diffs.Add(diff);
                diffOffsets.Add(dOff);
                hashes.Add(loopFrameHash);
                active.Add((f > 0 ? active[f - 1] : 0) + (diff.Count > 0 ? 1 : 0));
                if (refSilent && m.Audible)
                    lastAudible = f;
                if (diff.Count > 0)
                    lastActive = f;
                else if (lastActive < 0 && f >= 120)
                {
                    end = "silent";
                    return false;
                }
                // Over silence, the last notes ring out after the last write (a
                // Game Boy envelope fades on its own); a note that never fades is
                // cut after a while.
                else if (lastActive >= 0 && f - lastActive >= s.QuietFrames
                         && (f - lastAudible >= s.QuietFrames || f - lastActive >= 4 * s.QuietFrames))
                {
                    end = "ended";
                    return false;
                }

                // Once the sound's state repeats, so should its writes: a repeat is
                // confirmed by the write stream matching one period back for a while.
                // Checking the flat stream within +/-1 frame of f - ll handles both
                // frame-aligned drivers and PAL tempo dividers (5/4, 6/5) that double-
                // tick on shifted frames when a song's tick period is not a multiple
                // of the divider numerator (Mr. Gimmick Stage 2, 5, 6, Boss 1).
                if (pending is var (ls, ll, until, cursor))
                {
                    var ok = true;
                    foreach (var w in frameWrites)
                    {
                        if (IsPcmStream(w.Address))
                            continue;
                        if (cursor >= curWriteStart || flatWrites[cursor] != w)
                        {
                            ok = false;
                            break;
                        }
                        cursor++;
                    }
                    var refFrame = f - ll;
                    var minEnd = refFrame > 0 ? frameWriteEnd[refFrame - 1] : 0;
                    var maxEnd = frameWriteEnd[Math.Min(refFrame + 1, f - 1)];
                    if (!ok || cursor < minEnd || cursor > maxEnd)
                        pending = null;
                    else if (f >= until)
                    {
                        loopStart = ls;
                        loopFrames = ll;
                        end = "loop";
                        return false;
                    }
                    else
                    {
                        pending = (ls, ll, until, cursor);
                    }
                }
                else if (stateRam.Length > 0)
                {
                    var key = SoundState(stateRam);
                    if (!states.TryAdd(key, f) && active[f] - active[states[key]] > 0 && frameWriteEnd[f] > frameWriteEnd[states[key]])
                    {
                        var prev = states[key];
                        var length = f - prev;
                        pending = (prev + 1, length, f + Math.Min(Math.Max(length, 120), 600), frameWriteEnd[prev]);
                        states[key] = f;
                    }
                }

                // Fallback for drivers whose state never repeats exactly.
                if (pending == null && f >= 720 && f % 240 == 0 && FindPeriod(hashes, 120) is var (ps, pl)
                    && active[ps + pl - 1] - (ps > 0 ? active[ps - 1] : 0) > 0
                    && frameWriteEnd[ps + pl - 1] > (ps > 0 ? frameWriteEnd[ps - 1] : 0))
                {
                    loopStart = ps;
                    loopFrames = pl;
                    end = "loop";
                    return false;
                }
                return true;
            }));
        }
        finally
        {
            m.Write = observer;
        }

        var channels = diffs.SelectMany(d => d).Select(w => m.Chip.ChannelOf(w.Address))
            .Where(c => c >= 0).Distinct().Order().ToArray();
        var frames = end switch
        {
            "loop" => loopStart!.Value + loopFrames!.Value,
            "max" => timeline.Count,
            _ => lastActive + 1,
        };
        var musical = frames >= s.MusicMinFrames && channels.Length >= 2;
        if (end == "ended")
            frames = Math.Max(frames, Math.Min(lastAudible, lastActive + 4 * s.QuietFrames) + 1);
        // Over silence, a request that writes the chip but is never heard is
        // garbage the driver half-accepted.
        var kind = end switch
        {
            _ when refSilent && lastAudible < 0 => "none",
            "loop" or "max" => musical ? "music" : "sfx",
            "ended" => musical ? "jingle" : "sfx",
            _ => "none",
        };

        // Music replaces whatever played before, so it is kept whole; effects
        // keep only what they added on top of the reference.
        var writes = new List<(int, uint, byte)>();
        var offsets = new List<int>();
        var anyOffset = false;
        for (var f = 0; f < frames; f++)
        {
            var src = kind is "music" or "jingle" ? timeline.Frames[f] : diffs[f];
            var off = kind is "music" or "jingle" ? timeline.Offsets[f] : diffOffsets[f];
            for (var i = 0; i < src.Count; i++)
            {
                writes.Add((f, src[i].Address, src[i].Value));
                var o = i < off.Count ? off[i] : 0;
                offsets.Add(o);
                if (o > 0) anyOffset = true;
            }
        }

        var samples = SampleMemory.Blocks(played, frames, loopStart);
        var hash = Sound.HashOf(loopStart, writes, samples);

        return new Sound(address, value, kind, end, frames, loopStart, loopFrames, channels, hash, init, writes, samples, ctx.CallMode, anyOffset ? offsets : null);
    }

    private static bool IsPcmStream(uint address) => address == SoundChip.MegaDriveYmPort0 + 0x2A;

    private byte[] Read(uint start, int length) =>
        Enumerable.Range(0, length).Select(i => m.Peek(start + (uint)i)).ToArray();

    private (ulong, ulong) SoundState(uint[] stateRam)
    {
        ulong h1 = 1469598103934665603UL, h2 = 0x9E3779B97F4A7C15UL;
        foreach (var a in stateRam)
        {
            var v = m.Peek(a);
            h1 = (h1 ^ v) * 1099511628211UL;
            h2 = (h2 + v + 1) * 0xBF58476D1CE4E5B9UL;
        }
        return (h1, h2);
    }

    // Smallest period repeated three times up to the last frame, and the
    // earliest frame the repetition holds from.
    private static (int Start, int Length)? FindPeriod(List<ulong> h, int minLength)
    {
        var n = h.Count;
        for (var p = minLength; p * 3 <= n; p++)
        {
            var ok = true;
            for (var i = n - 1; i >= n - 2 * p && ok; i--)
                ok = h[i] == h[i - p];
            if (!ok) continue;

            var start = n - 3 * p;
            while (start > 0 && h[start - 1] == h[start - 1 + p]) start--;
            return (start, p);
        }
        return null;
    }
}
