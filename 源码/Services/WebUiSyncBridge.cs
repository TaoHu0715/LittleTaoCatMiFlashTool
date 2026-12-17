using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;

namespace RomExtractor.Services;

/// <summary>
/// Synchronous compatibility surface used by KernelSU/APatch module WebUIs.
/// The device still serves the module's actual webroot; these methods proxy
/// the manager APIs back to the selected device over ADB/root.
/// </summary>
[ComVisible(true)]
[ClassInterface(ClassInterfaceType.AutoDual)]
public sealed class WebUiSyncBridge : IDisposable
{
    private sealed class StreamState(string path, long offset = 0)
    {
        public string Path { get; } = path;
        public long Offset { get; set; } = offset;
    }

    private readonly string _adb;
    private readonly string _serial;
    private readonly string? _moduleDirectory;
    private readonly Func<string, string>? _testCommand;
    private readonly ConcurrentDictionary<string, StreamState> _input = new();
    private readonly ConcurrentDictionary<string, StreamState> _output = new();
    private readonly ConcurrentDictionary<string, StreamState> _random = new();
    private readonly ConcurrentDictionary<string, (string Path, string Name, string MimeType)> _downloads = new();
    private readonly string _downloadDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads", "Little TaoCat Mi Flash Tool", "WebUI");
    private readonly string _downloadTempDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Little TaoCat Mi Flash Tool", "WebUI", "Downloads");
    private int _disposed;

    public WebUiSyncBridge(string adb, string serial, string? moduleDirectory)
        : this(adb, serial, moduleDirectory, null)
    {
    }

    internal WebUiSyncBridge(string adb, string serial, string? moduleDirectory, Func<string, string>? testCommand)
    {
        _adb = adb;
        _serial = serial;
        _moduleDirectory = moduleDirectory;
        _testCommand = testCommand;
    }

    /// <summary>Matches the native manager's synchronous ksu.exec(cmd) result.</summary>
    public string ExecSync(string command) => Run(command);

