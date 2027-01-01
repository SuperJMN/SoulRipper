using System.Runtime.InteropServices;

namespace SoulRipper.Snes;

internal sealed record SpcCapture(short[] Stereo, int? LoopStart, string End)
{
    // Compare the real performance with two disposable copies that stop
    // at the loop entry and the jump. This measures phrase boundaries in
    // samples, including tempo changes, without trying to match echo tails.
    public static SpcCapture? Render(NSpc.Track track, int seconds)
    {
        using var player = new SpcPlayer(track.Spc);
        using var intro = StoppedAt(track, track.Repeat);
        using var once = StoppedAt(track, track.Jump);
        var buffer = new short[SpcPlayer.Rate / 10 * 2];
        var probe = new short[buffer.Length];
        var pcm = new List<short>();
        int? start = null;
        var lastSound = 0;
        for (var i = 0; i < seconds * 10; i++)
        {
            player.Play(buffer);
            if (intro is not null) start ??= Difference(intro);
            if (once is not null && Difference(once) is { } end && start is { } loop && end > loop)
            {
                pcm.AddRange(buffer.AsSpan(0, 2 * end - pcm.Count));
                return new SpcCapture(pcm.ToArray(), loop, "loop");
            }
            pcm.AddRange(buffer);
            if (buffer.AsSpan().ContainsAnyExceptInRange((short)-8, (short)8))
                lastSound = pcm.Count;
            if (once is null && lastSound > 0 && pcm.Count - lastSound >= 4 * SpcPlayer.Rate)
                return new SpcCapture(CollectionsMarshal.AsSpan(pcm)[..(lastSound + buffer.Length)].ToArray(), null, "ended");
        }
        if (lastSound == 0) return null;
        return new SpcCapture(pcm.ToArray(), null, "max");

        int? Difference(SpcPlayer comparison)
        {
            comparison.Play(probe);
            var same = buffer.AsSpan().CommonPrefixLength(probe);
            return same == buffer.Length ? null : (pcm.Count + same) / 2;
        }
    }

    private static SpcPlayer? StoppedAt(NSpc.Track track, int? address)
    {
        if (address is not { } p) return null;
        var spc = (byte[])track.Spc.Clone();
        spc.AsSpan(0x100 + p, 2).Clear();
        return new SpcPlayer(spc);
    }
}
