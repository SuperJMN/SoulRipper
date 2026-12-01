using System.Buffers.Binary;
using System.Text;
using SoulRipper.Hints;
using SoulRipper.Machines;
using SoulRipper.Output;

namespace SoulRipper.Tests;

public sealed class MegaDriveMachineTests
{
    [Fact]
    public void MegaDrive_chip_maps_channels_triggers_and_skips_zero_init()
    {
        var chip = SoundChip.MegaDrive;
        Assert.Equal("md", chip.Name);
        Assert.True(chip.Owns(SoundChip.MegaDriveYmPort0 + 0x28));
        Assert.True(chip.Owns(SoundChip.MegaDriveYmPort0 + 0x2A));
        Assert.True(chip.Owns(SoundChip.MegaDriveYmPort1 + 0xA0));
        Assert.True(chip.Owns(SoundChip.MegaDrivePsg));
        Assert.True(chip.IsTrigger(SoundChip.MegaDriveYmPort0 + 0x28));
        Assert.True(chip.IsTrigger(SoundChip.MegaDriveYmPort0 + 0x2A));
        Assert.Equal(0, chip.ChannelOf(SoundChip.MegaDriveYmPort0 + 0xA0));
        Assert.Equal(5, chip.ChannelOf(SoundChip.MegaDriveYmPort0 + 0x2A));
        Assert.Equal(5, chip.ChannelOf(SoundChip.MegaDriveYmPort1 + 0xA2));
        Assert.Equal(6, chip.ChannelOf(SoundChip.MegaDrivePsg));
        // Channel 3 Special Mode ($A8-$AE) belongs to channel 2 on Port 0 only.
        Assert.Equal(2, chip.ChannelOf(SoundChip.MegaDriveYmPort0 + 0xA8));
        Assert.Equal(2, chip.ChannelOf(SoundChip.MegaDriveYmPort0 + 0xAE));
        Assert.Equal(-1, chip.ChannelOf(SoundChip.MegaDriveYmPort1 + 0xA8));
        Assert.False(chip.Owns(SoundChip.MegaDriveYmPort1 + 0xA8));

        var shadow = new byte[chip.Length];
        shadow[0x2B] = 0x80; // DAC enable
        shadow[0x28] = 0xF0; // trigger: must be excluded from init
        shadow[0xB0] = 0x07; // algo 7
        var init = chip.InitWrites(shadow);
        Assert.Contains((SoundChip.MegaDriveYmPort0 + 0x2B, (byte)0x80), init);
        Assert.Contains((SoundChip.MegaDriveYmPort0 + 0xB0, (byte)0x07), init);
        Assert.DoesNotContain(init, w => w.Address == SoundChip.MegaDriveYmPort0 + 0x28);
    }

    [Fact]
    public void VgmWriter_encodes_megadrive_clocks_commands_and_subframe_waits()
    {
        var writes = new List<(int Frame, uint Address, byte Value)>
        {
            (0, SoundChip.MegaDriveYmPort0 + 0x2A, 0x80),
            (0, SoundChip.MegaDriveYmPort0 + 0x2A, 0x90),
            (0, SoundChip.MegaDriveYmPort1 + 0xA0, 0x69),
            (0, SoundChip.MegaDrivePsg, 0x90),
        };
        var offsets = new List<int> { 0, 10, 100, 100 };

        var vgm = VgmWriter.Encode("md", Array.Empty<(uint, byte)>(), writes, frames: 1, loopStart: null,
            new Gd3("Track", "Game", "Sega Mega Drive / Genesis"), tailFrames: 1, pal: false, writeOffsets: offsets);

        Assert.Equal(7670454, BinaryPrimitives.ReadInt32LittleEndian(vgm.AsSpan(0x2C)));
        Assert.Equal(3579545, BinaryPrimitives.ReadInt32LittleEndian(vgm.AsSpan(0x0C)));
        Assert.Equal(0x0009, BinaryPrimitives.ReadUInt16LittleEndian(vgm.AsSpan(0x28)));
        Assert.Equal(16, vgm[0x2A]);

        // VGM data starts at 0x100: 0x52 2A 80, short wait 10 samples (0x79), 0x52 2A 90, 0x61 90 00, 0x53 A0 69, 0x50 90
        Assert.Equal(0x52, vgm[0x100]);
        Assert.Equal(0x2A, vgm[0x101]);
        Assert.Equal(0x80, vgm[0x102]);
        Assert.Equal(0x79, vgm[0x103]); // 10-sample wait (0x70 + 10 - 1)
        Assert.Equal(0x52, vgm[0x104]);
        Assert.Equal(0x2A, vgm[0x105]);
        Assert.Equal(0x90, vgm[0x106]);

        // VgmFile reads YM2612 + PSG back (skipping $2A DAC) and Melody extracts FM pitches.
        var parsed = VgmFile.Read(vgm, "fallback");
        Assert.Equal("Track", parsed.Title);
        Assert.Contains((SoundChip.MegaDriveYmPort1 + 0xA0, (byte)0x69), parsed.Writes);
        Assert.Contains((SoundChip.MegaDrivePsg, (byte)0x90), parsed.Writes);
        Assert.DoesNotContain(parsed.Writes, w => w.Address == SoundChip.MegaDriveYmPort0 + 0x2A);
    }

