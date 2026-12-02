using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Reactor;
using Microsoft.UI.Reactor.Core;
using static Microsoft.UI.Reactor.Factories;
using ReactorWinFile;
using WinFile.Core;

// Reactor WinFile entry point. One binary, four modes:
//
//   winfile.exe                GUI (Microsoft.UI.Reactor over WinUI 3)
//   winfile.exe <verb> ...     Console mode, handled by WinFile.Core.WinFileCli
//   winfile.exe --self-test <result-file>
//                              Headless Core check used by CI on Windows
//   winfile.exe --gui-self-test <result-file>
//                              Starts the real GUI and passes only when the
//                              main window actually appears; CI runs this
//                              against the published binary so a build that
//                              cannot start can never ship green again.
//
// A directory path as the only argument opens the GUI at that directory,
// matching the enhanced WinFile command line.

// A GUI startup failure must never be silent: whatever escapes the app host
// is written next to the exe before the process goes down.
AppDomain.CurrentDomain.UnhandledException += (_, e) =>
{
    if (e.ExceptionObject is Exception ex) StartupLog.Write(ex);
};

Trace.Write("entry, args: " + string.Join(' ', args));

if (args.Length > 0 && args[0] == "--self-test")
{
    return SelfTest.Run(args.Length > 1 ? args[1] : "self-test-result.txt");
}

if (args.Length > 0 && args[0] == "--gui-self-test")
{
    return GuiSelfTest.Run(
        args.Length > 1 ? args[1] : "gui-self-test-result.txt",
        minimal: args.Length > 2 && args[2] == "--minimal");
}

if (args.Length > 0 && WinFileCli.IsCliCommand(args[0]))
{
    return WinFileCli.Run(args, Console.Out, Console.Error);
}

var startDirectory = args.Length > 0 && Directory.Exists(args[0])
    ? Path.GetFullPath(args[0])
    : null;

WinFileApp.StartDirectory = startDirectory;
try
{
    Trace.Write("GUI: calling ReactorApp.Run");
    Microsoft.UI.Reactor.ReactorApp.Run<WinFileApp>("Windows File Manager", width: 1180, height: 760);
    Trace.Write("GUI: ReactorApp.Run returned");
    return 0;
}
catch (Exception ex)
{
    StartupLog.Write(ex);
    return 1;
}

/// <summary>
/// Startup tracing for diagnosing launch failures: one line per milestone,
/// appended to winfile-trace.txt next to the exe. Deliberately unconditional
/// (GUI-subsystem binaries have no console) and silent on IO errors.
/// </summary>
static class Trace
{
    public static void Write(string message)
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? Path.GetTempPath();
            File.AppendAllText(Path.Combine(dir, "winfile-trace.txt"),
                $"{DateTime.Now:HH:mm:ss.fff} {message}\r\n");
        }
        catch { }
    }
}

/// <summary>Appends startup failures to winfile-startup-error.txt beside the exe, so a machine where the app will not start can say why.</summary>
static class StartupLog
{
    public static void Write(Exception ex)
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? Path.GetTempPath();
            File.AppendAllText(Path.Combine(dir, "winfile-startup-error.txt"),
                $"--- {DateTime.Now:O} ---\r\n{ex}\r\n");
        }
        catch { }
    }
}

/// <summary>
/// Starts the real GUI under a watchdog: the test passes when this process
/// owns a visible top-level window with the app's title, and fails on a
/// startup exception, on the app exiting before any window appears, or on a
/// 60-second timeout. This is the check whose absence let a non-starting
/// build ship: the Core self-test returns long before the GUI is touched.
/// </summary>
/// <summary>Smallest possible Reactor component, for bisecting startup failures: if this opens a window and WinFileApp does not, the fault is in the app's element tree, not the hosting.</summary>
sealed class MinimalApp : Component
{
    public override Element Render()
    {
        Trace.Write("MinimalApp Render");
        return TextBlock("minimal");
    }
}

