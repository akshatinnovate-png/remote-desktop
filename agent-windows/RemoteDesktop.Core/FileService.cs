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

    public FileStream OpenRead(string path)
    {
        var full = Resolve(path);
        if (!File.Exists(full)) throw new FileNotFoundException("File not found");
        return new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 256 * 1024, useAsync: true);
    }
}