    [Fact]
    public void Melody_extracts_ym2612_pitches_on_low_byte_latch()
    {
        var a = new List<(uint, byte)>
        {
            (SoundChip.MegaDriveYmPort0 + 0xA4, 0x22), (SoundChip.MegaDriveYmPort0 + 0xA0, 0x69),
            (SoundChip.MegaDriveYmPort0 + 0xA4, 0x22), (SoundChip.MegaDriveYmPort0 + 0xA0, 0x8E),
            (SoundChip.MegaDriveYmPort0 + 0xA4, 0x23), (SoundChip.MegaDriveYmPort0 + 0xA0, 0x10),
            (SoundChip.MegaDriveYmPort1 + 0xA5, 0x1A), (SoundChip.MegaDriveYmPort1 + 0xA1, 0x44),
        };
        var m = Melody.Of(a);
        Assert.Equal(4, m.Count);
        Assert.Equal(1.0, m.Similarity(Melody.Of(a)));
    }

    [Fact]
    public void MegaDriveMachine_runs_synthetic_rom_replays_savestate_and_observes_audio()
    {
        var rom = BuildSyntheticRom("U");
        Assert.False(MegaDriveMachine.DetectPal(rom));
        Assert.True(MegaDriveMachine.DetectPal(BuildSyntheticRom("E")));

        using var m = new MegaDriveMachine(rom, pal: false);
        var audioWrites = new List<(uint Address, byte Value, uint Pc, int Offset)>();
        m.Write = (a, v, pc) =>
        {
            if (m.Chip.Owns(a)) audioWrites.Add((a, v, pc, m.FrameSampleOffset));
        };

        m.RunFrames(2);
        Assert.True(m.Audible);
        Assert.Contains(audioWrites, w => w.Address == SoundChip.MegaDriveYmPort0 + 0x28 && w.Value == 0xF0);
        Assert.Contains(audioWrites, w => w.Address == SoundChip.MegaDrivePsg && w.Value == 0x90);
        Assert.True(m.Peek(0x00FF_0000) > 0);

        // Deterministic savestate replay
        var snap = m.SaveState();
        var v0 = m.Peek(0x00FF_0000);
        m.RunFrames(2);
        var v2 = m.Peek(0x00FF_0000);
        m.LoadState(snap);
        Assert.Equal(v0, m.Peek(0x00FF_0000));
        m.RunFrames(2);
        Assert.Equal(v2, m.Peek(0x00FF_0000));

        // Direct 68k Call invokes subroutine at 0x0400 storing D0 into 0xFF0010.
        Assert.True(m.Call(0x0000_0400, 0x5A));
        Assert.Equal(0x5A, m.Peek(0x00FF_0010));
    }

    [Fact]
    public void RomCrcs_includes_deinterleaved_crc_for_smd_roms()
    {
        var plain = BuildSyntheticRom("U");
        var plainCrcs = GameHints.RomCrcs(plain);

        var smd = new byte[0x200 + plain.Length];
        smd[8] = 0xAA;
        smd[9] = 0xBB;
        for (int block = 0; block < plain.Length; block += 0x4000)
        {
            for (int i = 0; i < 0x2000; i++)
            {
                smd[0x200 + block + i] = plain[block + i * 2 + 1];
                smd[0x200 + block + 0x2000 + i] = plain[block + i * 2];
            }
        }

        var smdCrcs = GameHints.RomCrcs(smd);
        Assert.Subset(smdCrcs, plainCrcs);
    }

