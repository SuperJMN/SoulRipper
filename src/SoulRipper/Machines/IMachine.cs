namespace SoulRipper.Machines;

// A console reduced to what sound discovery needs: run frames, snapshot and
// restore the whole machine, poke RAM and observe the CPU bus. Addresses and
// PCs are 32-bit so 16-bit (NES/GB) and 24-bit (Mega Drive) buses share one
// engine.
internal interface IMachine : IDisposable
{
    SoundChip Chip { get; }

    // Bus observers; both report the PC of the accessing instruction.
    Action<uint, byte, uint>? Write { get; set; }
    Action<uint, uint>? Read { get; set; }

    uint StackPointer { get; }

    // Invoked after every emulated frame.
    Action? FrameEnded { get; set; }

    // Last value written to every sound-chip register since power on.
    byte[] ApuShadow { get; }

    // Whether the audio output moved during the last frame: false once every
    // channel is silent, whatever the registers say.
    bool Audible { get; }

    // Sub-frame sample offset (44.1 kHz, 0..samplesPerFrame-1) of the write
    // currently being reported to `Write`. Zero for frame-granular consoles
    // (NES/GB); exact cycle-derived offset on Mega Drive for YM2612 DAC.
    int FrameSampleOffset => 0;

    void RunFrames(int count);
    void Press(IReadOnlyList<string> buttons, int frames);
    object SaveState();
    void LoadState(object state);
    byte Peek(uint address);
    void Poke(uint address, byte value);
    bool IsWorkRam(uint address);

    // Every work-RAM address this machine owns (for checksums and loop-state
    // hashing). Default scans the 16-bit space; 24-bit machines override to
    // list only their physical RAM ranges.
    IReadOnlyList<uint> WorkRamAddresses()
    {
        var list = new List<uint>();
        for (uint a = 0; a < 0x10000; a++)
            if (IsWorkRam(a)) list.Add(a);
        return list;
    }

    // Active subroutine calls on the CPU stack, innermost first: each entry is
    // the call instruction's address and its jump target. Used to find a
    // banked sound driver's fixed-bank dispatcher.
    IEnumerable<(uint CallSite, uint Target)> CallStack() => Array.Empty<(uint, uint)>();

    // Subroutines in the ROM called with an immediate argument (e.g.
    // LDA #imm; JSR addr on NES, LD A,imm; CALL addr on GB, MOVEQ #imm,D0; JSR
    // on Mega Drive), ranked by how many distinct values they receive.
    IReadOnlyList<uint> RoutineCandidates() => Array.Empty<uint>();

    // Invokes the subroutine at `address` with `arg` until it returns,
    // restoring CPU registers afterwards. Returns false if it does not return
    // cleanly within `maxInstructions`.
    bool Call(uint address, byte arg, int maxInstructions = 4000) => false;
}
