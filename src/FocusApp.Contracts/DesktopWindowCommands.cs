using System.Runtime.InteropServices;

namespace FocusApp.Contracts;

public static class DesktopWindowCommands
{
    public const string AgentMutexName = @"Local\FocusApp.Agent";
    private const string WindowProperty = "FocusTime.Desktop.MainWindow";
    private const string AgentProperty = "FocusTime.Agent.TrayWindow";
    public static int Message { get; } = RegisterWindowMessage("FocusTime.Desktop.Command");
    public const int Activate = 1;
    public const int Exit = 2;

    public static bool Register(nint window) => Message != 0 && SetProp(window, WindowProperty, 1);
    public static void Unregister(nint window) => RemoveProp(window, WindowProperty);
    public static bool RegisterAgent(nint window) => SetProp(window, AgentProperty, 1);
    public static void UnregisterAgent(nint window) => RemoveProp(window, AgentProperty);
    public static void SetAgentExiting(nint window, bool exiting) => SetProp(window, AgentProperty, exiting ? 2 : 1);
    public static bool IsAgentExiting()
    {
        var exiting = false;
        EnumWindows((window, _) => { exiting |= GetProp(window, AgentProperty) == 2; return !exiting; }, 0);
        return exiting;
    }

    public static bool TryRequestAgentExit(int processId) => RequestExit(FindWindow(processId, AgentProperty));

    public static bool Post(int processId, int command)
    {
        var window = FindMainWindow(processId);
        if (window == 0) return false;
        if (command == Activate) AllowSetForegroundWindow((uint)processId);
        return PostMessage(window, Message, command, 0);
    }

    public static bool TryRequestExit(int processId)
    {
        return RequestExit(FindMainWindow(processId));
    }

    private static bool RequestExit(nint window)
    {
        // The receiver acknowledges the request before running its asynchronous save and close.
        return window != 0 && SendMessageTimeout(window, Message, Exit, 0, 3, 1000, out var response) != 0 && response == 1;
    }

    private static nint FindMainWindow(int processId)
        => FindWindow(processId, WindowProperty);

    private static nint FindWindow(int processId, string property)
    {
        if (Message == 0) return 0;
        nint mainWindow = 0;
        // Hidden windows have no Process.MainWindowHandle. Match the window explicitly,
        // so a floating focus window, dialog or other window in the process is never selected.
        EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var owner);
            if (owner != (uint)processId || GetProp(window, property) == 0) return true;
            mainWindow = window;
            return false;
        }, 0);

        return mainWindow;
    }

    private delegate bool EnumWindowsProc(nint window, nint parameter);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int RegisterWindowMessage(string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetProp(nint window, string name, nint value);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint GetProp(nint window, string name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint RemoveProp(nint window, string name);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool PostMessage(nint window, int message, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint window, int message, nint wParam, nint lParam, uint flags, uint timeout, out nint response);
}
