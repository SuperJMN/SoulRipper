namespace SoulRipper.Tests;

internal static class Sounds
{
    public static Sound Of(uint queue, byte value, string kind = "sfx", IEnumerable<byte>? aliases = null,
        int frames = 60, int? loopStart = null, List<(int, uint, byte)>? writes = null)
    {
        var sound = new Sound(queue, value, kind, loopStart is null ? "ended" : "loop", frames, loopStart,
            frames - loopStart, new[] { 0, 1 }, (ulong)(queue << 8 | value),
            new List<(uint, byte)> { (0xFF26, 0x80) },
            writes ?? new List<(int, uint, byte)> { (0, 0xFF12, 0xF0), (0, 0xFF14, 0x87) });
        sound.Aliases.AddRange((aliases ?? Array.Empty<byte>()).Select(a => Sound.IdOf(queue, a)));
        return sound;
    }
}
