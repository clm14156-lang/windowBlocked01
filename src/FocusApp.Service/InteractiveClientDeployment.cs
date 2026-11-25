using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace FocusApp.Service;

internal static class InteractiveClientDeployment
{
    internal const string Command = "--interactive-client-deployment";

    internal static int Run(string[] arguments)
    {
        if (arguments is not [_, _, _, _] || arguments.Any(value => value.Contains('"') || value.EndsWith('\\')))
            return 51;

        try
        {
            var shellWindow = GetShellWindow();
            if (shellWindow == 0) return 50;
            _ = GetWindowThreadProcessId(shellWindow, out var shellId);
            using var shell = Process.GetProcessById((int)shellId);
            using var current = Process.GetCurrentProcess();
            if (shell.SessionId == 0 || shell.SessionId != current.SessionId ||
                !string.Equals(shell.MainModule?.FileName, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
                    StringComparison.OrdinalIgnoreCase))
                return 50;
            if (!OpenProcessToken(shell.SafeHandle, 0x000A, out var token)) throw new Win32Exception();
            using (token)
            using (var identity = new WindowsIdentity(token.DangerousGetHandle()))
            {
                if (identity.IsSystem) return 50;
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
                    return RunRestricted(token, arguments);
                if (!DuplicateTokenEx(token, 0x02000000, 0, 2, 1, out var primary)) throw new Win32Exception();
                using (primary) return StartWorker(primary, arguments);
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or ArgumentException or Win32Exception)
        {
            Console.Error.WriteLine(exception.Message);
            return 50;
        }
    }

    private static int RunRestricted(SafeAccessTokenHandle token, string[] arguments)
    {
        const uint normalUser = 0x20000;
        if (!SaferCreateLevel(2, normalUser, 1, out var level, 0)) throw new Win32Exception();
        try
        {
            if (!SaferComputeTokenFromLevel(level, token, out var restricted, 0, 0)) throw new Win32Exception();
            using (restricted)
            using (var identity = new WindowsIdentity(restricted.DangerousGetHandle()))
            {
                if (new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) return 50;
                return StartWorker(restricted, arguments);
            }
        }
        finally { _ = SaferCloseLevel(level); }
    }

    private static int StartWorker(SafeAccessTokenHandle token, string[] arguments)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot find the protected deployment worker.");
        var command = new StringBuilder($"\"{executable}\" {UserClientDeployment.Command} " +
            string.Join(" ", arguments.Select(value => $"\"{value}\"")));
        var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        if (!CreateEnvironmentBlock(out var environment, token, false)) throw new Win32Exception();
        try
        {
            const uint flags = 0x08000400; // CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT
            if (!CreateProcessWithToken(token, 1, executable, command, flags, environment, Environment.SystemDirectory, ref startup, out var child))
                throw new Win32Exception();
            using var process = new SafeProcessHandle(child.Process, ownsHandle: true);
            using var thread = new SafeWaitHandle(child.Thread, ownsHandle: true);
            if (WaitForSingleObject(process, uint.MaxValue) != 0 || !GetExitCodeProcess(process, out var result)) throw new Win32Exception();
            return (int)result;
        }
        finally { _ = DestroyEnvironmentBlock(environment); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string? Reserved, Desktop, Title;
        internal int X, Y, Width, Height, Columns, Rows, Fill, Flags;
        internal short Show, ReservedSize;
        internal nint ReservedPointer, StandardInput, StandardOutput, StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal nint Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint rights, out SafeAccessTokenHandle token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool DuplicateTokenEx(SafeAccessTokenHandle token, uint rights, nint attributes, int level, int type, out SafeAccessTokenHandle primary);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SaferCreateLevel(uint scope, uint level, uint flags, out nint handle, nint reserved);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool SaferComputeTokenFromLevel(nint level, SafeAccessTokenHandle token,
        out SafeAccessTokenHandle restrictedToken, uint flags, nint reserved);
    [DllImport("advapi32.dll")] private static extern bool SaferCloseLevel(nint level);
    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithTokenW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessWithToken(SafeAccessTokenHandle token, uint logonFlags, string application, StringBuilder command,
        uint flags, nint environment, string currentDirectory, ref StartupInfo startup, out ProcessInformation process);
    [DllImport("userenv.dll", SetLastError = true)] private static extern bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")] private static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint result);
}