    [Fact]
    public void Prober_detects_megadrive_loop_despite_dac_pcm_jitter_and_preserves_dac_writes()
    {
        using var m = new FakeMdMachine();
        var dacCounter = 0;
        m.OnFrame = (mach, f) =>
        {
            if (mach.Peek(0x00FF_F00A) == 0x81)
            {
                mach.Poke(0x00FF_F00A, 0);
                mach.Poke(0x00FF_F010, 1);
                mach.Poke(0x00FF_F011, 0);
            }
            if (mach.Peek(0x00FF_F010) == 0)
                return;
            var step = mach.Peek(0x00FF_F011);
            // Deterministic FM + PSG pattern repeating every 150 frames
            mach.BusWrite(SoundChip.MegaDriveYmPort0 + 0xA4, 0x22, 0x072752);
            mach.BusWrite(SoundChip.MegaDriveYmPort0 + 0xA0, (byte)(0x40 + (step % 12)), 0x072752);
            mach.BusWrite(SoundChip.MegaDrivePsg, (byte)(0x90 | (step & 7)), 0x072984);
            // Non-repeating raw PCM DAC stream ($2A) simulating asynchronous Z80 jitter
            mach.BusWrite(SoundChip.MegaDriveYmPort0 + 0x2A, (byte)(0x80 + (dacCounter++ & 0x3F)), 0x00A0_0089);
            mach.Poke(0x00FF_F011, (byte)((step + 1) % 150));
            mach.Audible = true;
        };

        var settings = new DiscoverySettings { ReferenceFrames = 30, MaxFrames = 800, QuietFrames = 20, MusicMinFrames = 60 };
        var prober = new Prober(m, m.SaveState(), settings);
        prober.Apply(new ProbeContext(
            new uint[] { 0x072752, 0x072984, 0x00A0_0089 }, 0x00FF_FD00, 0x00FF_FE00,
            new uint[] { 0x00FF_F00A }, null, new(), 0));

        var sound = prober.Capture(0x00FF_F00A, 0x81);
        Assert.Equal("music", sound.Kind);
        Assert.Equal("loop", sound.End);
        Assert.Equal(150, sound.LoopFrames);
        Assert.Contains(sound.Writes, w => w.Address == SoundChip.MegaDriveYmPort0 + 0x2A);
    }

    [Fact]
    public void Prober_GameOwnedRam_protects_z80_and_driver_block_and_keeps_68k_timers_frozen_under_z80_interleaving()
    {
        using var m = new FakeMdMachine();
        m.OnFrame = (mach, f) =>
        {
            // Game code updates a 68k timer ($FFF614) and simulates a ClearRAM
            // sweeping dormant driver RAM ($FFF020) and Z80 RAM ($A01000).
            mach.BusWrite(0x00FF_F614, (byte)(f & 0xFF), 0x0000_1200);
            mach.BusWrite(0x00FF_F020, 0, 0x0000_1204);
            mach.BusWrite(0x00A0_1000, 0, 0x0000_1208);

            // Variable number of 68k <-> Z80 interleavings per frame depending
            // on the 68k timer, simulating Sonic 1's Z80 DAC loop.
            var switches = 2 + (mach.Peek(0x00FF_F614) & 3);
            for (var i = 0; i < switches; i++)
            {
                mach.BusRead(0x00FF_F614, 0x0000_1210);
                mach.BusWrite(SoundChip.MegaDriveYmPort0 + 0x2A, 0x80, 0x00A0_0089);
            }
            // Uniform 1x/frame 68k sound driver call
            mach.BusRead(0x00FF_F00A, 0x0007_2752);
        };

        var prober = new Prober(m, m.SaveState(), new DiscoverySettings());
        prober.Apply(new ProbeContext(
            new uint[] { 0x0007_2752, 0x00A0_0089 }, 0x00FF_FD00, 0x00FF_FE00,
            new uint[] { 0x00FF_F00A }, null, new(), 0));

        var frozen = prober.GameOwnedRam();
        Assert.True(frozen.ContainsKey(0x00FF_F614));   // 68k game timer stays frozen
        Assert.False(frozen.ContainsKey(0x00FF_F020));  // 1 KB 68k driver block excluded
        Assert.False(frozen.ContainsKey(0x00A0_1000));  // Z80 RAM excluded
    }

