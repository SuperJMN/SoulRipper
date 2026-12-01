using System.Text.RegularExpressions;
using MdSharp.Core;
using MdSharp.Core.Audio;
using MdSharp.Core.Bus;
using MdSharp.Core.Cartridge;
using MdCoreMachine = Zafiro.MegaDrive.Debug.Emulator.MegaDriveMachine;

namespace SoulRipper.Machines;

// Sega Mega Drive / Genesis on Zafiro.MegaDrive.Debug.Emulator (mdSharp core).
// Unifies the 68000 and Z80 into one 24-bit address space:
//   0x000000..0x3FFFFF  68000 ROM (and 68000 PCs)
//   0xA00000..0xA01FFF  Z80 RAM (and Z80 PCs, mapped onto the 68k Z80 window)
//   0xD00000..0xD000FF  YM2612 Port 0 virtual registers
//   0xD00100..0xD001FF  YM2612 Port 1 virtual registers
//   0xD00200            SN76489 PSG virtual register
//   0xFF0000..0xFFFFFF  68000 Work RAM
internal sealed class MegaDriveMachine : IMachine
{
    private const uint Z80RamBase = 0x00A0_0000;
    private const uint WramBase = 0x00FF_0000;

    private static readonly uint[] AllWorkRam = BuildWorkRamList();

    private readonly MdCoreMachine md;
    private readonly bool pal;
    private readonly uint[] routineCandidates;
    private readonly short[] audioBuf = new short[2048];
    private Action<uint, byte, uint>? write;
    private Action<uint, uint>? read;
    private long frameStartMasterCycle;
    private long frameMasterCycles = 1;
    private int samplesPerFrame;

    public MegaDriveMachine(string romPath, bool pal = false) : this(File.ReadAllBytes(romPath), pal)
    {
    }

    public MegaDriveMachine(byte[] rom, bool pal = false)
    {
        this.pal = pal;
        md = new MdCoreMachine(rom, pal ? "pal" : "ntsc");
        samplesPerFrame = (int)Math.Round(44100.0 / Chip.FramesPerSecond);
        routineCandidates = ScanRoutines(md.Cartridge.Rom.Span);
        SyncObservers();
    }

    public SoundChip Chip => pal ? SoundChip.MegaDrivePal : SoundChip.MegaDrive;

    public static bool DetectPal(byte[] rom, string? titleOrPath = null)
    {
        var cart = CartridgeImage.FromBytes(rom);
        if (cart.Header.PrefersPal)
            return true;
        if (string.IsNullOrWhiteSpace(titleOrPath))
            return false;
        var tags = Regex.Matches(titleOrPath, @"\(([^)]+)\)").Select(m => m.Groups[1].Value).ToList();
        if (tags.Any(t => Regex.IsMatch(t, @"\b(USA|Japan|World|NTSC|U|J|JU|UE)\b", RegexOptions.IgnoreCase)))
            return false;
        return tags.Any(t => Regex.IsMatch(t,
            @"\b(Europe|PAL|Germany|France|Spain|Italy|Sweden|Netherlands|UK|Australia|Scandinavia|E|EU)\b",
            RegexOptions.IgnoreCase));
    }

    public Action<uint, byte, uint>? Write
    {
        get => write;
        set
        {
            write = value;
            SyncObservers();
        }
    }

    public Action<uint, uint>? Read
    {
        get => read;
        set
        {
            read = value;
            SyncObservers();
        }
    }

    // Many Mega Drive games place the empty supervisor stack at $00000000
    // (wrapping to $FFFFFC on the first push); treat 0 as the top of WRAM so
    // Analyze's MinSp..MaxSp range does not swallow all of Work RAM.
    public uint StackPointer
    {
        get
        {
            var sp = md.Core.MainCpu.A[7] & 0x00FF_FFFFu;
            return sp == 0 ? 0x0100_0000u : sp;
        }
    }
    public Action? FrameEnded { get; set; }
    public byte[] ApuShadow { get; private set; } = new byte[SoundChip.MegaDrive.Length];
    public bool Audible { get; private set; }
    public int FrameSampleOffset { get; private set; }

    public void RunFrames(int count)
    {
        for (var i = 0; i < count; i++)
        {
            frameStartMasterCycle = md.Core.Scheduler.MasterCycles;
            frameMasterCycles = Math.Max(1, md.Core.Scheduler.MasterCyclesPerFrame);
            FrameSampleOffset = 0;
            md.Core.RunFrameCycles();

            var rendered = md.Core.RenderFrameStereoAudioSamplesInto(audioBuf, AudioConstants.DefaultSampleRate);
            var peak = 0;
            for (var s = 0; s < rendered; s++)
            {
                var a = Math.Abs((int)audioBuf[s]);
                if (a > peak) peak = a;
            }
            Audible = peak > 96;
            FrameSampleOffset = 0;
            FrameEnded?.Invoke();
        }
    }

