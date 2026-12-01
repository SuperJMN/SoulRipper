using SoulRipper.Machines;

namespace SoulRipper.Hints;

// The pitches each channel plays, in order, without timing or repeats. Two
// logs of the same tune from different players (another emulator, a logger
// that drops redundant writes, the driver rewriting registers every frame)
// differ in their raw writes but keep this: the Zelda pack on vgmrips scores
// 0.15 against our Overworld capture on raw writes and 0.99 on pitches.
internal sealed class Melody
{
    // Pitch registers: (channel, low byte?) for NES APU, Game Boy DMG and Mega Drive YM2612.
    private static readonly Dictionary<uint, (int Channel, bool Low)> Pitch = new()
    {
        [0x4002] = (0, true), [0x4003] = (0, false),
        [0x4006] = (1, true), [0x4007] = (1, false),
        [0x400A] = (2, true), [0x400B] = (2, false),
        [0x400E] = (3, true),
        [0xFF13] = (0, true), [0xFF14] = (0, false),
        [0xFF18] = (1, true), [0xFF19] = (1, false),
        [0xFF1D] = (2, true), [0xFF1E] = (2, false),
        [0xFF22] = (3, true),
        // YM2612 Port 0 channels 0..2: $A4..$A6 hold block+Fnum high, $A0..$A2 latch Fnum low.
        [SoundChip.MegaDriveYmPort0 + 0xA0] = (0, true), [SoundChip.MegaDriveYmPort0 + 0xA4] = (0, false),
        [SoundChip.MegaDriveYmPort0 + 0xA1] = (1, true), [SoundChip.MegaDriveYmPort0 + 0xA5] = (1, false),
        [SoundChip.MegaDriveYmPort0 + 0xA2] = (2, true), [SoundChip.MegaDriveYmPort0 + 0xA6] = (2, false),
        // YM2612 Port 1 channels 3..5.
        [SoundChip.MegaDriveYmPort1 + 0xA0] = (3, true), [SoundChip.MegaDriveYmPort1 + 0xA4] = (3, false),
        [SoundChip.MegaDriveYmPort1 + 0xA1] = (4, true), [SoundChip.MegaDriveYmPort1 + 0xA5] = (4, false),
        [SoundChip.MegaDriveYmPort1 + 0xA2] = (5, true), [SoundChip.MegaDriveYmPort1 + 0xA6] = (5, false),
    };

    // Ratio between the NTSC (RP2A03) and PAL (RP2A07) NES CPU clocks; a PAL
    // ROM's pitch table writes timers ~7.65% smaller for the same musical note.
    public const double NesPalToNtsc = 1789772.5 / 1662607.0;

    // Enough of a tune to tell it apart while keeping comparisons cheap.
    public const int MaxNotes = 120;

    private readonly List<int>[] channels;

    private Melody(List<int>[] channels) => this.channels = channels;

    public int Count => channels.Sum(c => c.Count);

    public static Melody Of(IEnumerable<(uint Address, byte Value)> writes)
    {
        var channels = Enumerable.Range(0, 6).Select(_ => new List<int>()).ToArray();
        var low = new int[6];
        var high = new int[6];
        foreach (var (address, value) in writes)
        {
            if (!Pitch.TryGetValue(address, out var p))
                continue;
            var isYm = address >= SoundChip.MegaDriveBase;
            if (p.Low)
            {
                low[p.Channel] = value;
            }
            else
            {
                high[p.Channel] = isYm ? value & 0x3F : value & 7;
                // YM2612 hardware latches $A4-$A6 and only applies the new pitch
                // when $A0-$A2 is written next; emitting on $A4 would add a
                // transient mixed-octave phantom pitch.
                if (isYm) continue;
            }
            var notes = channels[p.Channel];
            var pitch = high[p.Channel] << 8 | low[p.Channel];
            if (isYm && pitch == 0) continue;
            if (notes.Count < MaxNotes && (notes.Count == 0 || notes[^1] != pitch))
                notes.Add(pitch);
        }
        return new Melody(channels);
    }

    // Same melodic contour quantized to semitones after scaling NES tone timers
    // by `timerScale`, so a PAL NES ROM matches an NTSC VGM pack (or vice versa)
    // even though their raw timer values differ by ~7.65%. Game Boy and Mega
    // Drive registers are ignored here (GB has no PAL/NTSC clock split and MD
    // FM uses block+F-number rather than an inverse timer).
    public static Melody OfSemitones(IEnumerable<(uint Address, byte Value)> writes, double timerScale = 1.0)
    {
        var channels = Enumerable.Range(0, 4).Select(_ => new List<int>()).ToArray();
        var low = new int[4];
        var high = new int[4];
        foreach (var (address, value) in writes)
        {
            if (address >= 0xFF00 || !Pitch.TryGetValue(address, out var p))
                continue;
            if (p.Low) low[p.Channel] = value;
            else high[p.Channel] = value & 7;
            var pitch = high[p.Channel] << 8 | low[p.Channel];
            int note;
            if (p.Channel == 3)
            {
                note = pitch;
            }
            else
            {
                if (pitch < 8)
                    continue;
                note = (int)Math.Round(12.0 * Math.Log2((pitch + 1) * timerScale));
            }
            var notes = channels[p.Channel];
            if (notes.Count < MaxNotes && (notes.Count == 0 || notes[^1] != note))
                notes.Add(note);
        }
        return new Melody(channels);
    }

    // Matched pitches over all pitches, channel by channel (0..1).
    public double Similarity(Melody other)
    {
        var total = Count + other.Count;
        if (total == 0)
            return 0;
        var matched = 0.0;
        var len = Math.Min(channels.Length, other.channels.Length);
        for (var c = 0; c < len; c++)
        {
            var (a, b) = (channels[c], other.channels[c]);
            if (a.Count > 0 && b.Count > 0)
                matched += SequenceMatcher.Ratio(a, b) * (a.Count + b.Count);
        }
        return matched / total;
    }

    // Upper bound of Similarity, to skip pairs that cannot reach a threshold.
    public double Bound(Melody other)
    {
        var total = Count + other.Count;
        return total == 0 ? 0 : 2.0 * channels.Zip(other.channels, (a, b) => Math.Min(a.Count, b.Count)).Sum() / total;
    }
}
