using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RomExtractor.Services;

/// <summary>
/// 模块 WebUI 的 ksu/apatch JS 桥。
/// 网页里的 window.ksu 调用经 WebView2 消息桥转给电脑端，翻译成 `adb shell su 0 ...` 执行后回传，
/// 让 WebUI 的 root 功能（应用列表 / 执行命令 / toast 等）在电脑上也能用。
/// </summary>
public static class WebUiBridge
{
    /// <summary>
    /// 注入到每个文档的兼容垫片：实现 low-level <c>window.ksu.exec(cmd, opts, callbackName)</c>
    /// （KernelSU 原生接口风格），同时兼容返回 Promise 的调用方式。
    /// </summary>
    public const string ShimScript = """
(function () {
  if (window.__ksuShimInstalled) return;
  window.__ksuShimInstalled = true;

  var pending = {};
  var spawnStreams = {};
  var counter = 0;
  var page = Date.now().toString(36) + Math.random().toString(36).slice(2);
  var syncHost = null;
  try { syncHost = window.chrome.webview.hostObjects.sync.littleTaoCat; } catch (e) {}

  function report(level, message, source, line) {
    try {
      window.chrome.webview.postMessage(JSON.stringify({
        id: '', method: 'console', args: {
          level: String(level || 'error'),
          message: String(message || '').slice(0, 2000),
          source: String(source || ''),
          line: Number(line || 0)
        }
      }));
    } catch (e) {}
  }
  window.addEventListener('error', function (e) {
    report('error', e.message, e.filename, e.lineno);
  });
  window.addEventListener('unhandledrejection', function (e) {
    report('error', e.reason && e.reason.stack ? e.reason.stack : e.reason, '', 0);
  });
  ['error', 'warn'].forEach(function (level) {
    var original = console[level] && console[level].bind(console);
    if (!original) return;
    console[level] = function () {
      try { original.apply(console, arguments); } catch (e) {}
      report(level, Array.prototype.map.call(arguments, function (value) {
        if (typeof value === 'string') return value;
        try { return JSON.stringify(value); } catch (e) { return String(value); }
      }).join(' '), '', 0);
    };
  });

  function post(method, args, onSpawnData) {
    return new Promise(function (resolve) {
      var id = page + '_' + (counter++);
      var timer = setTimeout(function () {
        if (!pending[id]) return;
        delete pending[id];
        delete spawnStreams[id];
        resolve({ errno: -1, stdout: '', stderr: '模块命令桥请求超时，请检查 ADB 和 root 授权。' });
      }, 65000);
      pending[id] = function (result) { clearTimeout(timer); delete spawnStreams[id]; resolve(result); };
      if (onSpawnData) spawnStreams[id] = onSpawnData;
      try {
        window.chrome.webview.postMessage(JSON.stringify({ id: id, method: method, args: args || {} }));
      } catch (e) {
        var finish = pending[id]; delete pending[id];
        delete spawnStreams[id];
        finish({ errno: -1, stdout: '', stderr: String(e) });
      }
    });
  }

  window.chrome.webview.addEventListener('message', function (e) {
    var msg;
    try { msg = (typeof e.data === 'string') ? JSON.parse(e.data) : e.data; } catch (x) { return; }
    if (!msg || !msg.id) return;
    if (msg.method === 'spawnData') {
      var streamHandler = spawnStreams[msg.id];
      if (streamHandler) {
        try { streamHandler(msg.args && msg.args.stream, msg.args && msg.args.data); } catch (x) {}
      }
      return;
    }
    var cb = pending[msg.id];
    if (cb) { delete pending[msg.id]; cb(msg.result); }
  });

  function options(value) {
    var parsed = typeof value === 'string' ? JSON.parse(value || '{}') : (value || {});
    if (typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('Invalid exec options');
    return parsed;
  }

  function execute(method, cmd, argv, opts, onSpawnData) {
    try {
      return post(method, { cmd: String(cmd), argv: argv, opts: options(opts) }, onSpawnData);
    } catch (e) {
      return Promise.resolve({ errno: -1, stdout: '', stderr: String(e) });
    }
  }

  function exec(cmd, opts, callbackName) {
    // KernelSU/APatch 原生 WebUI 的单参数 exec 是同步 API，返回 stdout 字符串。
    // WebView2 的 postMessage 只能异步往返；用同步 host object 兼容此调用形态。
    if ((arguments.length === 1 || (arguments.length === 2 && opts == null)) && syncHost) {
      try { return syncHost.ExecSync(String(cmd)); }
      catch (e) { return String(e); }
    }
    // 原生接口也支持 exec(cmd, callbackName)，而 SDK 包装层常用三参数形式。
    if (typeof opts === 'string' && callbackName === undefined && !/^\s*[\[{]/.test(opts)) {
      callbackName = opts;
      opts = {};
    }
    var request = execute('exec', cmd, [], opts);
    if (typeof callbackName === 'string') {
      request.then(function (r) {
        try { window[callbackName](r.errno, r.stdout, r.stderr); } catch (e) {}
      });
      return;
    }
    return request;
  }

  function spawn(cmd, args, opts, callbackName) {
    if (typeof opts === 'string' && callbackName === undefined && !/^\s*[\[{]/.test(opts)) {
      callbackName = opts;
      opts = {};
    }
    var request;
    var streamsSeen = {};
    try {
      var argv = typeof args === 'string' ? JSON.parse(args || '[]') : (args || []);
      if (!Array.isArray(argv)) throw new Error('Invalid spawn arguments');
      request = execute('spawn', cmd, argv.map(String), opts,
        typeof callbackName === 'string' ? function (stream, data) {
          var child = window[callbackName];
          if (!child || typeof child === 'function' || !data) return;
          var channel = stream === 'stderr' ? child.stderr : child.stdout;
          if (channel && typeof channel.emit === 'function') {
            streamsSeen[stream] = true;
            channel.emit('data', data);
          }
        } : null);
    } catch (e) { request = Promise.resolve({ errno: -1, stdout: '', stderr: String(e) }); }
    if (typeof callbackName === 'string') {
      request.then(function (r) {
        var child = window[callbackName];
        if (!child) return;
        if (typeof child === 'function') { child(r.errno, r.stdout, r.stderr); return; }
        try {
          if (!streamsSeen.stdout && r.stdout && child.stdout) child.stdout.emit('data', r.stdout);
          if (!streamsSeen.stderr && r.stderr && child.stderr) child.stderr.emit('data', r.stderr);
          child.emit('exit', r.errno);
          if (r.errno !== 0) {
            var error = new Error(r.stderr || ('Process exited with code ' + r.errno));
            error.exitCode = r.errno;
            child.emit('error', error);
          }
        } catch (e) {}
      });
      return;
    }
    return request;
  }

  function syncValue(method, path, args) {
    if (!syncHost || typeof syncHost.IoSync !== 'function') return null;
    try {
      var raw = syncHost.IoSync(method, String(path == null ? '' : path), JSON.stringify(args || []));
      return JSON.parse(raw);
    } catch (e) { return null; }
  }
  function bytesFromBase64(value) {
    var binary = atob(value || '');
    var bytes = new Uint8Array(binary.length);
    for (var i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    return bytes;
  }
  function base64FromBytes(bytes) {
    var binary = '';
    for (var i = 0; i < bytes.length; i++) binary += String.fromCharCode(bytes[i]);
    return btoa(binary);
  }
  function ioFacade() {
    var supported = !!syncHost && typeof syncHost.IoSync === 'function';
    var io = {
      support: supported,
      version: supported ? 1 : 0,
      File: function (path) {
        path = String(path);
        var file = {};
        ['exists','isFile','isDirectory','canRead','canWrite','canExecute','isHidden',
         'isBlock','isCharacter','isSymlink','length','lastModified','getAbsolutePath',
         'getCanonicalPath','getPath','getName','getParent','list','listFiles','createNewFile',
         'delete','deleteRecursive','mkdir','mkdirs','clear','setReadOnly','getFreeSpace',
         'getTotalSpace','getUsableSpace'].forEach(function (method) {
          file[method] = function () { return syncValue(method, path, Array.prototype.slice.call(arguments)); };
        });
        ['setLastModified','renameTo','createNewSymlink','createNewLink','setReadable',
         'setWritable','setExecutable'].forEach(function (method) {
          file[method] = function () { return syncValue(method, path, Array.prototype.slice.call(arguments)); };
        });
        file.newInputStream = function () { return syncValue('inputOpen', path, []); };
        file.newOutputStream = function (append) { return syncValue('outputOpen', path, [!!append]); };
        file.toString = function () { return path; };
        return file;
      },
      FileInputStream: function () {
        return {
          open: function (path) { return syncValue('inputOpen', path, []); },
          read: function (id, maxBytes) { return syncValue('inputRead', id, [maxBytes || 8192]); },
          available: function (id) { return syncValue('inputAvailable', id, []); },
          close: function (id) { return syncValue('inputClose', id, []); }
        };
      },
      FileOutputStream: function () {
        return {
          open: function (path, append) { return syncValue('outputOpen', path, [!!append]); },
          write: function (id, data) { return syncValue('outputWrite', id, [String(data || '')]); },
          writeByte: function (id, value) { return syncValue('outputWriteByte', id, [value | 0]); },
          flush: function (id) { return syncValue('outputFlush', id, []); },
          close: function (id) { return syncValue('outputClose', id, []); }
        };
      },
      RandomAccessFile: function () {
        return {
          open: function (path, mode) { return syncValue('randomOpen', path, [String(mode || 'r')]); },
          read: function (id) { var b = bytesFromBase64(syncValue('randomRead', id, [1])); return b.length ? b[0] : -1; },
          readBytes: function (id, length) { return syncValue('randomRead', id, [length]); },
          readBoolean: function (id) { return this.read(id) > 0; },
          readByte: function (id) { var b = this.read(id); return b > 127 ? b - 256 : b; },
          readInt: function (id) { var b = bytesFromBase64(this.readBytes(id, 4)); return b.length === 4 ? new DataView(b.buffer).getInt32(0, false) : 0; },
          readLong: function (id) { var b = bytesFromBase64(this.readBytes(id, 8)); return b.length === 8 ? Number(new DataView(b.buffer).getBigInt64(0, false)) : 0; },
          readShort: function (id) { var b = bytesFromBase64(this.readBytes(id, 2)); return b.length === 2 ? new DataView(b.buffer).getInt16(0, false) : 0; },
          readFloat: function (id) { var b = bytesFromBase64(this.readBytes(id, 4)); return b.length === 4 ? new DataView(b.buffer).getFloat32(0, false) : 0; },
          readDouble: function (id) { var b = bytesFromBase64(this.readBytes(id, 8)); return b.length === 8 ? new DataView(b.buffer).getFloat64(0, false) : 0; },
          readUTF: function (id) { var h = bytesFromBase64(this.readBytes(id, 2)); var n = h.length === 2 ? (h[0] << 8) | h[1] : 0; var b = bytesFromBase64(this.readBytes(id, n)); return new TextDecoder().decode(b); },
          readLine: function (id) { var text = ''; for (var i = 0; i < 65536; i++) { var c = this.read(id); if (c < 0 || c === 10) break; if (c !== 13) text += String.fromCharCode(c); } return text || null; },
          write: function (id, value) { return syncValue('randomWrite', id, [btoa(String.fromCharCode(value & 255))]); },
          writeBase64: function (id, data) { return syncValue('randomWrite', id, [data]); },
          writeBoolean: function (id, value) { return this.write(id, value ? 1 : 0); },
          writeByte: function (id, value) { return this.write(id, value); },
          writeInt: function (id, value) { var b = new Uint8Array(4); new DataView(b.buffer).setInt32(0, value, false); return this.writeBase64(id, base64FromBytes(b)); },
          writeLong: function (id, value) { var b = new Uint8Array(8); new DataView(b.buffer).setBigInt64(0, BigInt(value), false); return this.writeBase64(id, base64FromBytes(b)); },
          writeShort: function (id, value) { var b = new Uint8Array(2); new DataView(b.buffer).setInt16(0, value, false); return this.writeBase64(id, base64FromBytes(b)); },
          writeFloat: function (id, value) { var b = new Uint8Array(4); new DataView(b.buffer).setFloat32(0, value, false); return this.writeBase64(id, base64FromBytes(b)); },
          writeDouble: function (id, value) { var b = new Uint8Array(8); new DataView(b.buffer).setFloat64(0, value, false); return this.writeBase64(id, base64FromBytes(b)); },
          writeUTF: function (id, value) { var b = new TextEncoder().encode(String(value)); this.writeShort(id, b.length); return this.writeBase64(id, base64FromBytes(b)); },
          seek: function (id, position) { return syncValue('randomSeek', id, [position]); },
          getFilePointer: function (id) { return syncValue('randomPointer', id, []); },
          length: function (id) { return syncValue('randomLength', id, []); },
          setLength: function (id, length) { return syncValue('randomSetLength', id, [length]); },
          close: function (id) { return syncValue('randomClose', id, []); }
        };
      }
    };
    return io;
  }

  var api = {
    exec: exec,
    spawn: spawn,
    moduleInfo: function () {
      try { return syncHost ? syncHost.ModuleInfoSync() : '{}'; } catch (e) { return '{}'; }
    },
    listPackages: function (type) {
      try { return syncHost ? syncHost.ListPackagesSync(String(type || 'all')) : '[]'; } catch (e) { return '[]'; }
    },
    getPackagesInfo: function (packages) {
      try {
        var value = typeof packages === 'string' ? packages : JSON.stringify(packages || []);
        return syncHost ? syncHost.GetPackagesInfoSync(value) : '[]';
      } catch (e) { return '[]'; }
    },
    pm: function () {
      return {
        support: !!syncHost,
        version: syncHost ? 1 : 0,
        listPackages: function (type) { return api.listPackages(type); },
        getPackagesInfo: function (packages) { return api.getPackagesInfo(packages); }
      };
    },
    io: ioFacade,
    // KernelSU's public WebViewInterface methods synchronously return JSON strings;
    // preserve that native shape because the official SDK parses these values directly.
    toast: function (m) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'toast', args: { msg: String(m) } }));
    },
    exit: function () {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'exit', args: {} }));
    },
    fullScreen: function (v) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'fullScreen', args: { value: !!v } }));
    },
    enableEdgeToEdge: function (v) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'enableEdgeToEdge', args: { value: !!v } }));
    }
  };

  var downloads = null;
  try { downloads = window.chrome.webview.hostObjects.sync.littleTaoCat; } catch (e) {}
  if (downloads) {
    window.ksu_download = {
      save: function (base64, fileName) { try { downloads.SaveDownload(String(base64), String(fileName || '')); } catch (e) { report('error', e); } },
      openExternal: function (url) {
        try {
          var safeUrl = downloads.OpenExternal(String(url));
          if (safeUrl) window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'openExternal', args: { url: safeUrl } }));
        } catch (e) { report('error', e); }
      },
      startChunkedDownload: function (fileName, mimeType) {
        try { return downloads.StartChunkedDownload(String(fileName || ''), String(mimeType || 'application/octet-stream')); }
        catch (e) { report('error', e); return ''; }
      },
      writeDownloadChunk: function (id, chunk) {
        try { return downloads.WriteDownloadChunk(String(id), String(chunk)); } catch (e) { return false; }
      },
      completeChunkedDownload: function (id) {
        try { return downloads.CompleteChunkedDownload(String(id)); } catch (e) { return false; }
      },
      cancelChunkedDownload: function (id) {
        try { downloads.CancelChunkedDownload(String(id)); } catch (e) {}
      }
    };
  }

  window.ksu = api;
  if (!window.apatch) window.apatch = api;
  window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'bridgeReady', args: {} }));
})();
""";

