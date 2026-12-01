using SoulRipper.Output;

namespace SoulRipper.Tests;

public class SuspectsTests
{
    private static IEnumerable<string> SuspectIds(IEnumerable<Sound> sounds) =>
        Suspects.Find(sounds).Select(s => s.Id).Order();

    [Fact]
    public void Values_past_a_long_silent_gap_are_suspect()
    {
        var sounds = new byte[] { 1, 2, 3, 5, 6, 0x25, 0x31 }.Select(v => Sounds.Of(0xA460, v));

        Assert.Equal(new[] { "A460_25", "A460_31" }, SuspectIds(sounds));
    }

    [Fact]
    public void Aliases_count_as_responding_values()
    {
        var aliases = Enumerable.Range(0, 10).Select(i => (byte)(2 + 4 * i));
        var sounds = new[] { Sounds.Of(0xA460, 1, aliases: aliases), Sounds.Of(0xA460, 0x28) };

        Assert.Empty(SuspectIds(sounds));
    }

    [Fact]
    public void Gaps_are_judged_per_queue()
    {
        var sounds = new[] { Sounds.Of(0xA460, 1), Sounds.Of(0xA470, 0x30) };

        Assert.Empty(SuspectIds(sounds));
    }

    [Fact]
    public void Multi_bit_values_on_bit_flag_queues_are_suspect()
    {
        var singles = Enumerable.Range(0, 8).Select(b =>
            Sounds.Of(0x04F1, (byte)(1 << b), aliases: b > 0 ? new[] { (byte)((1 << b) | 1) } : null));
        var combos = new[] { Sounds.Of(0x04F1, 0x41) };

        Assert.Equal(new[] { "04F1_41" }, SuspectIds(singles.Concat(combos)));
    }

    [Fact]
    public void A_queue_whose_aliases_ignore_bits_is_not_a_bit_flag_queue()
    {
        var sounds = Enumerable.Range(1, 18).Select(v =>
            Sounds.Of(0xDFE8, (byte)v, "music", aliases: v == 1 ? new byte[] { 0x23, 0x46, 0x5A, 0x6C, 0x96 } : null));

        Assert.Empty(SuspectIds(sounds));
    }

    [Fact]
    public void Values_a_community_rip_does_not_request_on_its_queue_are_suspect()
    {
        var sounds = new[] { Sounds.Of(0xDFE8, 1), Sounds.Of(0xDFE8, 2, aliases: new byte[] { 0x07 }), Sounds.Of(0xDFE8, 3), Sounds.Of(0xDFE0, 9) };
        var known = new Dictionary<uint, HashSet<byte>> { [0xDFE8] = new() { 1, 7 } };

        Assert.Equal(new[] { "DFE8_03" }, Suspects.Find(sounds, known).Select(s => s.Id));
    }

    [Fact]
    public void Sub_second_music_loops_and_out_of_range_max_music_on_looping_drivers_are_suspect()
    {
        Sound MaxMusic(uint q, byte v) =>
            new(q, v, "music", "max", 12000, null, null, new[] { 0, 1 }, (ulong)(q << 8 | v),
                new(), new() { (0, 0x4002, 0x20) });

        var real1 = Sounds.Of(0x008E, 1, "music", frames: 1200, loopStart: 200);
        var real2 = Sounds.Of(0x008E, 5, "music", frames: 900, loopStart: 100);
        var inRangeMax = MaxMusic(0x008E, 3);  // inside [1..5]: kept even offline (named = null)
        var buzz = Sounds.Of(0x008E, 4, "music", frames: 300, loopStart: 295); // 5-frame stuck buzz
        var outOfRangeMax = MaxMusic(0x008E, 7); // past real loops [1..5] -> suspect
        var namedMax = MaxMusic(0x008E, 8);
        var sfxQueueMax = MaxMusic(0x008C, 2); // SFX queue has 0 real looping musics -> suspect
        var named = new HashSet<string> { "008E_08" };

        var flagged = Suspects.Find(
                new[] { real1, real2, inRangeMax, buzz, outOfRangeMax, namedMax, sfxQueueMax }, named: named)
            .Select(s => s.Id).Order().ToArray();

        Assert.Equal(new[] { "008C_02", "008E_04", "008E_07" }, flagged);

        // Offline (named == null): in-range max still kept, out-of-range max flagged.
        var offlineFlagged = Suspects.Find(new[] { real1, real2, inRangeMax, outOfRangeMax })
            .Select(s => s.Id).Order().ToArray();
        Assert.Equal(new[] { "008E_07" }, offlineFlagged);

        // When a driver has < 2 looping musics (e.g. SML offline), unlooped max tracks stay kept.
        var unloopedOnly = Suspects.Find(new[] { MaxMusic(0xDFE8, 3), MaxMusic(0xDFE8, 4) });
        Assert.Empty(unloopedOnly);
    }

    [Fact]
    public void Cross_queue_aliases_do_not_bridge_a_gap_on_another_queue_or_open_a_fake_gap_on_their_own()
    {
        // Aliases on 008D must not hide a real gap on 008C.
        var low = Sounds.Of(0x008C, 1);
        low.Aliases.Add("008D_08");
        low.Aliases.Add("008D_0F");
        var high = Sounds.Of(0x008C, 0x15);
        Assert.Equal(new[] { "008C_15" }, SuspectIds(new[] { low, high }));

        // Conversely, when 008C owns shared sounds 01..14 with aliases 008D_01..008D_14,
        // those aliases still count as responding values on 008D so 008D_15 is not suspect.
        var shared = Enumerable.Range(1, 0x14).Select(v =>
        {
            var s = Sounds.Of(0x008C, (byte)v);
            s.Aliases.Add($"008D_{v:X2}");
            return s;
        }).ToList();
        shared.Add(Sounds.Of(0x008D, 0x00));
        shared.Add(Sounds.Of(0x008D, 0x15));

        Assert.Empty(SuspectIds(shared));
    }

    [Fact]
    public void Dense_second_table_past_a_gap_is_kept_while_sparse_strays_remain_suspect()
    {
        // Sega SMPS single-queue layout: $81-$93 music/jingles, 12-ID reserved
        // gap ($94-$9F), dense $A0-$B0 SFX table, then sparse stray IDs $DE/$E1.
        var music = Enumerable.Range(0x81, 19).Select(v => Sounds.Of(0xFFF00A, (byte)v, "music"));
        var sfx = Enumerable.Range(0xA0, 16).Select(v => Sounds.Of(0xFFF00A, (byte)v, "sfx"));
        var strays = new[] { Sounds.Of(0xFFF00A, 0xDE, "sfx"), Sounds.Of(0xFFF00A, 0xE1, "sfx") };

        Assert.Equal(new[] { "FFF00A_DE", "FFF00A_E1" }, SuspectIds(music.Concat(sfx).Concat(strays)));
    }
}
