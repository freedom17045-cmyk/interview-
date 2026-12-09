using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace DevAssist.Native;

public partial class App : System.Windows.Application
{
    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DevAssist",
        "startup.log");


    // ---- Hide the terminal the app was launched from (dotnet run / PowerShell / cmd) ----
    // Only terminals that are an ancestor of this process are touched, so double-clicking the exe
    // (no terminal) does nothing. The windows are shown again when DevAssist exits or crashes.
    private static readonly List<IntPtr> HiddenTerminals = new();
    private static bool _restoreHooksRegistered;
    private static readonly HashSet<string> TerminalNames = new(StringComparer.OrdinalIgnoreCase)
        { "WindowsTerminal", "wt", "powershell", "pwsh", "cmd", "conhost", "OpenConsole" };

    private const int SW_HIDE = 0;
    private const int SW_SHOWNA = 8;
    private const int ATTACH_PARENT_PROCESS = -1;

    [DllImport("kernel32.dll")] private static extern bool AttachConsole(int processId);
    [DllImport("kernel32.dll")] private static extern bool FreeConsole();
    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    private static int GetParentProcessId(int pid)
    {
        using var process = Process.GetProcessById(pid);
        var info = new ProcessBasicInformation();
        return NtQueryInformationProcess(process.Handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
            ? (int)info.InheritedFromUniqueProcessId
            : 0;
    }

    private static void HideWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd) || HiddenTerminals.Contains(hwnd)) return;
        if (ShowWindow(hwnd, SW_HIDE) || !IsWindowVisible(hwnd))
            HiddenTerminals.Add(hwnd);
    }

    private static void HideLaunchingTerminal()
    {
        // Classic console window (cmd / old PowerShell window).
        try
        {
            if (AttachConsole(ATTACH_PARENT_PROCESS))
            {
                HideWindow(GetConsoleWindow());
                FreeConsole();
            }
        }
        catch { }

        // Windows Terminal and other hosts: look through the parent chain (dotnet -> powershell -> terminal).
        var pid = Environment.ProcessId;
        for (var depth = 0; depth < 8; depth++)
        {
            try
            {
                pid = GetParentProcessId(pid);
                if (pid <= 0) break;
                using var parent = Process.GetProcessById(pid);
                if (TerminalNames.Contains(parent.ProcessName))
                    HideWindow(parent.MainWindowHandle);
            }
            catch { break; }
        }

        if (HiddenTerminals.Count > 0 && !_restoreHooksRegistered)
        {
            _restoreHooksRegistered = true;
            AppDomain.CurrentDomain.ProcessExit += (_, _) => RestoreTerminals();
            AppDomain.CurrentDomain.UnhandledException += (_, _) => RestoreTerminals();
        }
    }

    private static void RestoreTerminals()
    {
        foreach (var hwnd in HiddenTerminals)
            try { ShowWindow(hwnd, SW_SHOWNA); } catch { }
        HiddenTerminals.Clear();
    }

    private void Application_Startup(object sender, StartupEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"\\n[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Starting DevAssist...\\n");

            var window = new MainWindow();
            MainWindow = window;
            // The old control panel is never shown any more: only the toolbar opens.
            window.StartToolbarOnly();

            File.AppendAllText(LogPath, "Toolbar started.\\n");
        }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"STARTUP ERROR: {ex}\\n");
            }
            catch { }

            System.Windows.MessageBox.Show(
                "DevAssist could not open. Details:\\n\\n" + ex.Message +
                "\\n\\nA diagnostic log was saved to:\\n" + LogPath,
                "DevAssist startup error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            Shutdown(-1);
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        HideLaunchingTerminal();

        DispatcherUnhandledException += (_, args) =>
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, $"UNHANDLED UI ERROR: {args.Exception}\\n");
            }
            catch { }

            System.Windows.MessageBox.Show(
                "DevAssist encountered an error:\\n\\n" + args.Exception.Message,
                "DevAssist error",
                MessageBoxButton.OK,
                MessageBoxImage.Error);

            args.Handled = true;
        };

        base.OnStartup(e);

        // Some launchers (especially Windows Terminal and dotnet run) create their
        // visible terminal window slightly after the WPF process starts. Retry briefly
        // so its taskbar button is removed once the native window handle is available.
        var retryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        var attempts = 0;
        retryTimer.Tick += (_, _) =>
        {
            HideLaunchingTerminal();
            attempts++;
            if (attempts >= 12)
                retryTimer.Stop();
        };
        retryTimer.Start();
    }
}
