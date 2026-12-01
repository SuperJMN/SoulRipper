using SoulRipper.Hints;

namespace SoulRipper.Tests;

public class TrackPairingTests
{
    private static readonly Sound[] Captured =
    {
        Sounds.Of(0xDFE8, 1, "music", aliases: new byte[] { 0x41 }, writes: new() { (0, 0xFF12, 0xF0), (1, 0xFF13, 0x83) }),
        Sounds.Of(0xDFE8, 2, "music", writes: new() { (0, 0xFF17, 0x77), (3, 0xFF18, 0x10), (5, 0xFF19, 0x86) }),
    };

    private static readonly PlaylistTrack[] Playlist = { new(0, "Overworld", 60, true), new(1, "Boss", 60, true) };

    private static PlayedRip Played(string system, params PlayedTrack[] tracks) => new(system, tracks);

    private static PlayedTrack Track(int track, (ushort, byte)[]? ram = null, (int, ushort, byte)[]? writes = null) =>
        new(track, ram ?? Array.Empty<(ushort, byte)>(), writes ?? Array.Empty<(int, ushort, byte)>());

    [Fact]
    public void A_track_storing_a_discovered_request_takes_its_name()
    {
        var played = Played("gb", Track(0, ram: new (ushort, byte)[] { (0xDFE8, 0x41) }));

        Assert.Equal(new Dictionary<string, string> { ["DFE8_01"] = "Overworld" }, TrackPairing.Pair(Captured, played, Playlist));
    }

    [Fact]
    public void Otherwise_tracks_pair_with_the_capture_they_sound_like()
    {
        var played = Played("gb", Track(1, writes: new (int, ushort, byte)[] { (9, 0xFF17, 0x77), (9, 0xFF18, 0x10), (9, 0xFF19, 0x86) }));

        Assert.Equal(new Dictionary<string, string> { ["DFE8_02"] = "Boss" }, TrackPairing.Pair(Captured, played, Playlist));
    }

    [Fact]
    public void Dissimilar_tracks_stay_unnamed()
    {
        var played = Played("gb", Track(1, writes: new (int, ushort, byte)[] { (0, 0xFF21, 0x01), (0, 0xFF22, 0x02) }));

        Assert.Empty(TrackPairing.Pair(Captured, played, Playlist));
    }

    [Fact]
    public void Bytes_init_sets_to_many_values_are_request_bytes()
    {
        var played = Played("gb", new byte[] { 1, 2, 3, 4 }
            .Select((v, i) => Track(i, ram: new (ushort, byte)[] { (0xDFE8, v), (0xDF00, 1) })).ToArray());

        Assert.Equal(new uint[] { 0xDFE8 }, TrackPairing.RequestBytes(played));
    }

    [Fact]
    public void A_queue_used_by_only_some_tracks_still_counts()
    {
        var music = Enumerable.Range(1, 8).Select(v => Track(v, ram: new (ushort, byte)[] { (0x04F5, (byte)v) }));
        var effects = new byte[] { 1, 2, 4 }.Select(v => Track(100 + v, ram: new (ushort, byte)[] { (0x04F1, v) }));

        Assert.Equal(new uint[] { 0x04F1, 0x04F5 }, TrackPairing.RequestBytes(Played("nes", music.Concat(effects).ToArray())));
    }

    [Fact]
    public void The_nes_stack_is_not_a_request_byte()
    {
        var played = Played("nes", new byte[] { 1, 2, 3 }
            .Select((v, i) => Track(i, ram: new (ushort, byte)[] { (0x01FB, v), (0x00FB, v) })).ToArray());

        Assert.Equal(new uint[] { 0x00FB }, TrackPairing.RequestBytes(played));
    }

    [Fact]
    public void KnownRequestsFor_infers_dedicated_music_queue_and_skips_combined_queues()
    {
        var tracks = Enumerable.Range(0, 4).Select(i => Track(i,
            writes: new (int, ushort, byte)[] { (0, 0x4002, (byte)(0x10 + i)), (1, 0x4003, (byte)(0x20 + i)), (2, 0x4006, (byte)(0x30 + i)) })).ToArray();
        var playlist = Enumerable.Range(0, 4).Select(i => new PlaylistTrack(i, $"Song {i}", 60, true)).ToList();
        var hints = new GameHints("Kiwi Kraze", playlist, Played("nes", tracks), Array.Empty<VgmTrack>());

        var music = Enumerable.Range(0, 4).Select(i => Sounds.Of(0x008E, (byte)i, "music",
            writes: new() { (0, 0x4002, (byte)(0x10 + i)), (1, 0x4003, (byte)(0x20 + i)), (2, 0x4006, (byte)(0x30 + i)) })).ToList();
        var garbage = Sounds.Of(0x008E, 0x20, "music", writes: new() { (0, 0x400E, 0xFF) });
        var separateSfx = Enumerable.Range(1, 3).Select(i => Sounds.Of(0x008C, (byte)i, "sfx")).ToList();

        // Dedicated music queue (008E) + separate SFX queue (008C): infers 008E = {0..3}.
        var inferred = hints.KnownRequestsFor(music.Append(garbage).Concat(separateSfx).ToList());
        Assert.Equal(new HashSet<byte> { 0, 1, 2, 3 }, inferred[0x008E]);

        // Combined single queue (no separate SFX queue): leaves 008E unconstrained so SFX are kept.
        var combined = hints.KnownRequestsFor(music.Append(garbage).ToList());
        Assert.DoesNotContain((uint)0x008E, combined.Keys);
    }
}