    public void Press(IReadOnlyList<string> buttons, int frames)
    {
        md.SetController(string.Join(" ", buttons), player: 1);
        RunFrames(frames);
        md.ReleaseAllControllers();
    }

    public object SaveState() => new State(md.Core.CaptureState(), (byte[])ApuShadow.Clone());

    public void LoadState(object state)
    {
        var s = (State)state;
        md.Core.RestoreState(s.Core);
        ApuShadow = (byte[])s.Shadow.Clone();
        Audible = false;
        FrameSampleOffset = 0;
    }

    public byte Peek(uint address) => md.PeekM68k(address);

    public void Poke(uint address, byte value) => md.PokeM68k(address, value);

    public bool IsWorkRam(uint address) =>
        address is >= Z80RamBase and <= Z80RamBase + 0x1FFF or >= WramBase and <= WramBase + 0xFFFF;

    public IReadOnlyList<uint> WorkRamAddresses() => AllWorkRam;

    public IReadOnlyList<uint> RoutineCandidates() => routineCandidates;

    // Invokes a 68000 subroutine at `address` with `arg` in D0 until RTS returns
    // to a sentinel address at the original A7, restoring all 68000 registers.
    public bool Call(uint address, byte arg, int maxInstructions = 4000)
    {
        const uint sentinel = 0x00FF_FFFEu;
        var cpu = md.Core.MainCpu;
        var saved = cpu.CaptureState();
        var rawSp = saved.A[7] & 0x00FF_FFFFu;
        var effectiveSp = rawSp == 0 ? 0x0100_0000u : rawSp;
        if (effectiveSp < WramBase + 8 || effectiveSp > 0x0100_0000u)
            return false;

        var newSp = effectiveSp - 4;
        Poke(newSp, (byte)((sentinel >> 24) & 0xFF));
        Poke(newSp + 1, (byte)((sentinel >> 16) & 0xFF));
        Poke(newSp + 2, (byte)((sentinel >> 8) & 0xFF));
        Poke(newSp + 3, (byte)(sentinel & 0xFF));
        var callD = (uint[])saved.D.Clone();
        var callA = (uint[])saved.A.Clone();
        // Clear upper bits of D0 so routines indexing tables with d0.w/d0.l
        // do not inherit stale register state from the interrupted frame.
        callD[0] = arg;
        callA[7] = newSp;
        cpu.RestoreState(new MdSharp.Core.Cpu.M68k.M68kCpu.M68kState(
            callD, callA, address & 0x00FF_FFFEu, (ushort)(saved.SR | 0x0700), false, saved.Cycles, saved.USP));

        var returned = false;
        try
        {
            for (var i = 0; i < maxInstructions; i++)
            {
                md.Core.Bus.CurrentM68kPc = cpu.PC & 0x00FF_FFFFu;
                cpu.Step();
                if ((cpu.PC & 0x00FF_FFFFu) == sentinel && (cpu.A[7] & 0x00FF_FFFFu) == rawSp)
                {
                    returned = true;
                    break;
                }
                if (cpu.Stopped)
                    break;
            }
        }
        catch (Exception)
        {
            returned = false;
        }
        finally
        {
            cpu.RestoreState(saved);
        }
        return returned;
    }

    public void Dispose()
    {
        md.Core.Bus.AudioObserver = null;
        md.Core.Bus.MemoryWriteObserver = null;
        md.Core.Bus.MemoryReadObserver = null;
        md.Core.Bus.Z80MemoryWriteObserver = null;
        md.Core.Bus.Z80MemoryReadObserver = null;
    }

    private void SyncObservers()
    {
        var bus = md.Core.Bus;
        var needWrite = write != null;
        var needRead = read != null;

        // Fast-path loops in mdSharp only optimize bulk RAM/VDP copies and wait
        // loops; disable them while reading RAM accesses in Analyze.
        md.Core.DisableM68kLoopFastPaths = needRead;

        bus.AudioObserver = OnAudioAccess;
        bus.MemoryWriteObserver = needWrite ? OnM68kWrite : null;
        bus.Z80MemoryWriteObserver = needWrite ? OnZ80Write : null;
        bus.MemoryReadObserver = needRead ? OnM68kRead : null;
        bus.Z80MemoryReadObserver = needRead ? OnZ80Read : null;
    }