static class GuiSelfTest
{
    public static int Run(string resultPath, bool minimal = false)
    {
        // Marker first: if this line never reaches the file, the process died
        // before managed code ran (extraction or native activation failure),
        // which reads very differently from a managed startup exception.
        WriteResult(resultPath, "GUI-SELF-TEST STARTED");
        var lastSeen = "none";
        var windowSeen = new ManualResetEventSlim();
        var watchdog = new Thread(() =>
        {
            var deadline = DateTime.UtcNow.AddSeconds(60);
            while (DateTime.UtcNow < deadline)
            {
                lastSeen = WindowProbe.DescribeOwnWindows();
                if (WindowProbe.TryFindAppWindow(out var hwnd))
                {
                    // Record the pass and close the window; ReactorApp.Run
                    // then returns on the main thread, which confirms the
                    // pass below. (An earlier version of this test wrote
                    // PASS here, slept, and let the main thread overwrite
                    // it with FAIL when Run returned — the harness failed
                    // a working app.)
                    WriteResult(resultPath, "GUI-SELF-TEST PASS");
                    windowSeen.Set();
                    WindowProbe.CloseWindow(hwnd);
                    Thread.Sleep(TimeSpan.FromSeconds(15));
                    // Backstop only: do not let a slow shutdown hang the caller.
                    Environment.Exit(0);
                }
                Thread.Sleep(250);
            }
            WriteResult(resultPath, "GUI-SELF-TEST FAIL: no window appeared within 60 seconds");
            Environment.Exit(2);
        })
        { IsBackground = true };
        watchdog.Start();
        try
        {
            Trace.Write($"GUI-SELF-TEST: calling ReactorApp.Run (minimal: {minimal})");
            if (minimal)
                Microsoft.UI.Reactor.ReactorApp.Run<MinimalApp>("Windows File Manager", width: 1180, height: 760);
            else
                Microsoft.UI.Reactor.ReactorApp.Run<WinFileApp>("Windows File Manager", width: 1180, height: 760);
            Trace.Write("GUI-SELF-TEST: ReactorApp.Run returned");
        }
        catch (Exception ex)
        {
            if (windowSeen.IsSet) return 0;
            WriteResult(resultPath, "GUI-SELF-TEST FAIL: " + ex.GetType().FullName + ": " + ex.Message);
            StartupLog.Write(ex);
            return 1;
        }
        // Run returning is the expected path once the watchdog has seen and
        // closed the window; it is a failure only when no window was seen.
        if (windowSeen.IsSet) return 0;
        WriteResult(resultPath, "GUI-SELF-TEST FAIL: the app exited before a window appeared; own visible windows seen: " + lastSeen);
        return 1;
    }

    private static void WriteResult(string path, string text)
    {
        try { File.WriteAllText(path, text); } catch { }
    }
}

/// <summary>Finds this process's visible main window by title, through user32.</summary>
static class WindowProbe
{
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hwnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    private const uint WmClose = 0x0010;

    public static bool TryFindAppWindow(out IntPtr found)
    {
        var result = IntPtr.Zero;
        var pid = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != pid) return true;
            var title = new StringBuilder(256);
            if (GetWindowText(hwnd, title, title.Capacity) == 0) return true;
            if (!title.ToString().Contains("Windows File Manager")) return true;
            result = hwnd;
            return false;
        }, IntPtr.Zero);
        found = result;
        return result != IntPtr.Zero;
    }

    public static void CloseWindow(IntPtr hwnd) => PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);

    /// <summary>Lists every visible top-level window this process owns, with titles, for the self-test's failure line.</summary>
    public static string DescribeOwnWindows()
    {
        var parts = new List<string>();
        var pid = (uint)Environment.ProcessId;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindowThreadProcessId(hwnd, out var owner) == 0 || owner != pid) return true;
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            parts.Add($"hwnd={hwnd} title='{title}'");
            return true;
        }, IntPtr.Zero);
        return parts.Count == 0 ? "none" : string.Join("; ", parts);
    }
}

/// <summary>Runs a scripted pass over Core against a temp tree so CI can prove the shipped logic works on Windows.</summary>
static class SelfTest
{
    public static int Run(string resultPath)
    {
        var lines = new List<string>();
        var root = Path.Combine(Path.GetTempPath(), "reactor-winfile-selftest", Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(root);
            var ops = new FileOperations();
            var file = ops.CreateFile(root, "hello.txt");
            File.WriteAllText(file, "self test");
            var dest = ops.CreateDirectory(root, "dest");
            var copy = ops.Copy([file], dest);
            lines.Add($"copy failures: {copy.Failures.Count}");
            var found = new SearchService().Search(new SearchCriteria(root, "hello.txt"));
            lines.Add($"search results: {found.Count}");
            var renamed = ops.Rename(file, "renamed.txt");
            lines.Add($"renamed exists: {File.Exists(renamed)}");
            var pass = copy.Failures.Count == 0 && found.Count == 2 && File.Exists(renamed);
            lines.Add(pass ? "SELF-TEST PASS" : "SELF-TEST FAIL");
            File.WriteAllLines(resultPath, lines);
            return pass ? 0 : 1;
        }
        catch (Exception ex)
        {
            try { File.WriteAllText(resultPath, "SELF-TEST FAIL: " + ex.Message); } catch { }
            return 1;
        }
        finally
        {
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