    public sealed record ExecResult(int errno, string stdout, string stderr);

    /// <summary>以 root 执行一条设备 shell 命令，返回退出码 / stdout / stderr。</summary>
    public static string BuildCommand(string command, JsonElement options = default, string? moduleDirectory = null)
    {
        if (command.IndexOf('\0') >= 0) throw new ArgumentException("命令不能包含空字符。");
        var parts = new List<string>();
        if (moduleDirectory is not null) parts.Add("export MODDIR=" + Quote(moduleDirectory));
        var cwd = moduleDirectory;
        if (options.ValueKind == JsonValueKind.String)
        {
            using var document = JsonDocument.Parse(options.GetString() ?? "{}");
            return BuildCommand(command, document.RootElement, moduleDirectory);
        }
        if (options.ValueKind == JsonValueKind.Object)
        {
            if (options.TryGetProperty("cwd", out var directory)) cwd = directory.GetString();
            if (options.TryGetProperty("env", out var env))
            {
                if (env.ValueKind != JsonValueKind.Object) throw new ArgumentException("env 必须是对象。");
                foreach (var variable in env.EnumerateObject())
                {
                    if (!System.Text.RegularExpressions.Regex.IsMatch(variable.Name, @"\A[A-Za-z_][A-Za-z_0-9]*\z"))
                        throw new ArgumentException("无效的环境变量名。");
                    parts.Add("export " + variable.Name + "=" + Quote(variable.Value.GetString() ?? ""));
                }
            }
        }
        else if (options.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
            throw new ArgumentException("exec 选项必须是对象。");
        if (!string.IsNullOrEmpty(cwd)) parts.Add("cd " + Quote(cwd) + " || exit $?");
        parts.Add(command);
        return string.Join("; ", parts);
    }

    public static string BuildSpawnCommand(string command, JsonElement arguments)
    {
        if (string.IsNullOrWhiteSpace(command) || arguments.ValueKind != JsonValueKind.Array)
            throw new ArgumentException("spawn 需要可执行文件名和参数数组。");
        var argv = arguments.EnumerateArray().Select(value => Quote(value.GetString() ?? "")).ToArray();

        // KernelSU/APatch treats command as a complete shell command when argv
        // is empty. WebUIs commonly pass "sh script.sh arg" this way; quoting
        // the whole string turns it into an invalid executable path.
        if (argv.Length == 0) return command;

        return string.Join(" ", new[] { Quote(command) }.Concat(argv));
    }

    private static string Quote(string value) => value.IndexOf('\0') >= 0
        ? throw new ArgumentException("参数不能包含空字符。") : "'" + value.Replace("'", "'\\''") + "'";

    public static async Task<ExecResult> ExecRootAsync(string adb, string serial, string command,
        JsonElement options = default, string? moduleDirectory = null, CancellationToken cancellationToken = default,
        Func<ProcessStartInfo, ProcessStartInfo>? prepare = null)
        => await ExecRootStreamingAsync(adb, serial, command, options, moduleDirectory,
            stdoutChunk: null, stderrChunk: null, cancellationToken: cancellationToken, prepare: prepare);

    /// <summary>Run a root command while forwarding stdout/stderr as they arrive.</summary>
    public static async Task<ExecResult> ExecRootStreamingAsync(string adb, string serial, string command,
        JsonElement options = default, string? moduleDirectory = null,
        Action<string>? stdoutChunk = null, Action<string>? stderrChunk = null,
        CancellationToken cancellationToken = default,
        Func<ProcessStartInfo, ProcessStartInfo>? prepare = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(serial) || serial.StartsWith('-') || serial.Any(char.IsWhiteSpace))
                throw new ArgumentException("必须指定明确的设备序列号。");
            command = BuildCommand(command, options, moduleDirectory);
            // 远程命令作为单个参数传给 adb shell（su 风格按设备检测：su 0 / su -c 自适应）
            var spfx = $"-s {serial} ";
            var su = await AndroidTools.DetectSuPrefix(adb, spfx);
            var quoted = AndroidTools.SuShell(su, command);
            var psi = new ProcessStartInfo
            {
                FileName = adb,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            psi.ArgumentList.Add("-s");
            psi.ArgumentList.Add(serial);
            psi.ArgumentList.Add("shell");
            psi.ArgumentList.Add("-T");
            psi.ArgumentList.Add(quoted);
            ProcessRunner.ConfigurePlatformToolsEnvironment(psi);

            cancellationToken.ThrowIfCancellationRequested();
            using var proc = Process.Start(prepare is null ? psi : prepare(psi));
            if (proc is null) return new ExecResult(-1, "", "failed to start adb");
            // A GUI process has no console stdin. Explicit EOF prevents this ADB
            // build from returning 255 after an otherwise successful shell command.
            if (proc.StartInfo.RedirectStandardInput) proc.StandardInput.Close();
            var outTask = ReadAndForwardAsync(proc.StandardOutput, stdoutChunk, cancellationToken);
            var errTask = ReadAndForwardAsync(proc.StandardError, stderrChunk, cancellationToken);
            // 超时保护：设备端命令挂死（如 cat 一个管道）时不能让 adb 进程与 JS Promise 永久悬着
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(60));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new ExecResult(-1, "", cancellationToken.IsCancellationRequested ? "窗口已关闭或请求已取消。" : "command timed out (60s)");
            }
            catch
            {
                // 进程已退出等竞态，走正常读取路径
            }
            var so = await outTask;
            var se = await errTask;
            return new ExecResult(proc.ExitCode, so, se);
        }
        catch (Exception ex)
        {
            return new ExecResult(-1, "", ex.Message);
        }
    }

    private static async Task<string> ReadAndForwardAsync(
        StreamReader reader, Action<string>? onChunk, CancellationToken cancellationToken)
    {
        var output = new StringBuilder();
        var line = onChunk is null ? null : new StringBuilder();
        var buffer = new char[4096];
        while (true)
        {
            var count = await reader.ReadAsync(buffer.AsMemory(), cancellationToken);
            if (count == 0) break;
            var chunk = new string(buffer, 0, count);
            output.Append(chunk);
            if (line is null) continue;
            for (var i = 0; i < count; i++)
            {
                if (buffer[i] == '\n')
                {
                    if (line.Length > 0 && line[^1] == '\r') line.Length--;
                    try { onChunk?.Invoke(line.ToString()); } catch { }
                    line.Clear();
                }
                else
                {
                    line.Append(buffer[i]);
                }
            }
        }
        if (line is { Length: > 0 })
        {
            try { onChunk?.Invoke(line.ToString()); } catch { }
        }
        return output.ToString();
    }

    /// <summary>同步调用兼容入口；供 KernelSU/APatch 原生的 exec(cmd) 同步 API 使用。</summary>
    public static ExecResult ExecRootSync(string adb, string serial, string command,
        JsonElement options = default, string? moduleDirectory = null, CancellationToken cancellationToken = default,
        Func<ProcessStartInfo, ProcessStartInfo>? prepare = null)
    {
        // 同步 WebView2 host object 可能在 UI context 调用；后台执行可避免异步 ADB
        // 流程的 continuation 等待已被该同步调用阻塞的 UI 线程。
        return Task.Run(() => ExecRootAsync(adb, serial, command, options, moduleDirectory,
            cancellationToken, prepare)).GetAwaiter().GetResult();
    }

    /// <summary>返回已安装应用包名（JSON 数组字符串）。</summary>
    public static async Task<string> ListPackagesAsync(string adb, string serial)
    {
        var r = await ExecRootAsync(adb, serial, "pm list packages");
        var pkgs = r.stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.StartsWith("package:", StringComparison.Ordinal))
            .Select(l => l.Substring("package:".Length).Trim())
            .ToList();
        return JsonSerializer.Serialize(pkgs);
    }
}
