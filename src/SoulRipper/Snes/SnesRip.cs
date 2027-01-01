using System.Globalization;
using System.Text;
using SoulRipper.Output;

namespace SoulRipper.Snes;

internal static class SnesRip
{
    // $2140 is the CPU side of SPC port 0.
    private const uint Port = 0x2140;

    public static (List<RipEntry> Entries, string Directory) Run(RomFile rom, Options opt, Action<string> log)
    {
        var seconds = opt.Int("max-seconds", 240);
        if (seconds is < 1 or > VgmWriter.MaxPcmSeconds)
            throw new ArgumentException($"SNES --max-seconds must be between 1 and {VgmWriter.MaxPcmSeconds}");
        var data = File.ReadAllBytes(rom.Path);
        // Some SMC dumps have a copier header outside the cartridge.
        if (data.Length % 0x8000 == 512) data = data[512..];
        var profile = opt.Get("profile") is { } path ? Profile.Load(path) : Profile.ForRom(data) ?? Profile.Empty;
        var game = profile.Name ?? rom.Title();
        var names = profile.Names();
        var dir = Path.GetFullPath(opt.Get("out") ?? RipWriter.SafeFileName(game));
        var compress = !opt.Flag("vgm");
        var tracks = NSpc.Find(data);
        log($"{game} [snes]: {tracks.Count} N-SPC tracks, rendering stereo PCM with libgme");
        Directory.CreateDirectory(Path.Combine(dir, "music"));
        Directory.CreateDirectory(Path.Combine(dir, "spc"));
        var entries = new List<RipEntry>();

        // Write one track at a time: an album's worth of PCM can be hundreds of MB.
        foreach (var track in tracks)
        {
            var name = names.GetValueOrDefault(Sound.IdOf(Port, track.Id)) ?? $"Music {track.Id:00}";
            var stem = RipWriter.SafeFileName($"{track.Id:00} - {name}");
            var file = $"music/{stem}.{(compress ? "vgz" : "vgm")}";
            var tag = new Gd3(name, game, RipWriter.SystemNames["snes"], profile.Author, profile.Date,
                $"SPC port 0 request 0x{track.Id:X2}. S-DSP mix rendered as stereo PCM (YMZ280B).");
            log($"Rendering {stem}");
            var audio = SpcCapture.Render(track, seconds);
            if (audio is null)
            {
                log($"Skipping {stem}: silent within the {seconds}s capture limit");
                continue;
            }
            RipWriter.WriteVgm(Path.Combine(dir, file), VgmWriter.EncodePcm(audio, tag), compress);
            File.WriteAllBytes(Path.Combine(dir, "spc", stem + ".spc"), TagSpc(track.Spc, tag, audio));

            var frames = audio.Stereo.Length / 2;
            var sound = new Sound(Port, track.Id, "music", audio.End, frames, audio.LoopStart,
                frames - audio.LoopStart, [0, 1], 0, [], []);
            sound.Aliases.AddRange(track.Aliases.Select(a => Sound.IdOf(Port, a)));
            static double Duration(int n) => Math.Round((double)n / SpcPlayer.Rate, 2);
            entries.Add(new RipEntry(sound, name, file, false, Duration(frames),
                sound.LoopFrames is { } loop ? Duration(loop) : null));
        }
        if (entries.Count == 0)
            throw new InvalidOperationException($"No audible SNES tracks within the {seconds}s capture limit");
        var rip = new RipResult(game, "snes", SpcPlayer.Rate, new Reach(0, [], 0),
            entries.Select(e => e.Sound).ToList(), profile.Author, profile.Date);
        RipWriter.WriteIndex(rip, entries, dir);
        return (entries, dir);
    }

    // Text ID666. Give players enough time for two passes of a loop and
    // avoid a player's default three-minute cutoff on the credits.
    internal static byte[] TagSpc(byte[] snapshot, Gd3 tag, SpcCapture audio)
    {
        var spc = new byte[snapshot.Length + 28];
        snapshot.CopyTo(spc, 0);
        void Text(int offset, string value) =>
            Encoding.ASCII.GetBytes(value.AsSpan(0, Math.Min(value.Length, 32)), spc.AsSpan(offset));
        spc[0x23] = 0x1A;
        Text(0x2E, tag.Track);
        Text(0x4E, tag.Game);
        Text(0xB1, tag.Author);
        var frames = audio.Stereo.Length / 2;
        var length = frames + (frames - audio.LoopStart ?? 0);
        Text(0xA9, Math.Ceiling((double)length / SpcPlayer.Rate).ToString("000", CultureInfo.InvariantCulture));
        Text(0xAC, audio.LoopStart.HasValue ? "05000" : "00000");

        // ID666 rounds to seconds. xid6 keeps the intro and one loop in
        // 1/64000 s units so a converter can place its own loop accurately.
        using var writer = new BinaryWriter(new MemoryStream(spc));
        writer.BaseStream.Position = snapshot.Length;
        writer.Write("xid6"u8);
        writer.Write(20);
        writer.Write(new byte[] { 0x30, 4, 4, 0 });
        writer.Write(2 * (audio.LoopStart ?? frames));
        writer.Write(new byte[] { 0x31, 4, 4, 0 });
        writer.Write(2 * (frames - audio.LoopStart ?? 0));
        writer.Write(new byte[] { 0x35, 0, 2, 0 });
        return spc;
    }
}
