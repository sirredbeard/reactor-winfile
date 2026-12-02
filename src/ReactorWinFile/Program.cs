using ReactorWinFile;
using WinFile.Core;

// Reactor WinFile entry point. One binary, three modes:
//
//   winfile.exe                GUI (Microsoft.UI.Reactor over WinUI 3)
//   winfile.exe <verb> ...     Console mode, handled by WinFile.Core.WinFileCli
//   winfile.exe --self-test <result-file>
//                              Headless Core check used by CI on Windows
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
        var line = $"{DateTime.Now:HH:mm:ss.fff} {message}\r\n";
        // Two locations: next to the exe, and %TEMP% — the temp copy always
        // lands somewhere findable even when the exe was launched from an
        // unexpected place (for example straight out of a zip).
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? Path.GetTempPath();
            File.AppendAllText(Path.Combine(dir, "winfile-trace.txt"), line);
        }
        catch { }
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "winfile-trace.txt"), line);
        }
        catch { }
    }
}

/// <summary>Appends startup failures to winfile-startup-error.txt beside the exe, so a machine where the app will not start can say why.</summary>
static class StartupLog
{
    public static void Write(Exception ex)
    {
        var text = $"--- {DateTime.Now:O} ---\r\n{ex}\r\n";
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath) ?? Path.GetTempPath();
            File.AppendAllText(Path.Combine(dir, "winfile-startup-error.txt"), text);
        }
        catch { }
        try
        {
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "winfile-startup-error.txt"), text);
        }
        catch { }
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
            var copy = ops.Copy(new[] { file }, dest);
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
