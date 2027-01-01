using System.Buffers.Binary;
using SoulRipper.Snes;

namespace SoulRipper.Output;

internal static partial class VgmWriter
{
    // VGM has no S-DSP device. Two hard-panned YMZ280B voices can play
    // the 16-bit stereo mix at its original sample rate. Each chip has
    // 24-bit byte addresses, so longer tracks need one chip per side.
    public const int MaxPcmSeconds = 0xFFFFFF / (2 * SpcPlayer.Rate);

    public static byte[] EncodePcm(SpcCapture capture, Gd3 gd3)
    {
        var pcm = capture.Stereo;
        var frames = pcm.Length / 2;
        if (frames is 0 or > 0x7FFFFF || pcm.Length % 2 != 0 ||
            capture.LoopStart < 0 || capture.LoopStart >= frames)
            throw new ArgumentException("invalid stereo PCM length or loop");

        var dual = frames * 4 > 0xFFFFFF;
        var chipSize = dual ? frames * 2 : frames * 4;
        var blockSize = 15 + chipSize;
        var dataSize = dual ? blockSize * 2 : blockSize;
        var commands = new List<byte>();
        for (var side = 0; side < 2; side++)
        {
            var secondChip = dual && side == 1;
            var voice = dual ? 0 : side * 4;
            var begin = dual ? 0 : side * frames * 2;
            void Write(int reg, int value)
            {
                commands.Add(secondChip ? (byte)0xAD : (byte)0x5D);
                commands.Add((byte)reg);
                commands.Add((byte)value);
            }
            void Address(int reg, int address)
            {
                Write(voice + 0x20 + reg, address >> 16);
                Write(voice + 0x40 + reg, address >> 8);
                Write(voice + 0x60 + reg, address);
            }

            if (voice == 0) Write(0xFF, 0x80);
            Write(voice, 0xFF);
            Write(voice + 2, 0xFF);
            Write(voice + 3, side == 0 ? 1 : 15);
            Address(0, begin);
            Address(3, begin + frames * 2);
            if (capture.LoopStart is { } start)
            {
                Address(1, begin + start * 2);
                Address(2, begin + frames * 2);
            }
            // PCM16, key on, pitch 511 (clock / 192), optional loop.
            Write(voice + 1, capture.LoopStart.HasValue ? 0xF1 : 0xE1);
        }

        static int Ticks(int samples) => (int)Math.Round((double)samples * SampleRate / SpcPlayer.Rate);
        void Wait(int ticks)
        {
            while (ticks > 0)
            {
                var n = Math.Min(65535, ticks);
                commands.Add(0x61);
                commands.Add((byte)n);
                commands.Add((byte)(n >> 8));
                ticks -= n;
            }
        }

        var total = Ticks(frames);
        var intro = Ticks(capture.LoopStart ?? 0);
        Wait(intro);
        int? loopOffset = capture.LoopStart.HasValue ? dataSize + commands.Count : null;
        Wait(total - intro);
        commands.Add(0x66);

        var file = CreateFile(gd3, dataSize + commands.Count, total, loopOffset, intro);
        BinaryPrimitives.WriteInt32LittleEndian(file.AsSpan(0x68), SpcPlayer.Rate * 192 | (dual ? 0x40000000 : 0));
        for (var chip = 0; chip < (dual ? 2 : 1); chip++)
        {
            var block = file.AsSpan(Header + chip * blockSize, blockSize);
            block[0] = 0x67;
            block[1] = 0x66;
            block[2] = 0x86;
            BinaryPrimitives.WriteInt32LittleEndian(block[3..], (chipSize + 8) | (chip << 31));
            BinaryPrimitives.WriteInt32LittleEndian(block[7..], chipSize);
            // The four-byte ROM start address at offset 11 is zero.
            var samples = block[15..];
            for (var i = 0; i < chipSize / 2; i++)
            {
                var side = dual ? chip : i / frames;
                BinaryPrimitives.WriteInt16BigEndian(samples[(2 * i)..], pcm[(i % frames) * 2 + side]);
            }
        }
        commands.CopyTo(file, Header + dataSize);
        return file;
    }
}