    [Fact]
    public void Timeline_DiffFrame_cancels_psg_latch_and_data_only_as_atomic_commands()
    {
        var reference = new Timeline();
        reference.Frames.Add(new List<(uint, byte)>
        {
            (SoundChip.MegaDrivePsg, 0x8A), (SoundChip.MegaDrivePsg, 0x15), // ch0 tone = 0x15A
            (SoundChip.MegaDrivePsg, 0x9F),                                  // ch0 mute
        });
        reference.Offsets.Add(new List<int> { 0, 0, 0 });

        var capture = new Timeline();
        capture.Frames.Add(new List<(uint, byte)>
        {
            (SoundChip.MegaDrivePsg, 0x8A), (SoundChip.MegaDrivePsg, 0x12), // same latch, different data -> keep whole pair!
            (SoundChip.MegaDrivePsg, 0x9F),                                  // identical 1-byte latch -> cancel
        });
        capture.Offsets.Add(new List<int> { 10, 12, 20 });

        var (diff, offsets) = capture.DiffFrameWithOffsets(0, reference);
        Assert.Equal(new (uint, byte)[]
        {
            (SoundChip.MegaDrivePsg, 0x8A),
            (SoundChip.MegaDrivePsg, 0x12),
        }, diff);
        Assert.Equal(new[] { 10, 12 }, offsets);
    }

    [Fact]
    public void MegaDriveMachine_handles_zero_initial_stack_and_clears_upper_d0_in_Call()
    {
        var rom = BuildSyntheticRom("U", initialSp: 0x0000_0000, dirtyD0: true);
        using var m = new MegaDriveMachine(rom, pal: false);
        m.RunFrames(1);

        Assert.Equal(0x0100_0000u, m.StackPointer);
        // Routine at 0x0420 does `ADD.W D0, D0; MOVE.W D0, ($00FF0012).L; RTS`.
        // With clean upper bits in D0, 0x0081 * 2 == 0x0102.
        Assert.True(m.Call(0x0000_0420, 0x81));
        Assert.Equal(0x01, m.Peek(0x00FF_0012));
        Assert.Equal(0x02, m.Peek(0x00FF_0013));
    }

    private sealed class FakeMdMachine : IMachine
    {
        private readonly Dictionary<uint, byte> ram = new();
        private readonly uint[] tracked = { 0x00FF_F00A, 0x00FF_F010, 0x00FF_F011, 0x00FF_F020, 0x00FF_F614, 0x00A0_1000 };
        private int frame;

        public SoundChip Chip => SoundChip.MegaDrive;
        public Action<uint, byte, uint>? Write { get; set; }
        public Action<uint, uint>? Read { get; set; }
        public uint StackPointer => 0x00FF_FE00;
        public Action? FrameEnded { get; set; }
        public byte[] ApuShadow { get; } = new byte[SoundChip.MegaDrive.Length];
        public bool Audible { get; set; }
        public Action<FakeMdMachine, int>? OnFrame { get; set; }

        public byte BusRead(uint address, uint pc)
        {
            Read?.Invoke(address, pc);
            return ram.GetValueOrDefault(address);
        }

        public void BusWrite(uint address, byte value, uint pc)
        {
            if (Chip.Owns(address)) ApuShadow[address - Chip.BaseAddress] = value;
            else ram[address] = value;
            Write?.Invoke(address, value, pc);
        }

        public void RunFrames(int count)
        {
            for (var i = 0; i < count; i++)
            {
                OnFrame?.Invoke(this, frame++);
                FrameEnded?.Invoke();
            }
        }

        public void Press(IReadOnlyList<string> buttons, int frames) => RunFrames(frames);
        public object SaveState() => (new Dictionary<uint, byte>(ram), frame, Audible);
        public void LoadState(object state)
        {
            var (saved, savedFrame, audible) = ((Dictionary<uint, byte>, int, bool))state;
            ram.Clear();
            foreach (var (k, v) in saved) ram[k] = v;
            frame = savedFrame;
            Audible = audible;
        }
        public byte Peek(uint address) => ram.GetValueOrDefault(address);
        public void Poke(uint address, byte value) => ram[address] = value;
        public bool IsWorkRam(uint address) =>
            address is >= 0x00A0_0000 and <= 0x00A0_1FFF or >= 0x00FF_0000 and <= 0x00FF_FFFF;
        public IReadOnlyList<uint> WorkRamAddresses() => tracked;
        public void Dispose() { }
    }

