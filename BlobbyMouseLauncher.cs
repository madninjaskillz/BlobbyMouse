// Small launcher kept at %LOCALAPPDATA%\BlobbyMouse\BlobbyMouse.exe (no uiAccess, not signed).
// The real app is C:\Program Files\BlobbyMouse\BlobbyMouse.exe (signed, uiAccess).
//   --restore          bring the Windows pointers back (works even if the main app is broken/missing)
//   --watchdog <pid>   wait for the main app to exit, then restore the Windows pointers
//   anything else      forwarded to the installed app (no args = start it, --exit, --always, ...)
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

static class Launcher
{
    [DllImport("user32.dll")] static extern bool SystemParametersInfo(uint a, uint b, IntPtr c, uint d);
    static void Restore() { SystemParametersInfo(0x0057 /*SPI_SETCURSORS*/, 0, IntPtr.Zero, 0); }

    static int Main(string[] args)
    {
        int i = Array.IndexOf(args, "--watchdog"), pid;
        if (i >= 0)
        {
            if (i + 1 < args.Length && int.TryParse(args[i + 1], out pid))
                try { Process.GetProcessById(pid).WaitForExit(); } catch { }
            Restore();
            return 0;
        }
        if (Array.IndexOf(args, "--restore") >= 0) { Restore(); return 0; }
        string main = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"BlobbyMouse\BlobbyMouse.exe");
        if (!File.Exists(main)) { Restore(); return 1; }
        // uiAccess apps have to be started through ShellExecute
        Process.Start(new ProcessStartInfo(main, string.Join(" ", args)) { UseShellExecute = true });
        return 0;
    }
}
