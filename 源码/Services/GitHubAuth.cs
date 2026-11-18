using System.Diagnostics;

namespace RomExtractor.Services;

/// <summary>
/// 全局 GitHub 登录通道：设备码登录 / 退出 / 状态广播。令牌全局只有一份（AbkStore 加密存
/// abk.dat），标题栏入口、工具组件更新卡片、内核编译页共用同一套流程——各页面不再自己
/// 实现一遍轮询，只订阅 <see cref="StateChanged"/> 刷新显示。
/// </summary>
public static class GitHubAuth
{
    /// <summary>登录状态变化（登录成功 / 退出）。可能在任意线程触发，订阅方自行调度到 UI 线程。</summary>
    public static event Action? StateChanged;

    /// <summary>上次读到的登录名（没验证过为 null；登录成功或读取成功时填充）。</summary>
    public static string? LoginName { get; private set; }

    /// <summary>本地是否保存了令牌（只看文件，不联网验证）。</summary>
    public static bool HasToken => !string.IsNullOrEmpty(AbkStore.Load());

    /// <summary>外部流程（内核编译页登录）成功后同步用户名并广播。</summary>
    public static void ReportLoggedIn(string login)
    {
        LoginName = login;
        StateChanged?.Invoke();
    }

    /// <summary>退出：删本地令牌 + 清进程内 token + 广播。</summary>
    public static void Logout()
    {
        AbkStore.Clear();
        GitHubService.NewClient("");
        LoginName = null;
        StateChanged?.Invoke();
    }

    /// <summary>广播一次状态变化（令牌被外部改动、登录名更新等）。</summary>
    public static void NotifyStateChanged() => StateChanged?.Invoke();

    /// <summary>
    /// 设备码登录全流程：请求设备码 → 打开浏览器 → 轮询授权 → 保存令牌 → 广播。
    /// 进度和失败原因都走 status 回调；返回 true=登录成功。取消 / 过期 / 网络失败返回 false，
    /// 不向调用方抛（界面只关心状态文字）。
    /// </summary>
    public static async Task<bool> LoginWithDeviceFlowAsync(Action<string> status, CancellationToken ct)
    {
        try
        {
            status("正在请求设备码…");
            var dc = await GitHubService.RequestDeviceCodeAsync(ct);
            status($"设备码 {dc.UserCode}：浏览器已打开 {dc.VerifyUri}，" +
                $"输入设备码并授权（{dc.ExpiresIn / 60} 分钟内有效），授权后自动登录");
            try
            {
                Process.Start(new ProcessStartInfo(dc.VerifyUri) { UseShellExecute = true });
            }
            catch { }
            var deadline = DateTime.UtcNow.AddSeconds(dc.ExpiresIn);
            var interval = dc.Interval;
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(TimeSpan.FromSeconds(interval), ct);
                var token = await GitHubService.PollAccessTokenAsync(dc.DeviceCode, ct);
                if (token is null)
                {
                    // authorization_pending / slow_down：GitHub 要求放慢轮询
                    interval = Math.Min(interval + 5, 30);
                    // 每条等待状态都带着码：只在开头显示一次会被这条覆盖，用户切到浏览器回来就找不到了
                    status($"等待授权中…请在浏览器输入设备码 {dc.UserCode}（{dc.ExpiresIn / 60} 分钟内有效，授权后自动登录）");
                    continue;
                }
                AbkStore.Save(token);
                GitHubService.NewClient(token);
                // LoginName 将在下次 FetchLoginNameAsync 时填充；此处不清空旧名以避免标题栏闪烁
                StateChanged?.Invoke();
                status("登录成功（GitHub API 配额 5000 次/小时）");
                return true;
            }
            status("设备码已过期，请重新点击登录");
            return false;
        }
        catch (OperationCanceledException) { status("已取消登录"); return false; }
        catch (Exception ex)
        {
            var detail = ex.InnerException is { } im && !string.Equals(im.Message, ex.Message, StringComparison.Ordinal)
                ? $"{ex.Message}（{im.Message}）"
                : ex.Message;
            status("登录失败：" + detail);
            return false;
        }
    }

    /// <summary>
    /// 读当前登录用户名（顺带验证令牌仍有效）。只在用户主动打开登录面板时调用，
    /// 不在启动 / 检查更新时调用——省 API 配额。失败返回 null 并把原因写进 reason。
    /// </summary>
    public static async Task<string?> FetchLoginNameAsync(Action<string>? reason, CancellationToken ct)
    {
        if (!HasToken) return null;
        try
        {
            var client = GitHubService.NewClient(AbkStore.Load()!);
            var user = await GitHubService.GetUserAsync(client, ct);
            if (user is null) { reason?.Invoke("令牌无效，请退出后重新登录"); return null; }
            LoginName = user.Login;
            StateChanged?.Invoke();
            return user.Login;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            reason?.Invoke("读取用户名失败：" + (ex.InnerException?.Message ?? ex.Message));
            return null;
        }
    }
}
