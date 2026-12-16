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
  var counter = 0;
  var page = Date.now().toString(36) + Math.random().toString(36).slice(2);

  function post(method, args) {
    return new Promise(function (resolve) {
      var id = page + '_' + (counter++);
      var timer = setTimeout(function () {
        if (!pending[id]) return;
        delete pending[id];
        resolve({ errno: -1, stdout: '', stderr: '模块命令桥请求超时，请检查 ADB 和 root 授权。' });
      }, 65000);
      pending[id] = function (result) { clearTimeout(timer); resolve(result); };
      try {
        window.chrome.webview.postMessage(JSON.stringify({ id: id, method: method, args: args || {} }));
      } catch (e) {
        var finish = pending[id]; delete pending[id];
        finish({ errno: -1, stdout: '', stderr: String(e) });
      }
    });
  }

  window.chrome.webview.addEventListener('message', function (e) {
    var msg;
    try { msg = (typeof e.data === 'string') ? JSON.parse(e.data) : e.data; } catch (x) { return; }
    if (!msg || !msg.id) return;
    var cb = pending[msg.id];
    if (cb) { delete pending[msg.id]; cb(msg.result); }
  });

  function options(value) {
    var parsed = typeof value === 'string' ? JSON.parse(value || '{}') : (value || {});
    if (typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('Invalid exec options');
    return parsed;
  }

  function execute(method, cmd, argv, opts) {
    try {
      return post(method, { cmd: String(cmd), argv: argv, opts: options(opts) });
    } catch (e) {
      return Promise.resolve({ errno: -1, stdout: '', stderr: String(e) });
    }
  }

  function exec(cmd, opts, callbackName) {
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
    var request;
    try {
      var argv = typeof args === 'string' ? JSON.parse(args || '[]') : (args || []);
      if (!Array.isArray(argv)) throw new Error('Invalid spawn arguments');
      request = execute('spawn', cmd, argv.map(String), opts);
    } catch (e) { request = Promise.resolve({ errno: -1, stdout: '', stderr: String(e) }); }
    if (typeof callbackName === 'string') {
      request.then(function (r) {
        var child = window[callbackName];
        if (!child) return;
        if (typeof child === 'function') { child(r.errno, r.stdout, r.stderr); return; }
        try {
          if (r.stdout && child.stdout) child.stdout.emit('data', r.stdout);
          if (r.stderr && child.stderr) child.stderr.emit('data', r.stderr);
        } finally { child.emit('exit', r.errno); }
      });
      return;
    }
    return request;
  }

  var api = {
    exec: exec,
    spawn: spawn,
    // Native listPackages/getPackagesInfo return synchronous JSON strings. Do not
    // advertise asynchronous substitutes; the official SDK falls back to exec/spawn.
    toast: function (m) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'toast', args: { msg: String(m) } }));
    },
    fullScreen: function (v) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'fullScreen', args: { value: !!v } }));
    },
    enableEdgeToEdge: function (v) {
      window.chrome.webview.postMessage(JSON.stringify({ id: '', method: 'enableEdgeToEdge', args: { value: !!v } }));
    }
  };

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
        return string.Join(" ", new[] { Quote(command) }.Concat(
            arguments.EnumerateArray().Select(value => Quote(value.GetString() ?? ""))));
    }

    private static string Quote(string value) => value.IndexOf('\0') >= 0
        ? throw new ArgumentException("参数不能包含空字符。") : "'" + value.Replace("'", "'\\''") + "'";

    public static async Task<ExecResult> ExecRootAsync(string adb, string serial, string command,
        JsonElement options = default, string? moduleDirectory = null, CancellationToken cancellationToken = default,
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
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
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
