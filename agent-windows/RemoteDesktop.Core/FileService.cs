using System.Text.Json.Nodes;

namespace RemoteDesktop.Core;

// Read-only file browsing for the phone. With `root` set, everything is confined
// to that folder (used by tests); otherwise all drives are visible.
public sealed class FileService
{
    readonly string? _root;

    public FileService(string? root = null)
    {
        _root = root is null ? null : Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }

    public JsonArray Drives()
    {
        var arr = new JsonArray();
        if (_root is not null)
        {
            arr.Add(new JsonObject { ["n"] = $"Shared folder ({Path.GetFileName(_root)})", ["d"] = true, ["path"] = _root + Path.DirectorySeparatorChar });
            return arr;
        }
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady) continue;
                var letter = d.Name.TrimEnd('\\', '/');
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? DriveKind(d.DriveType) : d.VolumeLabel;
                arr.Add(new JsonObject { ["n"] = $"{label} ({letter})", ["d"] = true, ["path"] = d.RootDirectory.FullName, ["free"] = d.AvailableFreeSpace });
            }
            catch (IOException)
            {
                // drive went away
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return arr;
    }

    static string DriveKind(DriveType t) => t switch
    {
        DriveType.Removable => "USB drive",
        DriveType.Network => "Network drive",
        DriveType.CDRom => "CD/DVD",
        _ => "Local disk",
    };

    string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        if (_root is not null)
        {
            var trimmed = Path.TrimEndingDirectorySeparator(full);
            if (trimmed != _root && !trimmed.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new UnauthorizedAccessException("Outside the shared folder");
        }
        return full;
    }

    public JsonObject List(string path)
    {
        var full = Resolve(path);
        var dir = new DirectoryInfo(full);
        if (!dir.Exists) throw new DirectoryNotFoundException("Folder not found");
        var entries = new JsonArray();
        var options = new EnumerationOptions
        {
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.System | FileAttributes.Hidden,
            RecurseSubdirectories = false,
        };
        foreach (var info in dir.EnumerateFileSystemInfos("*", options))
        {
            try
            {
                var isDir = info is DirectoryInfo;
                entries.Add(new JsonObject
                {
                    ["n"] = info.Name,
                    ["d"] = isDir,
                    ["s"] = isDir ? 0 : ((FileInfo)info).Length,
                    ["m"] = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                });
            }
            catch (IOException)
            {
            }
        }
        string? parent = dir.Parent?.FullName;
        if (_root is not null && Path.TrimEndingDirectorySeparator(full) == _root) parent = null;
        return new JsonObject
        {
            ["path"] = dir.FullName,
            ["parent"] = parent,
            ["sep"] = Path.DirectorySeparatorChar.ToString(),
            ["entries"] = entries,
        };
    }

    // ---------- search ----------

    static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "AppData", "$Recycle.Bin", "System Volume Information",
        "node_modules", ".git", "Recovery", "PerfLogs", "$WinREAgent", "Config.Msi", "MSOCache", "Windows.old",
    };

    public sealed record Hit(string Name, string Path, bool IsDir, long Size, long Modified)
    {
        public JsonObject ToJson() => new() { ["n"] = Name, ["path"] = Path, ["d"] = IsDir, ["s"] = Size, ["m"] = Modified };
    }

    // Finds files and folders whose names contain every word of the query.
    // Searches `roots` in order (user folders first), reporting batches as it goes.
    public async Task SearchAsync(IReadOnlyList<string> roots, string query, int max, Func<List<Hit>, Task> onBatch, CancellationToken ct)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return;
        var searchRoots = _root is not null ? [_root] : roots;
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batch = new List<Hit>();
        var found = 0;
        var lastFlush = Environment.TickCount64;
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint };

        async Task Flush()
        {
            if (batch.Count == 0) return;
            var send = batch;
            batch = [];
            lastFlush = Environment.TickCount64;
            await onBatch(send);
        }

        foreach (var root in searchRoots)
        {
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            if (!Directory.Exists(full)) continue;
            var queue = new Queue<string>();
            queue.Enqueue(full);
            while (queue.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var dir = queue.Dequeue();
                if (!visited.Add(dir)) continue; // a user folder already searched from an earlier root
                IEnumerable<FileSystemInfo> items;
                try
                {
                    items = new DirectoryInfo(dir).EnumerateFileSystemInfos("*", options).ToList();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                    continue;
                }
                foreach (var item in items)
                {
                    var isDir = item is DirectoryInfo;
                    if (isDir && !SkipDirs.Contains(item.Name) && !item.Name.StartsWith('.')) queue.Enqueue(item.FullName);
                    if (!words.All(w => item.Name.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
                    long size = 0;
                    try
                    {
                        size = isDir ? 0 : ((FileInfo)item).Length;
                    }
                    catch (IOException)
                    {
                    }
                    batch.Add(new Hit(item.Name, item.FullName, isDir, size, new DateTimeOffset(item.LastWriteTimeUtc).ToUnixTimeMilliseconds()));
                    if (++found >= max)
                    {
                        await Flush();
                        return;
                    }
                }
                if (batch.Count >= 20 || (batch.Count > 0 && Environment.TickCount64 - lastFlush > 300)) await Flush();
            }
        }
        await Flush();
    }

    // ---------- upload (phone -> PC) ----------

    // Creates a new file in `folder` named like `name`, adding " (2)" etc. if it exists.
    public FileStream CreateUpload(string folder, string name, out string finalPath)
    {
        string target;
        if (_root is not null)
        {
            try
            {
                target = Resolve(folder);
            }
            catch (UnauthorizedAccessException)
            {
                target = _root;
            }
            if (!Directory.Exists(target)) target = _root;
        }
        else
        {
            target = Path.GetFullPath(folder);
        }
        Directory.CreateDirectory(target);
        var clean = string.Concat(Path.GetFileName(name).Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)).Trim();
        if (clean.Length == 0 || clean is "." or "..") clean = "upload";
        if (clean.Length > 150) clean = clean[^150..];
        var stem = Path.GetFileNameWithoutExtension(clean);
        var ext = Path.GetExtension(clean);
        for (int i = 1; ; i++)
        {
            finalPath = Path.Combine(target, i == 1 ? clean : $"{stem} ({i}){ext}");
            try
            {
                return new FileStream(finalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 256 * 1024, useAsync: true);
            }
            catch (IOException) when (File.Exists(finalPath) && i < 1000)
            {
                // name taken; try the next one
            }
        }
    }

    public FileStream OpenRead(string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found");
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024, useAsync: true);
    }
}