    private static byte[] BuildSyntheticRom(string region, uint initialSp = 0x00FF_FE00, bool dirtyD0 = false)
    {
        var rom = new byte[0x4000];
        PutLong(rom, 0x0000, initialSp);
        PutLong(rom, 0x0004, 0x0000_0200);
        for (int v = 2; v < 64; v++) PutLong(rom, v * 4, 0x0000_0500);
        PutWord(rom, 0x0500, 0x4E73); // RTE

        Encoding.ASCII.GetBytes("SEGA MEGA DRIVE ").CopyTo(rom, 0x0100);
        Encoding.ASCII.GetBytes(region).CopyTo(rom, 0x01F0);

        int pc = 0x0200;
        if (dirtyD0)
        {
            pc = EmitWord(rom, pc, 0x203C); // MOVE.L #$12345600, D0
            pc = EmitLong(rom, pc, 0x1234_5600);
        }
        // PSG tone 0 + full volume
        pc = EmitMoveByte(rom, pc, 0x80, 0x00C0_0011);
        pc = EmitMoveByte(rom, pc, 0x08, 0x00C0_0011);
        pc = EmitMoveByte(rom, pc, 0x90, 0x00C0_0011);
        // YM2612 ch1 note on port 0
        pc = EmitYm(rom, pc, 0xB0, 0x07);
        pc = EmitYm(rom, pc, 0xB4, 0xC0);
        pc = EmitYm(rom, pc, 0x40, 0x00);
        pc = EmitYm(rom, pc, 0x50, 0x1F);
        pc = EmitYm(rom, pc, 0xA4, 0x22);
        pc = EmitYm(rom, pc, 0xA0, 0x69);
        pc = EmitYm(rom, pc, 0x28, 0xF0);
        // Loop incrementing 0xFF0000
        int loop = pc;
        pc = EmitWord(rom, pc, 0x5239); // ADDQ.B #1, abs.l
        pc = EmitLong(rom, pc, 0x00FF_0000);
        int disp = loop - (pc + 2);
        EmitWord(rom, pc, (ushort)(0x6000 | (disp & 0xFF))); // BRA.S loop

        // Subroutine at 0x0400: MOVE.B D0, ($00FF0010).L; RTS
        int sub = 0x0400;
        sub = EmitWord(rom, sub, 0x13C0);
        sub = EmitLong(rom, sub, 0x00FF_0010);
        EmitWord(rom, sub, 0x4E75);

        // Subroutine at 0x0420: ADD.W D0, D0; MOVE.W D0, ($00FF0012).L; RTS
        int sub2 = 0x0420;
        sub2 = EmitWord(rom, sub2, 0xD040); // ADD.W D0, D0
        sub2 = EmitWord(rom, sub2, 0x33C0); // MOVE.W D0, abs.l
        sub2 = EmitLong(rom, sub2, 0x00FF_0012);
        EmitWord(rom, sub2, 0x4E75);

        return rom;
    }

    private static int EmitYm(byte[] rom, int pc, byte reg, byte val)
    {
        pc = EmitMoveByte(rom, pc, reg, 0x00A0_4000);
        return EmitMoveByte(rom, pc, val, 0x00A0_4001);
    }

    private static int EmitMoveByte(byte[] rom, int pc, byte imm, uint addr)
    {
        pc = EmitWord(rom, pc, 0x13FC);
        pc = EmitWord(rom, pc, imm);
        return EmitLong(rom, pc, addr);
    }

    private static int EmitWord(byte[] rom, int pc, ushort v) { PutWord(rom, pc, v); return pc + 2; }
    private static int EmitLong(byte[] rom, int pc, uint v) { PutLong(rom, pc, v); return pc + 4; }
    private static void PutWord(byte[] rom, int o, ushort v) { rom[o] = (byte)(v >> 8); rom[o + 1] = (byte)v; }
    private static void PutLong(byte[] rom, int o, uint v) { rom[o] = (byte)(v >> 24); rom[o + 1] = (byte)(v >> 16); rom[o + 2] = (byte)(v >> 8); rom[o + 3] = (byte)v; }
}
