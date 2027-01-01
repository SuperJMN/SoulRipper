using System.Runtime.InteropServices;

namespace SoulRipper.Snes;

// Game_Music_Emu runs both the SPC700 program and the DSP at the native rate.
internal sealed class SpcPlayer : IDisposable
{
    public const int Rate = 32000;
    private IntPtr handle;

    public SpcPlayer(byte[] spc)
    {
        try
        {
            Check(gme_open_data(spc, new CLong(spc.Length), out handle, Rate));
            gme_ignore_silence(handle, 1);
            gme_set_autoload_playback_limit(handle, 0);
            Check(gme_start_track(handle, 0));
        }
        catch (Exception ex)
        {
            Dispose();
            if (ex is DllNotFoundException or EntryPointNotFoundException)
                throw new InvalidOperationException("SNES rendering requires Game_Music_Emu (libgme 0.6.3 or later).", ex);
            throw;
        }
    }

    public void Play(short[] samples) => Check(gme_play(handle, samples.Length, samples));

    public void Dispose()
    {
        if (handle != IntPtr.Zero) gme_delete(handle);
        handle = IntPtr.Zero;
    }

    private static void Check(IntPtr error)
    {
        if (error != IntPtr.Zero) throw new InvalidOperationException(Marshal.PtrToStringAnsi(error));
    }

    private const string Library = "gme";

    static SpcPlayer()
    {
        // Linux runtime packages often install only the versioned soname.
        if (OperatingSystem.IsLinux())
            NativeLibrary.SetDllImportResolver(typeof(SpcPlayer).Assembly, (name, assembly, search) =>
                name == Library && NativeLibrary.TryLoad("libgme.so.0", assembly, search, out var lib) ? lib : IntPtr.Zero);
    }

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr gme_open_data(byte[] data, CLong size, out IntPtr emu, int rate);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void gme_ignore_silence(IntPtr emu, int ignore);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void gme_set_autoload_playback_limit(IntPtr emu, int enabled);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr gme_start_track(IntPtr emu, int index);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr gme_play(IntPtr emu, int count, [Out] short[] samples);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    private static extern void gme_delete(IntPtr emu);
}
