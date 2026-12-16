using System.Runtime.InteropServices;

namespace PyCalcuraStudio;

/// Ends a smoke run with an exit code. Environment.Exit can deadlock on the WinUI thread while the dispatcher and
/// COM shut down; the result is written and the worker stopped beforehand, so the process ends at once.
internal static partial class SmokeExit
{
    [LibraryImport("kernel32.dll")]
    private static partial IntPtr GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool TerminateProcess(IntPtr process, uint exitCode);

    public static void Now(int code)
    {
        Console.Out.Flush();
        Console.Error.Flush();
        TerminateProcess(GetCurrentProcess(), (uint)code);
        Environment.Exit(code);
    }
}
