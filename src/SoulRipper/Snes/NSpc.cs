using System.Buffers.Binary;

namespace SoulRipper.Snes;

// N-SPC games upload a driver, instruments and a song bank, then replace
// parts of SPC RAM when the player enters a different area.
internal static class NSpc
{
    internal sealed record Track(byte Id, byte[] Spc, int? Repeat, int? Jump, List<byte> Aliases);
    private sealed record Block(int Offset, int Address, int Size);
    private sealed record Upload(int Entry, List<Block> Blocks)
    {
        public void Apply(byte[] rom, byte[] ram)
        {
            foreach (var b in Blocks)
                rom.AsSpan(b.Offset, b.Size).CopyTo(ram.AsSpan(b.Address));
        }
    }

    private static int Word(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset));

    // The last zero-length transfer tells the IPL where to start executing.
    private static Upload? ReadUpload(byte[] rom, int offset)
    {
        var blocks = new List<Block>();
        while (offset <= rom.Length - 4 && blocks.Count < 64)
        {
            var size = Word(rom, offset);
            var address = Word(rom, offset + 2);
            offset += 4;
            if (size == 0) return blocks.Count == 0 ? null : new Upload(address, blocks);
            if (offset > rom.Length - size || address < 0x100 || address + size > 65536 ||
                blocks.Any(b => address < b.Address + b.Size && b.Address < address + size))
                return null;
            blocks.Add(new Block(offset, address, size));
            offset += size;
        }
        return null;
    }

    public static List<Track> Find(byte[] rom)
    {
        for (var i = 0; i <= rom.Length - 4; i++)
        {
            // The first transfer starts on an SPC page boundary.
            if (rom[i + 2] != 0 || rom[i + 3] == 0 || Word(rom, i) == 0) continue;
            var upload = ReadUpload(rom, i);
            if (upload is null) continue;
            var driver = upload.Blocks.Find(b => b.Address == upload.Entry && b.Size >= 128);
            if (driver is null) continue;

            ReadOnlySpan<byte> code = rom.AsSpan(driver.Offset, driver.Size);
            var clear = code[..128].IndexOf((ReadOnlySpan<byte>)[0xE8, 0xF0, 0xC5, 0xF1, 0x00]);
            if (clear < 0) continue;
            var table = SongTable(code);
            var songs = upload.Blocks.Find(b => b.Address == table);
            if (songs is null) continue;

            var ram = new byte[65536];
            upload.Apply(rom, ram);
            // The request is already in port 0 on SPC load. Preserve it when
            // the driver clears the ports before enabling the timers.
            ram[upload.Entry + clear + 1] &= 0xEF;
            var tracks = new Dictionary<byte, Track>();
            AddBank(ram, upload.Entry, table, tracks);
            for (var p = 0; p <= rom.Length - 4; p++)
            {
                if (p + 4 == songs.Offset || Word(rom, p + 2) != table || Word(rom, p) == 0) continue;
                var bank = ReadUpload(rom, p);
                if (bank?.Entry != upload.Entry) continue;
                var image = (byte[])ram.Clone();
                bank.Apply(rom, image);
                AddBank(image, upload.Entry, table, tracks);
            }
            // An alias in one bank can be a song in its own right in
            // another (Zelda's ending). Prefer the independent entry.
            foreach (var t in tracks.Values) t.Aliases.RemoveAll(tracks.ContainsKey);
            if (tracks.Count > 0) return tracks.Values.OrderBy(t => t.Id).ToList();
        }
        throw new ArgumentException("unsupported SNES sound driver or incomplete N-SPC song banks");
    }

    private static int SongTable(ReadOnlySpan<byte> code)
    {
        // ASL A / MOV X,A / MOV A,table-1+X / MOV Y,A / MOV A,table-2+X.
        // Requests are numbered from one.
        for (var i = 0; i <= code.Length - 9; i++)
        {
            if (code[i] != 0x1C || code[i + 1] != 0x5D || code[i + 2] != 0xF5 ||
                code[i + 5] != 0xFD || code[i + 6] != 0xF5) continue;
            var high = BinaryPrimitives.ReadUInt16LittleEndian(code[(i + 3)..]);
            var low = BinaryPrimitives.ReadUInt16LittleEndian(code[(i + 7)..]);
            if (high == low + 1) return low + 2;
        }
        return -1;
    }

    private static void AddBank(byte[] ram, int entry, int table, Dictionary<byte, Track> tracks)
    {
        var byPointer = new Dictionary<int, Track>();
        var end = Math.Min(65536, table + 2 * 0x7F);
        for (var p = table; p + 2 <= end; p += 2)
        {
            var song = Word(ram, p);
            if (song < 0x100) continue;
            if (song > table) end = Math.Min(end, song);
            var id = (byte)((p - table) / 2 + 1);
            if (tracks.ContainsKey(id)) continue;
            if (byPointer.TryGetValue(song, out var previous))
            {
                previous.Aliases.Add(id);
                continue;
            }
            if (!Sequence(ram, song, out var repeat, out var jump)) continue;
            var spc = new byte[0x10200];
            "SNES-SPC700 Sound File Data v0.30\x1A\x1A\x1B\x1E"u8.CopyTo(spc);
            BinaryPrimitives.WriteUInt16LittleEndian(spc.AsSpan(0x25), (ushort)entry);
            ram.CopyTo(spc, 0x100);
            spc[0x1F4] = id;
            var track = new Track(id, spc, repeat, jump, []);
            byPointer.Add(song, track);
            tracks.Add(id, track);
        }
    }

    // A song lists blocks of eight voice pointers, ending in a stop or
    // an unconditional jump back to an earlier phrase.
    private static bool Sequence(byte[] ram, int song, out int? repeat, out int? jump)
    {
        repeat = jump = null;
        for (var p = song; p <= 65534 && p < song + 512; p += 2)
        {
            var phrase = Word(ram, p);
            if (phrase == 0) return p > song;
            if (phrase == 0xFF && p <= 65532)
            {
                var target = Word(ram, p + 2);
                if (target < song || target >= p || (target - song) % 2 != 0) return false;
                (repeat, jump) = (target, p);
                return true;
            }
            if (phrase < 0x100 || phrase > 65520) return false;
            var active = false;
            for (var v = 0; v < 16; v += 2)
            {
                var voice = Word(ram, phrase + v);
                if (voice is > 0 and < 0x100) return false;
                active |= voice != 0;
            }
            if (!active) return false;
        }
        return false;
    }
}
