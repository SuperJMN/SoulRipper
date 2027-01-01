using System.Buffers.Binary;
using System.Text;
using SoulRipper.Machines;

namespace SoulRipper.Output;

// GD3 tag fields of a VGM.
internal sealed record Gd3(string Track, string Game, string System, string Author = "", string Date = "", string Notes = "");

// Encodes per-frame sound-chip register writes as VGM 1.61:
//  - NES APU (command 0xB4, clock at 0x84, DMC blocks 0xC2)
//  - Game Boy DMG (command 0xB3, clock at 0x80)
//  - Sega Mega Drive YM2612 (0x52/0x53, clock at 0x2C) + SN76489 PSG (0x50, clock at 0x0C)
internal static partial class VgmWriter
{
    public const int SampleRate = 44100;
    private const int Header = 0x100;

    private sealed record Chip(int Clock, int ClockOffset, int SecondClock, int SecondClockOffset,
        byte Command, uint RegisterBase, double FramesPerSecond, int Rate, (uint, byte)[] Silence);

    private static readonly Chip Nes = new(1789772, 0x84, 0, 0, 0xB4, 0x4000, 60.0, 60, new (uint, byte)[] { (0x4015, 0x00) });
    private static readonly Chip NesPal = new(1662607, 0x84, 0, 0, 0xB4, 0x4000, 1662607.0 / 33247.5, 50, new (uint, byte)[] { (0x4015, 0x00) });
    private static readonly Chip GameBoy = new(4194304, 0x80, 0, 0, 0xB3, 0xFF10, 4194304.0 / 70224, 60, new (uint, byte)[] { (0xFF26, 0x00) });

