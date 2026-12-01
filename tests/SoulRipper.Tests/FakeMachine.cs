using SoulRipper.Machines;

namespace SoulRipper.Tests;

// A silent NES-like machine with plain RAM and optional scripted per-frame
// behaviour, for testing the prober and discovery without an emulator.
internal sealed class FakeMachine((uint Address, byte Value)? crashAt = null) : IMachine
{
    private readonly byte[] ram = new byte[0x10000];
    private int frame;

    public SoundChip Chip => SoundChip.Nes;
    public Action<uint, byte, uint>? Write { get; set; }
    public Action<uint, uint>? Read { get; set; }
    public uint StackPointer => 0x01FF;
    public Action? FrameEnded { get; set; }
    public byte[] ApuShadow { get; } = new byte[SoundChip.Nes.Length];
    public bool Audible { get; set; }
    public Action<FakeMachine, int>? OnFrame { get; set; }
    public (uint CallSite, uint Target)[] Stack { get; set; } = Array.Empty<(uint, uint)>();
    public uint[] Routines { get; set; } = Array.Empty<uint>();
    public Func<FakeMachine, uint, byte, bool>? OnCall { get; set; }

    public IEnumerable<(uint CallSite, uint Target)> CallStack() => Stack;
    public IReadOnlyList<uint> RoutineCandidates() => Routines;
    public bool Call(uint address, byte arg, int maxInstructions = 4000) => OnCall?.Invoke(this, address, arg) ?? false;

    public byte BusRead(uint address, uint pc)
    {
        Read?.Invoke(address, pc);
        return ram[address];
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
            if (crashAt is var (address, value) && ram[address] == value)
                throw new InvalidOperationException("crashed");
            OnFrame?.Invoke(this, frame++);
            FrameEnded?.Invoke();
        }
    }

    public void Press(IReadOnlyList<string> buttons, int frames) => RunFrames(frames);
    public object SaveState() => ((byte[])ram.Clone(), frame, Audible);
    public void LoadState(object state)
    {
        var (saved, savedFrame, audible) = ((byte[], int, bool))state;
        saved.CopyTo(ram, 0);
        frame = savedFrame;
        Audible = audible;
    }
    public byte Peek(uint address) => ram[address];
    public void Poke(uint address, byte value) => ram[address] = value;
    public bool IsWorkRam(uint address) => address < 0x0800;

    public void Dispose()
    {
    }
}