    /// <summary>Return the current module metadata in the JSON-string format expected by the KernelSU SDK.</summary>
    public string ModuleInfoSync()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var flags = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(_moduleDirectory))
        {
            var moduleDirectory = _moduleDirectory.TrimEnd('/');
            var text = Run("cat " + Quote(moduleDirectory + "/module.prop") +
                " 2>/dev/null; for f in disable update remove service.sh action.sh webroot/index.html; do " +
                "if test -e " + Quote(moduleDirectory + "/") + "\"$f\"; then printf '\\n__TC_FLAG_%s=1' \"$f\"; fi; done");
            foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line.StartsWith("__TC_FLAG_", StringComparison.Ordinal))
                {
                    flags.Add(line["__TC_FLAG_".Length..].Split('=', 2)[0]);
                    continue;
                }
                var separator = line.IndexOf('=');
                if (separator > 0)
                    values[line[..separator].Trim()] = line[(separator + 1)..].Trim();
            }
            values.TryAdd("id", _moduleDirectory[( _moduleDirectory.LastIndexOf('/') + 1)..]);
            values["moduleDir"] = _moduleDirectory;
        }
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in values)
            result[key] = key.Equals("versionCode", StringComparison.OrdinalIgnoreCase) &&
                          long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
                ? code
                : value;
        result["moduleDir"] = _moduleDirectory ?? "";
        result["enabled"] = !flags.Contains("disable");
        result["update"] = flags.Contains("update");
        result["remove"] = flags.Contains("remove");
        result["hasWebUi"] = flags.Contains("webroot/index.html");
        result["hasAction"] = flags.Contains("action.sh");
        return JsonSerializer.Serialize(result);
    }

    /// <summary>KernelSU's legacy and pm().listPackages() APIs return JSON text synchronously.</summary>
    public string ListPackagesSync(string type)
    {
        var selector = type?.ToLowerInvariant() switch
        {
            "system" => " -s",
            "user" => " -3",
            _ => ""
        };
        var output = Run("pm list packages" + selector + " 2>/dev/null");
        var packages = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("package:", StringComparison.Ordinal))
            .Select(line => line["package:".Length..].Trim())
            .Where(line => line.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(line => line, StringComparer.Ordinal)
            .ToArray();
        return JsonSerializer.Serialize(packages);
    }

    /// <summary>Return a best-effort subset of the native package metadata for requested package names.</summary>
    public string GetPackagesInfoSync(string packagesJson)
    {
        string[] packages;
        try { packages = JsonSerializer.Deserialize<string[]>(packagesJson) ?? []; }
        catch { return "[]"; }

        var result = new List<Dictionary<string, object?>>();
        foreach (var package in packages.Take(100))
        {
            if (string.IsNullOrWhiteSpace(package) ||
                !Regex.IsMatch(package, @"\A[A-Za-z0-9_][A-Za-z0-9_.]*\z"))
            {
                result.Add(new() { ["packageName"] = package ?? "", ["error"] = "Invalid package name" });
                continue;
            }

            var dump = Run("dumpsys package " + Quote(package) + " 2>/dev/null");
            if (string.IsNullOrWhiteSpace(dump) || !dump.Contains("Package [", StringComparison.Ordinal))
            {
                result.Add(new() { ["packageName"] = package, ["error"] = "Package not found or inaccessible" });
                continue;
            }

            var versionName = Regex.Match(dump, @"\bversionName=([^\s]+)").Groups[1].Value;
            var versionCodeText = Regex.Match(dump, @"\bversionCode=(\d+)").Groups[1].Value;
            var uidText = Regex.Match(dump, @"\b(?:userId|appId)=(\d+)").Groups[1].Value;
            var system = Regex.IsMatch(dump, @"(?:pkg)?flags=\[[^\]]*\bSYSTEM\b");
            var uid = int.TryParse(uidText, out var parsedUid) ? parsedUid : (int?)null;
            var info = new Dictionary<string, object?>
            {
                ["packageName"] = package,
                ["versionName"] = versionName,
                ["versionCode"] = long.TryParse(versionCodeText, out var code) ? code : 0,
                // Android's shell package manager does not expose localized app labels
                // in a stable machine-readable format; keep the package ID as a useful fallback.
                ["appLabel"] = package,
                ["isSystem"] = system,
                ["uid"] = uid,
                ["userId"] = uid.HasValue ? uid.Value / 100000 : null
            };
            result.Add(info);
        }
        return JsonSerializer.Serialize(result);
    }

    /// <summary>Save a small WebUI download to a predictable folder on this computer.</summary>
    public void SaveDownload(string base64, string? fileName)
    {
        var path = CreateDownloadPath(fileName);
        var bytes = Convert.FromBase64String(base64);
        File.WriteAllBytes(path, bytes);
    }

    public string StartChunkedDownload(string? fileName, string? mimeType)
    {
        Directory.CreateDirectory(_downloadTempDirectory);
        var name = SanitizeFileName(fileName);
        var path = Path.Combine(_downloadTempDirectory, Guid.NewGuid().ToString("N") + ".part");
        using (File.Create(path)) { }
        var id = Guid.NewGuid().ToString("N");
        _downloads[id] = (path, name, string.IsNullOrWhiteSpace(mimeType) ? "application/octet-stream" : mimeType);
        return "https://blob-download.kernelsu.internal/" + id + "/" + Uri.EscapeDataString(name);
    }

    public bool WriteDownloadChunk(string id, string base64Chunk)
    {
        if (!_downloads.TryGetValue(id, out var download)) return false;
        try
        {
            var bytes = Convert.FromBase64String(base64Chunk);
            using var stream = new FileStream(download.Path, FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(bytes);
            return true;
        }
        catch { return false; }
    }

    public bool CompleteChunkedDownload(string id) => _downloads.ContainsKey(id);

    public void CancelChunkedDownload(string id)
    {
        if (!_downloads.TryRemove(id, out var download)) return;
        try { File.Delete(download.Path); } catch { }
    }

    public string OpenExternal(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "https")) return "";
        return parsed.AbsoluteUri;
    }

    public string? GetChunkedDownloadPath(string id) =>
        _downloads.TryGetValue(id, out var download) && File.Exists(download.Path) ? download.Path : null;

    public string? GetChunkedDownloadMimeType(string id) =>
        _downloads.TryGetValue(id, out var download) ? download.MimeType : null;

    public string? GetSuggestedDownloadPath(string id) =>
        _downloads.TryGetValue(id, out var download) ? UniqueDownloadPath(download.Name) : null;

    public string CreateExternalDownloadPath(string? fileName) => CreateDownloadPath(fileName);

    public void FinishChunkedDownload(string id, bool keepCompletedFile)
    {
        if (!_downloads.TryRemove(id, out var download)) return;
        if (!keepCompletedFile)
        {
            try { File.Delete(download.Path); } catch { }
        }
    }

    public bool TryGetDownloadForUrl(string url, out string id, out string path, out string fileName)
    {
        id = path = fileName = "";
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            !uri.Host.Equals("blob-download.kernelsu.internal", StringComparison.OrdinalIgnoreCase))
            return false;
        var candidate = uri.AbsolutePath.Trim('/').Split('/')[0];
        if (!_downloads.TryGetValue(candidate, out var download) || !File.Exists(download.Path)) return false;
        id = candidate;
        path = download.Path;
        fileName = download.Name;
        return true;
    }

    private string CreateDownloadPath(string? fileName)
    {
        Directory.CreateDirectory(_downloadDirectory);
        return UniqueDownloadPath(SanitizeFileName(fileName));
    }

    private string UniqueDownloadPath(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var extension = Path.GetExtension(name);
        var path = Path.Combine(_downloadDirectory, name);
        for (var index = 1; File.Exists(path); index++)
            path = Path.Combine(_downloadDirectory, $"{stem} ({index}){extension}");
        return path;
    }

    private static string SanitizeFileName(string? fileName)
    {
        var name = Path.GetFileName((fileName ?? "").Replace('\\', '/')).Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars()) name = name.Replace(invalid, '_');
        return string.IsNullOrWhiteSpace(name) || name is "." or ".." ? "webui-download.bin" : name;
    }

    /// <summary>
    /// Generic synchronous implementation behind the KernelSU io() facade.
    /// Returns JSON-encoded primitive values so the JS shim can preserve the native API shape.
    /// </summary>
    public string IoSync(string operation, string pathOrId, string argumentsJson)
    {
        if (Volatile.Read(ref _disposed) != 0) return "null";
        try
        {
            using var argsDoc = JsonDocument.Parse(string.IsNullOrWhiteSpace(argumentsJson) ? "[]" : argumentsJson);
            var args = argsDoc.RootElement;
            string Arg(int index, string fallback = "") =>
                args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > index &&
                args[index].ValueKind != JsonValueKind.Null ? args[index].ToString() : fallback;
            long Number(int index, long fallback = 0) =>
                long.TryParse(Arg(index), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : fallback;
            bool Flag(int index) => string.Equals(Arg(index), "true", StringComparison.OrdinalIgnoreCase);

            object? value;
            var usesStreamId = operation is "inputRead" or "inputAvailable" or "inputClose" or
                "outputWrite" or "outputWriteByte" or "outputFlush" or "outputClose" or
                "randomRead" or "randomWrite" or "randomSeek" or "randomPointer" or
                "randomLength" or "randomSetLength" or "randomClose";
            var path = usesStreamId ? pathOrId : ResolvePath(pathOrId);

            switch (operation)
            {
                case "exists": value = Test("-e", path); break;
                case "isFile": value = Test("-f", path); break;
                case "isDirectory": value = Test("-d", path); break;
                case "canRead": value = Test("-r", path); break;
                case "canWrite": value = Test("-w", path); break;
                case "canExecute": value = Test("-x", path); break;
                case "isHidden": value = FileName(path).StartsWith('.'); break;
                case "isBlock": value = Test("-b", path); break;
                case "isCharacter": value = Test("-c", path); break;
                case "isSymlink": value = Test("-L", path); break;
                case "length": value = ParseLong(Run("stat -c %s -- " + Quote(path) + " 2>/dev/null"), -1); break;
                case "lastModified":
                    value = ParseLong(Run("stat -c %Y -- " + Quote(path) + " 2>/dev/null"), -1) * 1000;
                    break;
                case "getAbsolutePath": value = path; break;
                case "getCanonicalPath":
                    value = FirstLine(Run("readlink -f -- " + Quote(path) + " 2>/dev/null"), path);
                    break;
                case "getPath": value = pathOrId; break;
                case "getName": value = FileName(path); break;
                case "getParent": value = ParentPath(path); break;
                case "list":
                case "listFiles":
                    value = ListDirectory(path, operation == "listFiles");
                    break;
                case "createNewFile": value = BoolCommand("test ! -e " + Quote(path) + " && : > " + Quote(path)); break;
                case "delete": value = BoolCommand("rm -f " + Quote(path) + " 2>/dev/null || rmdir " + Quote(path)); break;
                case "deleteRecursive": value = BoolCommand("rm -rf " + Quote(path)); break;
                case "mkdir": value = BoolCommand("mkdir " + Quote(path)); break;
                case "mkdirs": value = BoolCommand("mkdir -p " + Quote(path)); break;
                case "renameTo": value = BoolCommand("mv " + Quote(path) + " " + Quote(ResolvePath(Arg(0)))); break;
                case "setLastModified":
                    value = BoolCommand("touch -m -d @" + (Number(0) / 1000).ToString(CultureInfo.InvariantCulture) + " " + Quote(path));
                    break;
                case "createNewSymlink": value = BoolCommand("ln -s " + Quote(Arg(0)) + " " + Quote(path)); break;
                case "createNewLink": value = BoolCommand("ln " + Quote(ResolvePath(Arg(0))) + " " + Quote(path)); break;
                case "clear": value = BoolCommand(": > " + Quote(path)); break;
                case "setReadOnly": value = BoolCommand("chmod a-w " + Quote(path)); break;
                case "setReadable": value = BoolCommand("chmod " + (Flag(1) ? (Flag(0) ? "u+r" : "u-r") : (Flag(0) ? "a+r" : "a-r")) + " " + Quote(path)); break;
                case "setWritable": value = BoolCommand("chmod " + (Flag(1) ? (Flag(0) ? "u+w" : "u-w") : (Flag(0) ? "a+w" : "a-w")) + " " + Quote(path)); break;
                case "setExecutable": value = BoolCommand("chmod " + (Flag(1) ? (Flag(0) ? "u+x" : "u-x") : (Flag(0) ? "a+x" : "a-x")) + " " + Quote(path)); break;
                case "getFreeSpace": value = DiskSpace(path, 3); break;
                case "getTotalSpace": value = DiskSpace(path, 1); break;
                case "getUsableSpace": value = DiskSpace(path, 3); break;
                case "inputOpen":
                    value = OpenStream(_input, path);
                    break;
                case "inputRead":
                    value = ReadStream(pathOrId, (int)Math.Clamp(Number(0, 8192), 1, 65536));
                    break;
                case "inputAvailable": value = _input.TryGetValue(pathOrId, out var input) ? Math.Max(0, ParseLong(Run("stat -c %s -- " + Quote(input.Path) + " 2>/dev/null"), 0) - input.Offset) : 0; break;
                case "inputClose": value = _input.TryRemove(pathOrId, out _); break;
                case "outputOpen":
                    value = OpenOutput(path, Flag(0));
                    break;
                case "outputWrite":
                    value = WriteOutput(pathOrId, Arg(0));
                    break;
                case "outputWriteByte":
                    value = WriteOutput(pathOrId, Convert.ToBase64String([(byte)Number(0)]));
                    break;
                case "outputFlush": value = _output.ContainsKey(pathOrId); break;
                case "outputClose": value = _output.TryRemove(pathOrId, out _); break;
                case "randomOpen":
                    if (Arg(0).Contains('w')) _ = Run(": > " + Quote(path));
                    value = OpenStream(_random, path);
                    break;
                case "randomRead":
                    value = ReadRandom(pathOrId, (int)Math.Clamp(Number(0, 1), 1, 65536));
                    break;
                case "randomWrite":
                    value = WriteRandom(pathOrId, Arg(0));
                    break;
                case "randomSeek":
                    value = SeekRandom(pathOrId, Number(0));
                    break;
                case "randomPointer": value = _random.TryGetValue(pathOrId, out var random) ? random.Offset : -1; break;
                case "randomLength": value = _random.TryGetValue(pathOrId, out var randomLength) ? ParseLong(Run("stat -c %s -- " + Quote(randomLength.Path) + " 2>/dev/null"), -1) : -1; break;
                case "randomSetLength":
                    value = SetRandomLength(pathOrId, Number(0));
                    break;
                case "randomClose": value = _random.TryRemove(pathOrId, out _); break;
                default: value = null; break;
            }
            return JsonSerializer.Serialize(value);
        }
        catch { return "null"; }
    }

    private string Run(string command)
    {
        if (_testCommand is not null) return _testCommand(command);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = WebUiBridge.ExecRootSync(_adb, _serial, command,
            moduleDirectory: _moduleDirectory, cancellationToken: timeout.Token);
        return result.errno == 0 ? result.stdout : string.IsNullOrEmpty(result.stdout) ? "" : result.stdout;
    }

    private bool Test(string predicate, string path) =>
        Run("if test " + predicate + " " + Quote(path) + "; then printf 1; else printf 0; fi").Trim() == "1";

    private bool BoolCommand(string command) =>
        Run(command + " >/dev/null 2>&1; result=$?; printf '%s' \"$result\"").Trim() == "0";

    private string ResolvePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("File path is empty.");
        if (path.IndexOf('\0') >= 0) throw new ArgumentException("File path contains a null character.");
        if (path.StartsWith('/')) return path;
        return string.IsNullOrWhiteSpace(_moduleDirectory)
            ? "/" + path.TrimStart('/')
            : _moduleDirectory.TrimEnd('/') + "/" + path.TrimStart('/');
    }

    private static string Quote(string value) =>
        "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private static string FileName(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash < 0 ? trimmed : trimmed[(slash + 1)..];
    }

    private static string? ParentPath(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    private object ListDirectory(string path, bool fullPaths)
    {
        var encoded = Run("find " + Quote(path) + " -mindepth 1 -maxdepth 1 -print0 2>/dev/null | base64 | tr -d '\\n'");
        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded.Trim()));
            return decoded.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(item => fullPaths ? item : FileName(item)).ToArray();
        }
        catch { return Array.Empty<string>(); }
    }

    private long DiskSpace(string path, int field)
    {
        var line = Run("df -Pk " + Quote(path) + " 2>/dev/null | tail -n 1").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (line.Length <= field || !long.TryParse(line[field], out var blocks)) return -1;
        return blocks * 1024;
    }

    private static long ParseLong(string value, long fallback) =>
        long.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback;

    private static string FirstLine(string value, string fallback)
    {
        var line = value.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
        return string.IsNullOrEmpty(line) ? fallback : line;
    }

    private string OpenStream(ConcurrentDictionary<string, StreamState> streams, string path)
    {
        if (streams.Count >= 50) return "";
        var id = Guid.NewGuid().ToString("N");
        streams[id] = new StreamState(path);
        return id;
    }

    private string OpenOutput(string path, bool append)
    {
        if (_output.Count >= 50) return "";
        if (!append && !BoolCommand(": > " + Quote(path))) return "";
        return OpenStream(_output, path);
    }

    private string ReadStream(string id, int maxBytes)
    {
        if (!_input.TryGetValue(id, out var stream)) return "";
        var encoded = Run("tail -c +" +
                          (stream.Offset + 1).ToString(CultureInfo.InvariantCulture) + " " +
                          Quote(stream.Path) + " | head -c " +
                          maxBytes.ToString(CultureInfo.InvariantCulture) + " 2>/dev/null | base64 | tr -d '\\n'").Trim();
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            stream.Offset += bytes.Length;
            return encoded;
        }
        catch { return ""; }
    }

    private bool WriteOutput(string id, string base64)
    {
        if (!_output.TryGetValue(id, out var stream) || !Regex.IsMatch(base64, @"\A[A-Za-z0-9+/]*={0,2}\z")) return false;
        var ok = BoolCommand("printf '%s' " + Quote(base64) + " | base64 -d >> " + Quote(stream.Path));
        if (ok)
        {
            try { stream.Offset += Convert.FromBase64String(base64).Length; } catch { }
        }
        return ok;
    }

    private string ReadRandom(string id, int count)
    {
        if (!_random.TryGetValue(id, out var stream)) return "";
        var encoded = Run("tail -c +" +
                          (stream.Offset + 1).ToString(CultureInfo.InvariantCulture) + " " +
                          Quote(stream.Path) + " | head -c " +
                          count.ToString(CultureInfo.InvariantCulture) + " 2>/dev/null | base64 | tr -d '\\n'").Trim();
        try
        {
            var bytes = Convert.FromBase64String(encoded);
            stream.Offset += bytes.Length;
            return encoded;
        }
        catch { return ""; }
    }

    private bool WriteRandom(string id, string base64)
    {
        if (!_random.TryGetValue(id, out var stream) || !Regex.IsMatch(base64, @"\A[A-Za-z0-9+/]*={0,2}\z")) return false;
        var ok = BoolCommand("printf '%s' " + Quote(base64) + " | base64 -d | dd of=" +
            Quote(stream.Path) + " bs=1 seek=" + stream.Offset.ToString(CultureInfo.InvariantCulture) +
            " conv=notrunc 2>/dev/null");
        if (ok)
        {
            try { stream.Offset += Convert.FromBase64String(base64).Length; } catch { }
        }
        return ok;
    }

    private bool SeekRandom(string id, long offset)
    {
        if (!_random.TryGetValue(id, out var stream) || offset < 0) return false;
        stream.Offset = offset;
        return true;
    }

    private bool SetRandomLength(string id, long length)
    {
        if (!_random.TryGetValue(id, out var stream) || length < 0) return false;
        return BoolCommand("truncate -s " + length.ToString(CultureInfo.InvariantCulture) + " " + Quote(stream.Path));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _input.Clear();
        _output.Clear();
        _random.Clear();
        foreach (var id in _downloads.Keys) CancelChunkedDownload(id);
    }
}