    private void OnAudioAccess(AudioAccess a)
    {
        if (a.Kind == AudioAccessKind.Address)
            return;

        uint addr = a.Chip == AudioChip.Psg
            ? SoundChip.MegaDrivePsg
            : (a.Port == 0 ? SoundChip.MegaDriveYmPort0 : SoundChip.MegaDriveYmPort1) + a.Register;

        ApuShadow[addr - SoundChip.MegaDriveBase] = a.Value;
        if (write is null)
            return;

        var pc = a.Source == AudioAccessSource.Z80
            ? Z80RamBase | (a.Pc & 0x1FFFu)
            : a.Pc & 0x00FF_FFFFu;

        var rel = a.MasterCycle - frameStartMasterCycle;
        FrameSampleOffset = (int)Math.Clamp(rel * samplesPerFrame / frameMasterCycles, 0, samplesPerFrame - 1);
        write(addr, a.Value, pc);
    }

    private void OnM68kWrite(MemoryWrite w)
    {
        var addr = w.Address & 0x00FF_FFFFu;
        // GenesisBus also calls MemoryWriteObserver from WriteZ80RamByte on
        // Z80-originated writes; only forward 68000 writes here (Z80 writes go
        // through OnZ80Write with the proper 0xA00000 | z80Pc address).
        if (addr >= WramBase || addr is >= Z80RamBase and <= Z80RamBase + 0x1FFF && md.Core.Bus.Z80BusGranted)
            write?.Invoke(addr, w.Value, w.Pc & 0x00FF_FFFFu);
    }

    private void OnZ80Write(ushort address, byte value, ushort pc)
    {
        if (address <= 0x3FFF)
            write?.Invoke(Z80RamBase | (uint)(address & 0x1FFF), value, Z80RamBase | (uint)(pc & 0x1FFF));
    }

    private void OnM68kRead(MemoryRead r)
    {
        var addr = r.Address & 0x00FF_FFFFu;
        if (IsWorkRam(addr))
            read?.Invoke(addr, r.Pc & 0x00FF_FFFFu);
    }

    private void OnZ80Read(ushort address, byte value, ushort pc)
    {
        if (address <= 0x3FFF)
            read?.Invoke(Z80RamBase | (uint)(address & 0x1FFF), Z80RamBase | (uint)(pc & 0x1FFF));
    }

    // Scans 68000 ROM for `MOVEQ #imm, D0; JSR/BSR target` and
    // `MOVE.B/W #imm, D0; JSR/BSR target` patterns used by 68k sound dispatchers.
    private static uint[] ScanRoutines(ReadOnlySpan<byte> rom)
    {
        var values = new Dictionary<uint, HashSet<byte>>();
        static ushort Word(ReadOnlySpan<byte> b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
        static uint Long(ReadOnlySpan<byte> b, int o) => ((uint)Word(b, o) << 16) | Word(b, o + 2);

        var romLength = (uint)rom.Length;
        void Record(uint target, byte imm)
        {
            if (target < 0x200 || target >= romLength || (target & 1) != 0)
                return;
            if (!values.TryGetValue(target, out var set))
                values[target] = set = new HashSet<byte>();
            set.Add(imm);
        }

        for (var i = 0x200; i + 10 < rom.Length; i += 2)
        {
            var op = Word(rom, i);
            int next;
            byte imm;
            if ((op & 0xFF00) == 0x7000) // MOVEQ #imm, D0
            {
                imm = (byte)op;
                next = i + 2;
            }
            else if (op is 0x103C or 0x303C) // MOVE.B/W #imm, D0
            {
                imm = (byte)Word(rom, i + 2);
                next = i + 4;
            }
            else
            {
                continue;
            }

            var call = Word(rom, next);
            if (call == 0x4EB9 && next + 6 <= rom.Length) // JSR abs.l
                Record(Long(rom, next + 2), imm);
            else if ((call & 0xFF00) == 0x6100) // BSR.S / BSR.W
            {
                var disp = (sbyte)(call & 0xFF);
                if (disp == 0 && next + 4 <= rom.Length)
                    Record((uint)(next + 2 + (short)Word(rom, next + 2)), imm);
                else if (disp != 0)
                    Record((uint)(next + 2 + disp), imm);
            }
        }

        return values.Where(kv => kv.Value.Count >= 3)
            .OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key)
            .Take(24).Select(kv => kv.Key).ToArray();
    }

    private static uint[] BuildWorkRamList()
    {
        var list = new uint[0x2000 + 0x10000];
        var idx = 0;
        for (uint a = 0; a < 0x2000; a++) list[idx++] = Z80RamBase + a;
        for (uint a = 0; a < 0x10000; a++) list[idx++] = WramBase + a;
        return list;
    }

    private sealed record State(MegaDrive.MegaDriveState Core, byte[] Shadow);
}
