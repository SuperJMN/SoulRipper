namespace SoulRipper.Machines;

// Register layout of a sound chip: which addresses it owns, which channel each
// register drives, and which writes (re)start a note.
internal sealed class SoundChip
{
    public const uint MegaDriveBase = 0x00D0_0000;
    public const uint MegaDriveYmPort0 = MegaDriveBase;          // 0xD00000..0xD000FF
    public const uint MegaDriveYmPort1 = MegaDriveBase + 0x100;  // 0xD00100..0xD001FF
    public const uint MegaDrivePsg = MegaDriveBase + 0x200;      // 0xD00200

    public static readonly SoundChip Nes = CreateNes(1789772.0 / 29780.5, isPal: false);

    public static readonly SoundChip NesPal = CreateNes(1662607.0 / 33247.5, isPal: true);

    private static SoundChip CreateNes(double fps, bool isPal) => new(
        name: "nes",
        baseAddress: 0x4000,
        length: 0x18,
        fps: fps,
        isPal: isPal,
        channelOf: a => a switch
        {
            >= 0x4000 and <= 0x4003 => 0,   // pulse 1
            >= 0x4004 and <= 0x4007 => 1,   // pulse 2
            >= 0x4008 and <= 0x400B => 2,   // triangle
            >= 0x400C and <= 0x400F => 3,   // noise
            >= 0x4010 and <= 0x4013 => 4,   // DMC
            _ => -1,
        },
        // $4003/$4007/$400B/$400F reload the length counter and restart the note.
        isTrigger: a => a is 0x4003 or 0x4007 or 0x400B or 0x400F,
        // $4014 is OAM DMA and $4016 the controller strobe: not sound.
        isRegister: a => a is >= 0x4000 and <= 0x4013 or 0x4015 or 0x4017,
        // Channel enable first; the frame counter mode affects envelopes.
        initFirst: new uint[] { 0x4015, 0x4017 },
        // Setting the DMC bit of $4015 plays the sample at $C000 + 64 * $4012,
        // 16 * $4013 + 1 bytes long, from cartridge memory.
        sampleStart: (a, v, shadow) => a == 0x4015 && (v & 0x10) != 0
            ? ((uint)(0xC000 + shadow[0x12] * 64), shadow[0x13] * 16 + 1)
            : null);

    public static readonly SoundChip GameBoy = new(
        name: "gb",
        baseAddress: 0xFF10,
        length: 0x30,
        fps: 4194304.0 / 70224,
        isPal: false,
        channelOf: a => a switch
        {
            >= 0xFF10 and <= 0xFF14 => 0,   // square 1 (sweep)
            >= 0xFF16 and <= 0xFF19 => 1,   // square 2
            >= 0xFF1A and <= 0xFF1E => 2,   // wave
            >= 0xFF30 and <= 0xFF3F => 2,   // wave RAM
            >= 0xFF20 and <= 0xFF23 => 3,   // noise
            _ => -1,
        },
        // NRx4 with bit 7 set triggers; any NRx4 write is treated as one so the
        // init block never replays it.
        isTrigger: a => a is 0xFF14 or 0xFF19 or 0xFF1E or 0xFF23,
        isRegister: a => a is >= 0xFF10 and <= 0xFF26 or >= 0xFF30 and <= 0xFF3F,
        // Power must come first: NR52=0 clears every other register.
        initFirst: new uint[] { 0xFF26, 0xFF24, 0xFF25 },
        sampleStart: (_, _, _) => null);

    public static readonly SoundChip MegaDrive = CreateMegaDrive(53_693_175.0 / (3420.0 * 262.0), isPal: false);

    public static readonly SoundChip MegaDrivePal = CreateMegaDrive(53_203_424.0 / (3420.0 * 313.0), isPal: true);

