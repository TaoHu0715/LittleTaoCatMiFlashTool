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

  function post(method, args) {
    return new Promise(function (resolve) {
      var id = 'c' + (counter++);
      pending[id] = resolve;
      window.chrome.webview.postMessage(JSON.stringify({ id: id, method: method, args: args || {} }));
    });
  }

  window.chrome.webview.addEventListener('message', function (e) {
    var msg;
    try { msg = (typeof e.data === 'string') ? JSON.parse(e.data) : e.data; } catch (x) { return; }
    if (!msg || !msg.id) return;
    var cb = pending[msg.id];
    if (cb) { delete pending[msg.id]; cb(msg.result); }
  });

  function exec(cmd, opts, callbackName) {
    if (typeof callbackName === 'string') {
      post('exec', { cmd: cmd, opts: opts }).then(function (r) {
        try { window[callbackName](r.errno, r.stdout, r.stderr); } catch (e) {}
      });
      return;
    }
    return post('exec', { cmd: cmd, opts: opts });
  }

  function spawn(cmd, args, opts, callbackName) {
    var parts = [cmd].concat((args || []).map(function (a) {
      return "'" + String(a).replace(/'/g, "'\\''") + "'";
    }));
    return exec(parts.join(' '), opts, callbackName);
  }

  function listPackages(callbackName) {
    if (typeof callbackName === 'string') {
      post('listPackages', {}).then(function (r) { try { window[callbackName](r.result); } catch (e) {} });
      return;
    }
    return post('listPackages', {});
  }

  var api = {
    exec: exec,
    spawn: spawn,
    listPackages: listPackages,
    getPackagesInfo: listPackages,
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
})();
""";

    public sealed record ExecResult(int errno, string stdout, string stderr);

    /// <summary>以 root 执行一条设备 shell 命令，返回退出码 / stdout / stderr。</summary>
    public static async Task<ExecResult> ExecRootAsync(string adb, string serial, string command)
    {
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
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-s");
        psi.ArgumentList.Add(serial);
        psi.ArgumentList.Add("shell");
        psi.ArgumentList.Add(quoted);

        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return new ExecResult(-1, "", "failed to start adb");
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            // 超时保护：设备端命令挂死（如 cat 一个管道）时不能让 adb 进程与 JS Promise 永久悬着
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return new ExecResult(-1, "", "command timed out (60s)");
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
