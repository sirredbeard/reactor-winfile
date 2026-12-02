using System.IO.Enumeration;

namespace WinFile.Core;

/// <summary>Reads directories, drives, and directory trees. The managed equivalent of wfdir.c, wfdrives.c, and wftree.c.</summary>
public sealed class DirectoryScanner
{
    /// <summary>
    /// Enumerates one directory straight from the file system's find data.
    /// Sizes, times, and attributes arrive with the enumeration, so listing a
    /// large directory costs no per-file stat call: the difference between
    /// FileInfo-per-file and this path is the difference between two system
    /// calls per entry and one pass over the directory.
    /// </summary>
    internal static IEnumerable<FileEntry> EnumerateEntries(string path)
    {
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = 0,
        };
        return new FileSystemEnumerable<FileEntry>(
            Path.GetFullPath(Formatting.StripLongPathPrefix(path)),
            static (ref FileSystemEntry entry) => FileEntry.FromEntry(entry),
            options);
    }

    /// <summary>Lists one directory, filtered and sorted per the current settings.</summary>
    public IReadOnlyList<FileEntry> ListDirectory(string path, WinFileSettings settings)
    {
        if (!Directory.Exists(Formatting.StripLongPathPrefix(path)))
            throw new DirectoryNotFoundException($"Directory not found: {path}");
        return EntrySorter.Sort(FileTypeFilter.Apply(EnumerateEntries(path), settings), settings.Sort);
    }

    /// <summary>Lists one directory with no filtering, for callers that filter themselves.</summary>
    public IReadOnlyList<FileEntry> ListDirectoryRaw(string path)
    {
        if (!Directory.Exists(Formatting.StripLongPathPrefix(path)))
            throw new DirectoryNotFoundException($"Directory not found: {path}");
        return EnumerateEntries(path).ToList();
    }

    public IReadOnlyList<DriveEntry> GetDrives() =>
        DriveInfo.GetDrives().Select(TryFromDrive).OfType<DriveEntry>().ToList();

    // Some mounts error when probed (stale network mounts, restricted system mounts). The drive bar skips those.
    private static DriveEntry? TryFromDrive(DriveInfo drive)
    {
        try { return DriveEntry.FromDriveInfo(drive); }
        catch { return null; }
    }

    public DriveEntry? GetDriveForPath(string path)
    {
        // Probe the one drive the path lives on. Enumerating every drive here
        // made each refresh pay for every stale network mount on the machine.
        var root = Path.GetPathRoot(Path.GetFullPath(Formatting.StripLongPathPrefix(path)));
        if (root is null) return null;
        return TryFromDrive(new DriveInfo(root));
    }

    /// <summary>Subdirectories of one path, natural sorted. Used by the tree pane.</summary>
    public IReadOnlyList<string> GetSubdirectories(string path)
    {
        try
        {
            var dirs = new DirectoryInfo(Formatting.StripLongPathPrefix(path))
                .EnumerateDirectories()
                .Where(d => (d.Attributes & FileAttributes.System) == 0 || (d.Attributes & FileAttributes.Hidden) == 0)
                .Select(d => d.FullName)
                .ToList();
            dirs.Sort((a, b) => NaturalStringComparer.Instance.Compare(Path.GetFileName(a), Path.GetFileName(b)));
            return dirs;
        }
        catch (UnauthorizedAccessException)
        {
            return [];
        }
    }

    public bool HasSubdirectories(string path)
    {
        try
        {
            return new DirectoryInfo(Formatting.StripLongPathPrefix(path)).EnumerateDirectories().Any();
        }
        catch
        {
            return false;
        }
    }

    public long GetDirectorySize(string path) => MeasureTree(path).Bytes;

    /// <summary>
    /// Counts the files under a path and sums their sizes in one walk over the
    /// find-data enumeration. Directory links are not followed: a junction that
    /// points at an ancestor (the Application Data junction in every Windows
    /// profile) would otherwise loop the walk until the path gives out.
    /// Directories that cannot be read are skipped, so a partial total comes
    /// back instead of an exception. A file path measures as itself.
    /// </summary>
    internal static (int Files, long Bytes) MeasureTree(string path)
    {
        var clean = Formatting.StripLongPathPrefix(path);
        if (File.Exists(clean))
        {
            try { return (1, new FileInfo(clean).Length); }
            catch { return (0, 0); }
        }
        if (!Directory.Exists(clean)) return (0, 0);
        var files = 0;
        long bytes = 0;
        var pending = new Stack<string>();
        pending.Push(clean);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var entry in EnumerateEntries(current))
                {
                    if (entry.IsDirectory)
                    {
                        if (!entry.IsReparsePoint) pending.Push(entry.FullPath);
                    }
                    else
                    {
                        files++;
                        bytes += entry.Size;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A directory that vanishes or refuses mid-walk costs its
                // subtree, not the whole measurement.
            }
        }
        return (files, bytes);
    }
}

/// <summary>
/// Coalesces a burst of signals into one callback, raised after the burst
/// settles. The clock is a TimeProvider so tests drive the timing with a
/// fake clock instead of sleeping: the debounce boundary is exact, not a
/// race against a loaded machine.
/// </summary>
internal sealed class ChangeDebouncer : IDisposable
{
    private readonly ITimer _timer;
    private readonly TimeSpan _interval;

    public ChangeDebouncer(TimeSpan interval, Action onSettled, TimeProvider? timeProvider = null)
    {
        _interval = interval;
        _timer = (timeProvider ?? TimeProvider.System).CreateTimer(
            _ => onSettled(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    /// <summary>Starts (or restarts) the settle countdown.</summary>
    public void Signal() => _timer.Change(_interval, Timeout.InfiniteTimeSpan);

    public void Dispose() => _timer.Dispose();
}

/// <summary>
/// Watches one directory and signals when the pane should refresh. The managed
/// wfchgnot.c. With a debounce interval (the original's ChangeNotifyTime), a
/// burst of changes raises Changed once, after the burst settles, instead of
/// once per file: a 1,000-file copy is one refresh, not a thousand.
/// </summary>
public sealed class DirectoryWatcher : IDisposable
{
    private readonly FileSystemWatcher _watcher;
    private readonly ChangeDebouncer? _debouncer;

    public DirectoryWatcher(string path, TimeSpan debounce = default)
    {
        _watcher = new FileSystemWatcher(Formatting.StripLongPathPrefix(path))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
            EnableRaisingEvents = true,
        };
        if (debounce > TimeSpan.Zero)
        {
            _debouncer = new ChangeDebouncer(debounce, () => Changed?.Invoke(this, EventArgs.Empty));
            _watcher.Created += OnRawChange;
            _watcher.Deleted += OnRawChange;
            _watcher.Renamed += OnRawChange;
            _watcher.Changed += OnRawChange;
        }
        else
        {
            _watcher.Created += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _watcher.Deleted += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _watcher.Renamed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
            _watcher.Changed += (_, _) => Changed?.Invoke(this, EventArgs.Empty);
        }
        // An internal buffer overflow stops the watcher from reporting. Treat
        // it as a change so the pane refreshes once instead of going stale.
        _watcher.Error += OnWatcherError;
    }

    private void OnRawChange(object sender, FileSystemEventArgs e) => _debouncer?.Signal();

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        if (_debouncer is not null) _debouncer.Signal();
        else Changed?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? Changed;

    public void Dispose()
    {
        _debouncer?.Dispose();
        _watcher.Dispose();
    }
}