    private static SoundChip CreateMegaDrive(double fps, bool isPal) => new(
        name: "md",
        baseAddress: MegaDriveBase,
        length: 0x201,
        fps: fps,
        isPal: isPal,
        channelOf: a =>
        {
            if (a == MegaDrivePsg) return 6;
            if (a < MegaDriveYmPort0 || a >= MegaDrivePsg) return -1;
            var port = (int)((a - MegaDriveYmPort0) >> 8);
            var reg = (int)(a & 0xFF);
            if (port == 0 && reg == 0x2A) return 5; // DAC occupies FM channel 6
            // $A8-$AE on Port 0 are Channel 3 Special Mode per-operator frequencies
            // (invalid on Port 1).
            if (reg is >= 0xA8 and <= 0xAE)
                return port == 0 && (reg & 3) != 3 ? 2 : -1;
            if (reg is >= 0x30 and <= 0xB6 && (reg & 3) != 3)
                return port * 3 + (reg & 3);
            return -1;
        },
        // $28 Key-On and $2A DAC sample start sound; never replay them in init.
        isTrigger: a => a is MegaDriveYmPort0 + 0x28 or MegaDriveYmPort0 + 0x2A or MegaDrivePsg,
        isRegister: a =>
        {
            if (a == MegaDrivePsg) return true;
            if (a < MegaDriveYmPort0 || a >= MegaDrivePsg) return false;
            var port = (int)((a - MegaDriveYmPort0) >> 8);
            var reg = (int)(a & 0xFF);
            if (port == 0 && reg is 0x22 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 or 0x2A or 0x2B)
                return true;
            if (reg is >= 0xA8 and <= 0xAE)
                return port == 0 && (reg & 3) != 3;
            return reg is >= 0x30 and <= 0xB6 && (reg & 3) != 3;
        },
        // LFO and DAC enable first before operator parameters.
        initFirst: new uint[] { MegaDriveYmPort0 + 0x22, MegaDriveYmPort0 + 0x2B },
        sampleStart: (_, _, _) => null,
        skipZeroInit: true);

    private readonly Func<uint, int> channelOf;
    private readonly Func<uint, bool> isTrigger;
    private readonly Func<uint, bool> isRegister;
    private readonly Func<uint, byte, byte[], (uint Address, int Length)?> sampleStart;
    private readonly bool skipZeroInit;

    private SoundChip(string name, uint baseAddress, int length, double fps, bool isPal,
        Func<uint, int> channelOf, Func<uint, bool> isTrigger, Func<uint, bool> isRegister,
        uint[] initFirst, Func<uint, byte, byte[], (uint Address, int Length)?> sampleStart,
        bool skipZeroInit = false)
    {
        Name = name;
        BaseAddress = baseAddress;
        Length = length;
        FramesPerSecond = fps;
        IsPal = isPal;
        this.channelOf = channelOf;
        this.isTrigger = isTrigger;
        this.isRegister = isRegister;
        this.sampleStart = sampleStart;
        this.skipZeroInit = skipZeroInit;
        InitFirst = initFirst;
    }

    public string Name { get; }
    public uint BaseAddress { get; }
    public int Length { get; }
    public double FramesPerSecond { get; }
    public bool IsPal { get; }
    public IReadOnlyList<uint> InitFirst { get; }

    public bool Owns(uint address) => address >= BaseAddress && address < BaseAddress + (uint)Length && isRegister(address);
    public int ChannelOf(uint address) => channelOf(address);
    public bool IsTrigger(uint address) => isTrigger(address);

    // The memory a write makes the chip play samples from (NES DMC), given
    // the registers as they are after it; null for any other write.
    public (uint Address, int Length)? SampleStart(uint address, byte value, byte[] shadow) =>
        sampleStart(address, value, shadow);

    // Register writes that restore the chip configuration a capture starts in,
    // without restarting any note: control registers first, then the rest.
    public List<(uint Address, byte Value)> InitWrites(byte[] shadow)
    {
        var writes = InitFirst.Select(a => (a, shadow[a - BaseAddress])).ToList();
        for (var i = 0; i < Length; i++)
        {
            var a = BaseAddress + (uint)i;
            if (Owns(a) && !IsTrigger(a) && !InitFirst.Contains(a) && (!skipZeroInit || shadow[i] != 0))
                writes.Add((a, shadow[i]));
        }
        return writes;
    }
}