    private static readonly (uint, byte)[] MegaDriveSilence =
    {
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x00),
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x01),
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x02),
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x04),
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x05),
        (SoundChip.MegaDriveYmPort0 + 0x28, 0x06),
        (SoundChip.MegaDriveYmPort0 + 0x2B, 0x00),
        (SoundChip.MegaDrivePsg, 0x9F),
        (SoundChip.MegaDrivePsg, 0xBF),
        (SoundChip.MegaDrivePsg, 0xDF),
        (SoundChip.MegaDrivePsg, 0xFF),
    };

    private static readonly Chip MegaDrive = new(7670454, 0x2C, 3579545, 0x0C, 0x52, SoundChip.MegaDriveBase, 53_693_175.0 / (3420.0 * 262.0), 60, MegaDriveSilence);
    private static readonly Chip MegaDrivePal = new(7600489, 0x2C, 3546893, 0x0C, 0x52, SoundChip.MegaDriveBase, 53_203_424.0 / (3420.0 * 313.0), 50, MegaDriveSilence);

    // `init` restores the chip state the capture started in. With
    // `loopStart`, frames loopStart..frames-1 loop forever; otherwise the chip
    // is silenced and a short tail appended.
    public static byte[] Encode(string system, IEnumerable<(uint Address, byte Value)> init,
        IReadOnlyList<(int Frame, uint Address, byte Value)> writes, int frames, int? loopStart, Gd3 gd3, int tailFrames = 3,
        IReadOnlyList<(int Frame, uint Address, byte[] Data)>? samples = null, bool pal = false,
        IReadOnlyList<int>? writeOffsets = null)
    {
        var chip = system switch
        {
            "gb" => GameBoy,
            "md" => pal ? MegaDrivePal : MegaDrive,
            _ => pal ? NesPal : Nes,
        };
        var indexed = Enumerable.Range(0, writes.Count)
            .Select(i => (writes[i].Frame, writes[i].Address, writes[i].Value, Offset: writeOffsets is not null && i < writeOffsets.Count ? writeOffsets[i] : 0))
            .ToLookup(w => w.Frame);
        var samplesByFrame = (samples ?? Array.Empty<(int, uint, byte[])>()).ToLookup(b => b.Frame);
        var data = new List<byte>();
        var totalSamples = 0;
        var fraction = 0.0;
        var samplesPerFrame = SampleRate / chip.FramesPerSecond;

        void Register(uint address, byte value)
        {
            if (system == "md")
            {
                if (address == SoundChip.MegaDrivePsg)
                    data.AddRange(new byte[] { 0x50, value });
                else if (address >= SoundChip.MegaDriveYmPort1)
                    data.AddRange(new byte[] { 0x53, (byte)(address - SoundChip.MegaDriveYmPort1), value });
                else
                    data.AddRange(new byte[] { 0x52, (byte)(address - SoundChip.MegaDriveYmPort0), value });
                return;
            }
            data.AddRange(new[] { chip.Command, (byte)(address - chip.RegisterBase), value });
        }

        void DataBlock(uint address, byte[] bytes)
        {
            data.AddRange(new byte[] { 0x67, 0x66, 0xC2 });
            data.AddRange(BitConverter.GetBytes(bytes.Length + 2));
            data.AddRange(new[] { (byte)address, (byte)(address >> 8) });
            data.AddRange(bytes);
        }

        void Wait(int n, bool exactLong = false)
        {
            if (n <= 0) return;
            totalSamples += n;
            if (!exactLong && n <= 16)
            {
                data.Add((byte)(0x70 + n - 1));
                return;
            }
            while (n > 0)
            {
                var chunk = Math.Min(n, 65535);
                data.AddRange(new byte[] { 0x61, (byte)chunk, (byte)(chunk >> 8) });
                n -= chunk;
            }
        }

        int NextFrameSamples()
        {
            fraction += samplesPerFrame;
            var n = (int)Math.Round(fraction, MidpointRounding.ToEven);
            fraction -= n;
            return n;
        }

        foreach (var (a, v) in init)
            Register(a, v);

        int? loopOffset = null;
        var loopSamples = 0;
        for (var frame = 0; frame < frames; frame++)
        {
            if (frame == loopStart)
                (loopOffset, loopSamples) = (data.Count, totalSamples);
            foreach (var (_, address, bytes) in samplesByFrame[frame])
                DataBlock(address, bytes);

            var frameSamples = NextFrameSamples();
            var cursor = 0;
            foreach (var w in indexed[frame])
            {
                if (w.Offset > cursor && w.Offset < frameSamples)
                {
                    Wait(w.Offset - cursor);
                    cursor = w.Offset;
                }
                Register(w.Address, w.Value);
            }
            // Keep 0x61 encoding for whole-frame waits so NES/GB output stays byte-identical.
            Wait(frameSamples - cursor, exactLong: cursor == 0);
        }

        if (loopOffset is null)
        {
            foreach (var (a, v) in chip.Silence)
                Register(a, v);
            for (var i = 0; i < tailFrames; i++)
                Wait(NextFrameSamples(), exactLong: true);
        }
        data.Add(0x66);

        var file = CreateFile(gd3, data.Count, totalSamples, loopOffset, loopSamples);
        data.CopyTo(file, Header);
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(offset), value);
        Put(0x24, chip.Rate);
        Put(chip.ClockOffset, chip.Clock);
        if (chip.SecondClock > 0)
        {
            Put(chip.SecondClockOffset, chip.SecondClock);
            // SN76489 standard Genesis feedback (0x0009) and 16-bit shift register.
            if (system == "md")
            {
                BinaryPrimitives.WriteUInt16LittleEndian(file.AsSpan(0x28), 0x0009);
                file[0x2A] = 16;
            }
        }
        return file;
    }

    private static byte[] CreateFile(Gd3 gd3, int length, int totalSamples, int? loopOffset, int loopSamples)
    {
        var tag = Gd3Block(gd3);
        var file = new byte[Header + length + tag.Length];
        "Vgm "u8.CopyTo(file);
        void Put(int offset, int value) => BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(offset), value);
        var gd3Position = Header + length;
        Put(0x04, file.Length - 4);
        Put(0x08, 0x161);
        Put(0x14, gd3Position - 0x14);
        Put(0x18, totalSamples);
        if (loopOffset is { } lo)
        {
            Put(0x1C, Header + lo - 0x1C);
            Put(0x20, totalSamples - loopSamples);
        }
        Put(0x34, Header - 0x34);
        tag.CopyTo(file, gd3Position);
        return file;
    }

    private static byte[] Gd3Block(Gd3 g)
    {
        var fields = new[] { g.Track, "", g.Game, "", g.System, "", g.Author, "", g.Date, "", g.Notes };
        var body = fields.SelectMany(f => Encoding.Unicode.GetBytes(f + "\0")).ToArray();
        var block = new byte[12 + body.Length];
        "Gd3 "u8.CopyTo(block);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(4), 0x100);
        BinaryPrimitives.WriteInt32LittleEndian(block.AsSpan(8), body.Length);
        body.CopyTo(block, 12);
        return block;
    }
}
