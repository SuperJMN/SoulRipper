using System.Buffers.Binary;
using SoulRipper.Output;
using SoulRipper.Snes;

namespace SoulRipper.Tests;

public class SnesTests
{
    // Synthetic uploads. The driver references a table at $5000, with
    // two IDs pointing at the same song. Only voice 2 is active.
    private static byte[] Bank()
    {
        byte[] driver = new byte[128];
        byte[] startup = [0xE8, 0xF0, 0xC5, 0xF1, 0, 0x1C, 0x5D, 0xF5, 0xFF, 0x4F, 0xFD, 0xF5, 0xFE, 0x4F];
        startup.CopyTo(driver, 0);
        return [
            0x80, 0, 0, 0x09, .. driver,
            0x1A, 0, 0, 0x50,
            4, 0x50, 4, 0x50,
            10, 0x50, 0xFF, 0, 4, 0x50,
            0, 0, 0, 0, 0, 0x60, .. new byte[10],
            0, 0, 0, 0x09
        ];
    }

    [Fact]
    public void The_song_runs_from_the_uploaded_entry_with_its_request_preserved()
    {
        var track = Assert.Single(NSpc.Find(Bank()));

        Assert.Equal(0x0900, BinaryPrimitives.ReadUInt16LittleEndian(track.Spc.AsSpan(0x25)));
        Assert.Equal(1, track.Spc[0x1F4]);
        Assert.Equal(0xE0, track.Spc[0xA01]);
        Assert.Equal(0x5004, track.Repeat);
        Assert.Equal(0x5006, track.Jump);
        Assert.Equal((byte)2, Assert.Single(track.Aliases));
    }

    [Fact]
    public void An_alias_can_have_its_own_song_in_another_bank()
    {
        byte[] overlay = [
            8, 0, 0, 0x50,
            0, 0, 4, 0x50,
            10, 0x50, 0, 0,
            0, 0, 0, 0x09
        ];
        var tracks = NSpc.Find([.. Bank(), .. overlay]);

        Assert.Equal(2, tracks.Count);
        Assert.Empty(tracks[0].Aliases);
        Assert.Equal(2, tracks[1].Spc[0x1F4]);
        Assert.Null(tracks[1].Jump);
        Assert.Equal(0xFF, tracks[0].Spc[0x5106]);
        Assert.Equal(0, tracks[1].Spc[0x5106]);
    }

    [Fact]
    public void An_incomplete_upload_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => NSpc.Find(Bank()[..^1]));
    }

    [Fact]
    public void A_jump_outside_the_song_is_rejected()
    {
        var rom = Bank();
        rom[^22] = 0xFC;
        Assert.Throws<ArgumentException>(() => NSpc.Find(rom));
    }

    private static readonly Gd3 Tag = new("Title", "Game", "Super NES");

    [Fact]
    public void The_snapshot_carries_the_exact_intro_and_loop_for_conversion()
    {
        var track = Assert.Single(NSpc.Find(Bank()));
        var spc = SnesRip.TagSpc(track.Spc, Tag, new SpcCapture(new short[64000], 8001, "loop"));

        Assert.Equal("xid6"u8.ToArray(), spc[0x10200..0x10204]);
        Assert.Equal(20, BitConverter.ToInt32(spc, 0x10204));
        Assert.Equal(0x30, spc[0x10208]);
        Assert.Equal(16002, BitConverter.ToInt32(spc, 0x1020C));
        Assert.Equal(0x31, spc[0x10210]);
        Assert.Equal(47998, BitConverter.ToInt32(spc, 0x10214));
        Assert.Equal(track.Spc[0x100..], spc[0x100..0x10200]);
    }

    [Fact]
    public void Stereo_is_stored_in_separate_big_endian_voices()
    {
        var vgm = VgmWriter.EncodePcm(new SpcCapture([0x1234, -1, 0x5678, -2], null, "ended"), Tag);

        Assert.Equal(32000 * 192, BitConverter.ToInt32(vgm, 0x68));
        Assert.Equal(new byte[] { 0x67, 0x66, 0x86 }, vgm[0x100..0x103]);
        Assert.Equal(8, BitConverter.ToInt32(vgm, 0x107));
        Assert.Equal(new byte[] { 0x12, 0x34, 0x56, 0x78, 0xFF, 0xFF, 0xFF, 0xFE }, vgm[0x10F..0x117]);
        Assert.Equal(0, BitConverter.ToInt32(vgm, 0x1C));
    }

    [Fact]
    public void The_loop_skips_the_intro_and_does_not_reload_the_sample_rom()
    {
        var vgm = VgmWriter.EncodePcm(new SpcCapture(new short[64000 * 3], 32000, "loop"), Tag);

        Assert.Equal(132300, BitConverter.ToInt32(vgm, 0x18));
        Assert.Equal(88200, BitConverter.ToInt32(vgm, 0x20));
        var loop = 0x1C + BitConverter.ToInt32(vgm, 0x1C);
        Assert.Equal(0x61, vgm[loop]);
        Assert.Equal(65535, BitConverter.ToUInt16(vgm, loop + 1));
        Assert.Equal(88200 - 65535, BitConverter.ToUInt16(vgm, loop + 4));
        Assert.Equal(0x66, vgm[loop + 6]);
    }

    [Fact]
    public void Long_tracks_give_the_right_channel_its_own_chip()
    {
        var pcm = new short[0x800000];
        pcm[1] = 0x1234;
        var vgm = VgmWriter.EncodePcm(new SpcCapture(pcm, null, "ended"), Tag);

        Assert.Equal(0x40000000 | 32000 * 192, BitConverter.ToInt32(vgm, 0x68));
        var second = 0x100 + 15 + pcm.Length;
        Assert.Equal(0x80800008u, BitConverter.ToUInt32(vgm, second + 3));
        Assert.Equal(0x1234, BinaryPrimitives.ReadUInt16BigEndian(vgm.AsSpan(second + 15)));
    }
}
