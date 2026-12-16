using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RomExtractor.Services;

/// <summary>
/// root 组件在线更新（ko / Magisk 全家 / ksud / ksuinit / kptools）。
///
/// 兜底（fail-safe）原则：
///  1. 内置 tools\ 目录永远只读，更新只写 %APPDATA%\RomExtractor\tools\；
///  2. 路径解析先查覆盖目录、缺哪个文件回落哪个（ResolveFile），更新怎么失败
///     都不会让工具缺文件；
///  3. 应用更新 = 全部资产下载、解包、校验通过后才整体换入，中途任何一步失败
///     都保留现有文件（临时目录直接丢弃，原子组件还会把旧目录原样放回）；
///  4.「恢复内置」= 删除覆盖目录，立刻回到出厂文件。
/// 文件映射清单随包分发：源码\tools\versions.json。
/// </summary>
public static class ToolsUpdateService
{
    /// <summary>与 PatchPage KmiBox 一致的 8 个 KMI（{kmi} 占位展开用）。</summary>
    public static readonly string[] Kmis =
    {
        "android12-5.10", "android13-5.10", "android13-5.15", "android14-5.15",
        "android14-6.1", "android15-6.6", "android16-6.12", "android17-6.18"
    };

    // ---------- 清单模型（versions.json） ----------
    public sealed class MfFile
    {
        /// <summary>Release 资产名（精确匹配）。与 AssetPattern 二选一。</summary>
        public string Asset { get; set; } = "";
        /// <summary>资产名正则（版本号在资产名里滚动时用，如 scrcpy-win64-*.zip）。BuildExpected 阶段解析成具体名。</summary>
        public string? AssetPattern { get; set; }
        /// <summary>压缩包内路径。支持 * 通配（按匹配的第一项）；null = 裸文件直拷。</summary>
        public string? Inner { get; set; }
        /// <summary>true = 解出所有匹配项，各自落 basename（Out 仅在零匹配时用于报错名）。</summary>
        public bool All { get; set; }
        /// <summary>可选伴随文件（如图标）；缺少时不影响完整运行时校验。</summary>
        public bool Optional { get; set; }
        /// <summary>落地文件名；All 模式下填 "auto" = 用匹配项的自身文件名。</summary>
        public string Out { get; set; } = "";
    }

    public sealed class MfMagiskApk
    {
        /// <summary>匹配 Release 资产名的正则。</summary>
        public string Asset { get; set; } = "";
        /// <summary>modern = magisk+init-ld；delta = magisk32/magisk64。</summary>
        public string Variant { get; set; } = "modern";
    }

    public sealed class MfKmiLkm
    {
        /// <summary>支持 {kmi} 占位的资产名；带 Inner 表示要进 zip 解。</summary>
        public string Asset { get; set; } = "";
        public string? Inner { get; set; }
        public string Out { get; set; } = "";
    }

    public sealed class MfComponent
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Repo { get; set; } = "";
        public string Dir { get; set; } = "";
        public string? BuiltinVersion { get; set; }
        public bool CheckOnly { get; set; }
        public string? CheckNote { get; set; }
        /// <summary>true = 缺任何一个文件就整体放弃（成对文件如 kpimg/kptools 不能新旧混用）。</summary>
        public bool Atomic { get; set; }
        public MfMagiskApk? MagiskApk { get; set; }
        public MfKmiLkm? KmiLkm { get; set; }
        public List<MfFile> Items { get; set; } = new();
    }

    private sealed class MfRoot
    {
        public int Schema { get; set; }
        public List<MfComponent> Components { get; set; } = new();
    }

    public sealed record ComponentStatus(
        string Id, string Name, string Repo, string Dir,
        string? BuiltinVersion, string? AppliedVersion, string? CurrentVersion,
        string? LatestVersion, bool CheckOnly, string? CheckNote,
        bool HasOverride, string? Error);

    private sealed class StateEntry
    {
        public string Version { get; set; } = "";
        public string AppliedAt { get; set; } = "";
    }

    private sealed class StateRoot
    {
        public Dictionary<string, StateEntry> Applied { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static string BuiltinRoot => Path.Combine(AppContext.BaseDirectory, "tools");

    public static string OverrideRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RomExtractor", "tools");

    private static string StatePath => Path.Combine(OverrideRoot, "update_state.json");

    // ==================== 路径解析（兜底核心） ====================

    /// <summary>组件文件路径：覆盖目录有就用覆盖，否则回落内置 tools\。永不抛异常。</summary>
    public static string ResolveFile(string relative)
    {
        var rel = relative.Replace('/', '\\');
        try
        {
            var ovr = Path.Combine(OverrideRoot, rel);
            if (File.Exists(ovr)) return ovr;
        }
        catch { }
        return Path.Combine(BuiltinRoot, rel);
    }

    /// <summary>
    /// 启动外部 exe 前自愈覆盖目录。按文件回落只管我们自己的解析，管不到 Windows
    /// 加载器：exe 一旦解析到覆盖目录，它的 DLL 依赖也只在覆盖目录里找，不会回落
    /// 到内置目录。早期清单漏登记伴随文件（如 scrcpy 的 swresample-7.dll）时，
    /// 换入的覆盖目录会残缺，启动即弹「找不到 xxx.dll」——这里用内置目录把缺的补齐。
    /// 只增不删，永不抛异常。
    /// </summary>
    public static void EnsureDirComplete(string dir)
    {
        // ADB is pinned to the imported bundle; scrcpy falls back as a complete runtime.
        // Filling this shared directory file by file can mix incompatible client/server/DLLs.
        if (dir.Equals("platform-tools", StringComparison.OrdinalIgnoreCase)) return;
        try
        {
            var ovr = Path.Combine(OverrideRoot, dir);
            if (!Directory.Exists(ovr)) return; // 无覆盖：解析全走内置目录，必然完整
            var builtin = Path.Combine(BuiltinRoot, dir);
            if (!Directory.Exists(builtin)) return;
            foreach (var src in Directory.EnumerateFiles(builtin))
            {
                var dst = Path.Combine(ovr, Path.GetFileName(src));
                if (!File.Exists(dst))
                {
                    try { File.Copy(src, dst); } catch { }
                }
            }
        }
        catch { }
    }

    /// <summary>该组件目录是否已有覆盖文件（用于显示「恢复内置」按钮）。</summary>
    public static bool IsOverridden(string dir)
    {
        try { return Directory.Exists(Path.Combine(OverrideRoot, dir)); }
        catch { return false; }
    }

    // ==================== 清单 / 状态 ====================

    private static MfRoot? _manifest;
    private static readonly object _gate = new();

    /// <summary>按 id 查清单组件（公开给需要读取组件元数据的页面，如管理器 APK 来源）。</summary>
    public static MfComponent? FindComponent(string id)
    {
        lock (_gate)
        {
            return GetManifest().Components.FirstOrDefault(c => c.Id == id);
        }
    }

    private static MfRoot GetManifest()
    {
        lock (_gate)
        {
            if (_manifest is null)
            {
                try
                {
                    var path = Path.Combine(BuiltinRoot, "versions.json");
                    _manifest = JsonSerializer.Deserialize<MfRoot>(File.ReadAllText(path), JsonOpts) ?? new MfRoot();
                }
                catch { _manifest = new MfRoot(); }
            }
            return _manifest;
        }
    }

    private static readonly object _stateGate = new();

    private static StateRoot LoadStateUnsafe()
    {
        try
        {
            if (File.Exists(StatePath))
                return JsonSerializer.Deserialize<StateRoot>(File.ReadAllText(StatePath), JsonOpts) ?? new StateRoot();
        }
        catch { }
        return new StateRoot();
    }

    private static StateRoot LoadState()
    {
        lock (_stateGate) return LoadStateUnsafe();
    }

    private static void SaveState(string id, string version)
    {
        lock (_stateGate)
        {
            try
            {
                var st = LoadStateUnsafe();
                st.Applied[id] = new StateEntry
                {
                    Version = version,
                    AppliedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                };
                Directory.CreateDirectory(OverrideRoot);
                File.WriteAllText(StatePath, JsonSerializer.Serialize(st, JsonOpts));
            }
            catch { /* 状态只影响显示，写失败不影响已换入的文件 */ }
        }
    }

    private static void RemoveState(string id)
    {
        lock (_stateGate)
        {
            try
            {
                var st = LoadStateUnsafe();
                if (st.Applied.Remove(id))
                    File.WriteAllText(StatePath, JsonSerializer.Serialize(st, JsonOpts));
            }
            catch { }
        }
    }

    // ==================== Release 缓存 ====================

    /// <summary>
    /// 有保存过的 GitHub 令牌（内核构建页或本卡片登录过）就自动带上：未登录 60 次/小时的
    /// API 配额点几次「检查更新」就没了，登录后 5000 次/小时。令牌存在不等于有效，
    /// 失效的 401 照常按错误显示，不会在这里做额外的网络验证（不浪费配额）。
    /// </summary>
    private static void EnsureGitHubToken()
    {
        if (GitHubService.HasAuthToken) return;
        var t = AbkStore.Load();
        if (!string.IsNullOrEmpty(t)) GitHubService.NewClient(t);
    }


    // 5 分钟内同一仓库的 Release 结果直接复用：连续点「检查更新」、以及检查完立刻点「更新」
    // 都不再消耗 GitHub API 配额（未登录仅 60 次/小时，点几次就没了）。只缓存成功结果，
    // 异常照常抛出、不入缓存（否则一次网络抖动会把错误"记住"5 分钟）。
    private static readonly object _relCacheLock = new();
    private static readonly Dictionary<string, (GitHubService.GhRelease? Rel, DateTime At)> _relCache = new();
    private static readonly TimeSpan _relCacheTtl = TimeSpan.FromMinutes(5);

    public static async Task<GitHubService.GhRelease?> GetReleaseCachedAsync(string repo, CancellationToken ct)
    {
        EnsureGitHubToken(); // 模块页等外部调用方也自动带上已存令牌（省配额）
        lock (_relCacheLock)
        {
            if (_relCache.TryGetValue(repo, out var hit) && DateTime.UtcNow - hit.At < _relCacheTtl)
                return hit.Rel;
        }
        var rel = await GitHubService.GetNewestReleaseAsync(repo, ct);
        lock (_relCacheLock)
            _relCache[repo] = (rel, DateTime.UtcNow);
        return rel;
    }

    // ==================== 检查 ====================

    /// <summary>逐组件查询上游最新 Release（网络失败只体现在该行 Error，不影响内置文件）。</summary>
    public static async Task<List<ComponentStatus>> CheckAllAsync(Action<string>? step, CancellationToken ct)
    {
        EnsureGitHubToken();
        var comps = GetManifest().Components;
        var state = LoadState();
        var list = new List<ComponentStatus>();
        var i = 0;
        foreach (var c in comps)
        {
            i++;
            ct.ThrowIfCancellationRequested();
            step?.Invoke($"正在检查 {i}/{comps.Count}：{c.Name}…");
            string? latest = null;
            string? err = null;
            try
            {
                var rel = await GetReleaseCachedAsync(c.Repo, ct);
                latest = rel?.TagName;
                if (rel is null) err = "上游没有 Release";
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var msg = ex.InnerException is { } im && !string.Equals(im.Message, ex.Message, StringComparison.Ordinal)
                    ? $"{ex.Message}（{im.Message}）"
                    : ex.Message;
                err = "网络/接口失败：" + Short(msg);
            }
            state.Applied.TryGetValue(c.Id, out var ap);
            var hasOverride = IsOverridden(c.Dir);
            if (c.Id == "scrcpy" && hasOverride &&
                !AndroidToolchain.IsCompleteScrcpyBundle(Path.Combine(OverrideRoot, c.Dir)))
            {
                ap = null; // Display the version actually used after a complete-bundle fallback.
                err ??= "投屏覆盖文件不完整，当前使用内置版本；请重新更新组件。";
            }
            var current = ap?.Version ?? c.BuiltinVersion;
            list.Add(new ComponentStatus(
                c.Id, c.Name, c.Repo, c.Dir,
                c.BuiltinVersion, ap?.Version, current,
                latest, c.CheckOnly, c.CheckNote,
                hasOverride, err));
        }
        return list;
    }

    private static string Short(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ");
        return s.Length > 90 ? s[..90] + "…" : s;
    }

    // ==================== 应用更新 ====================

    /// <summary>把单文件下载进度包上「第几个/共几个 + 文件名」再转发给外层进度显示。</summary>
    private sealed class AssetProgress(
        IProgress<(long Got, long Total, int Index, int Count, string Name)>? target,
        int index, int count, string name) : IProgress<(long Got, long Total)>
    {
        public void Report((long Got, long Total) value)
            => target?.Report((value.Got, value.Total, index, count, name));
    }

    /// <summary>
    /// 下载 → 解包 → 校验 → 整体换入覆盖目录。任何一步失败都不动现有文件。
    /// 成功返回新版本号（release tag）。
    /// </summary>
    public static async Task<string> ApplyAsync(string id, Action<string>? step,
        IProgress<(long Got, long Total, int Index, int Count, string Name)>? download, CancellationToken ct)
    {
        var comp = GetManifest().Components.FirstOrDefault(c => c.Id == id)
            ?? throw new Exception("清单中没有该组件");
        EnsureGitHubToken();
        if (comp.CheckOnly) throw new Exception(comp.CheckNote ?? "该组件暂不支持在线更新");
        if (comp.Items.Count == 0 && comp.MagiskApk is null && comp.KmiLkm is null)
            throw new Exception("清单未配置该组件的文件映射");

        step?.Invoke($"[{comp.Name}] 获取 Release…");
        var release = await GetReleaseCachedAsync(comp.Repo, ct)
            ?? throw new Exception("上游没有可用 Release");
        var tag = release.TagName;

        var expected = BuildExpected(release, comp);
        // magiskApk 组件永远成套（脚本与二进制强耦合）；其余按清单 atomic 标记
        var atomic = comp.Atomic || comp.MagiskApk is not null;

        var work = Path.Combine(Path.GetTempPath(), "toolsupd_" + id + "_" + Guid.NewGuid().ToString("N"));
        var dlDir = Path.Combine(work, "dl");
        Directory.CreateDirectory(dlDir);
        try
        {
            // 1) 下载所需资产（每个只下一次）。缺资产：原子组件整体中止，非原子跳过并保留现有文件
            var urlByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var digestByName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var a in release.Assets)
            {
                if (!urlByName.ContainsKey(a.Name)) urlByName[a.Name] = a.BrowserDownloadUrl;
                if (a.Digest is not null) digestByName.TryAdd(a.Name, a.Digest);
            }
            var wanted = expected.Select(f => f.Asset).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var fetchable = wanted.Count(w => urlByName.ContainsKey(w));
            var got = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var n = 0;
            foreach (var name in wanted)
            {
                ct.ThrowIfCancellationRequested();
                if (!urlByName.TryGetValue(name, out var url))
                {
                    if (atomic) throw new Exception($"Release 缺少资产 {name}");
                    step?.Invoke($"[{comp.Name}] 上游没有 {name}，该文件保留当前版本");
                    continue;
                }
                n++;
                step?.Invoke($"[{comp.Name}] 下载 {name}（{n}/{fetchable}）…");
                var local = Path.Combine(dlDir, MakeSafeName(name));
                var fileProgress = new AssetProgress(download, n, fetchable, name);
                // digest 来自 Release API（GitHub 官方哈希），第三方镜像线路的内容也一并校验
                digestByName.TryGetValue(name, out var sha);
                var dlLog = step is null ? null : (Action<string>)(m => step($"[{comp.Name}] {m}"));
                await GitHubService.DownloadReleaseAssetAsync(url, local, fileProgress, ct, sha256: sha, log: dlLog);
                got[name] = local;
            }
            if (got.Count == 0) throw new Exception("没有下载到任何资产");

            // 2) 解包到暂存区
            var stage = Path.Combine(work, "stage");
            Directory.CreateDirectory(stage);
            var staged = new List<(string Out, string Path)>();
            var missing = new List<string>();
            foreach (var f in expected)
            {
                if (!got.TryGetValue(f.Asset, out var local))
                {
                    if (!f.Optional) missing.Add(f.Out);
                    continue;
                }
                if (f.All)
                {
                    // 解出全部匹配项，各落自身文件名（如 scrcpy 的 av*.dll，版本滚动文件名会变）
                    var outs = await ExtractAllMatching(f, local, stage, work, ct);
                    if (outs.Count == 0) { if (!f.Optional) missing.Add(f.Out); continue; }
                    foreach (var (outName, p) in outs) staged.Add((outName, p));
                    continue;
                }
                var dest = Path.Combine(stage, f.Out);
                if (await ExtractAsync(f, local, dest, work, ct)) staged.Add((f.Out, dest));
                else if (!f.Optional) missing.Add(f.Out);
            }
            if (staged.Count == 0) throw new Exception("解包失败：没有任何文件就绪，未做任何改动");
            if (atomic && missing.Count > 0)
                throw new Exception($"文件不完整（缺 {string.Join("、", missing.Take(5))}{(missing.Count > 5 ? "…" : "")}），已中止，现有文件不受影响");

            if (comp.Id == "scrcpy")
            {
                AndroidToolchain.ValidateScrcpyBundle(stage);
                // Upstream scrcpy archives also carry stock ADB DLLs. Keep the application's
                // imported MeowArch set unchanged and shared by every connection entry point.
                staged.RemoveAll(f => AndroidToolchain.IsSharedFile(f.Out));
            }

            // 3) 基础校验：体积 + exe 的 MZ 头（防下到 HTML 错误页之类）
            foreach (var (outName, p) in staged)
            {
                var fi = new FileInfo(p);
                if (!fi.Exists || fi.Length < 256)
                    throw new Exception($"校验失败：{Path.GetFileName(p)} 内容异常，已中止");
                if (p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    using var fs = File.OpenRead(p);
                    var head = new byte[2];
                    fs.ReadExactly(head, 0, 2);
                    if (head[0] != (byte)'M' || head[1] != (byte)'Z')
                        throw new Exception($"校验失败：{Path.GetFileName(p)} 不是可执行文件，已中止");
                }
                else if (string.Equals(outName, "ksuinit", StringComparison.OrdinalIgnoreCase))
                {
                    // ksuinit 会被塞进镜像当 /init 在手机（aarch64）上执行，装成
                    // x86_64 版同名资产 = 刷入后 kernel 起不来 = 不开机。
                    // 清单资产名写错也必须在这里拦死（2026-10-13 实证事故）
                    using var fs = File.OpenRead(p);
                    var elf = new byte[20];
                    fs.ReadExactly(elf, 0, 20);
                    var isElf = elf[0] == 0x7F && elf[1] == (byte)'E' && elf[2] == (byte)'L' && elf[3] == (byte)'F';
                    var machine = elf[18] | (elf[19] << 8); // e_machine，小端
                    if (!isElf || machine != 0xB7) // EM_AARCH64
                        throw new Exception($"校验失败：{Path.GetFileName(p)} 不是 aarch64 ELF（架构 0x{machine:X}），已中止");
                }
            }

            // 4) 整体换入覆盖目录：先把旧覆盖目录挪开，换入失败则原样放回
            var target = Path.Combine(OverrideRoot, comp.Dir);
            var prev = Path.Combine(work, "prev");
            Directory.CreateDirectory(OverrideRoot);
            var hadPrev = Directory.Exists(target);
            var swapped = false;
            var createdTarget = false;
            try
            {
                if (hadPrev)
                {
                    Directory.Move(target, prev);
                    swapped = true;
                }
                Directory.CreateDirectory(target);
                createdTarget = !hadPrev; // 首次更新：target 是本次新建的
                foreach (var (_, sp) in staged)
                    File.Move(sp, Path.Combine(target, Path.GetFileName(sp)), overwrite: true);
                // 清单外文件随迁：清单只登记关键资产，旧目录里可能有同版本的伴随文件
                // （如 scrcpy 的 swresample-7.dll / scrcpy.png / adb 套件）。整目录换入若
                // 只带清单文件，exe 的 DLL 依赖会在新目录缺货——Windows 加载器只在 exe
                // 同目录找依赖，不会回落内置目录，缺一个就「找不到 xxx.dll」起不来
                if (comp.Id != "scrcpy" && hadPrev && Directory.Exists(prev))
                {
                    foreach (var old in Directory.EnumerateFiles(prev))
                    {
                        var name = Path.GetFileName(old);
                        if (!File.Exists(Path.Combine(target, name)))
                        {
                            try { File.Copy(old, Path.Combine(target, name)); } catch { }
                        }
                    }
                }
            }
            catch
            {
                if (swapped)
                {
                    try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
                    if (hadPrev) { try { Directory.Move(prev, target); } catch { } }
                }
                else if (createdTarget && !swapped)
                {
                    // 首次更新中途失败（杀软占用/磁盘满等）：target 里是残缺的新文件，
                    // 留着会让下次启动新旧混供——清掉回落内置。绝不能裸用 !swapped：
                    // 若是 Directory.Move(target, prev) 本身抛的，target 还是完好的旧数据
                    try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch { }
                }
                throw;
            }
            SaveState(comp.Id, tag);
            step?.Invoke($"[{comp.Name}] 已更新到 {tag}" +
                (missing.Count > 0 ? $"（{missing.Count} 个文件保留当前版本）" : ""));
            return tag;
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { }
        }
    }

    // ---------- 展开组件的期望文件清单 ----------

    // Magisk 31.x 打包变更：stub.apk 不再随 APK 分发（boot_patch.sh 零引用），
    // 每架构统一为 libmagisk.so，不再有 magisk32/magisk64 拆分
    private static readonly (string Inner, string Out)[] ModernSet =
    {
        ("assets/boot_patch.sh", "boot_patch.sh"),
        ("assets/util_functions.sh", "util_functions.sh"),
        ("lib/arm64-v8a/libmagiskinit.so", "magiskinit"),
        ("lib/arm64-v8a/libmagisk.so", "magisk"),
        ("lib/arm64-v8a/libinit-ld.so", "init-ld")
    };

    private static readonly (string Inner, string Out)[] DeltaSet =
    {
        ("assets/boot_patch.sh", "boot_patch.sh"),
        ("assets/util_functions.sh", "util_functions.sh"),
        ("assets/stub.apk", "stub.apk"),
        ("lib/arm64-v8a/libmagiskinit.so", "magiskinit"),
        ("lib/arm64-v8a/libmagisk.so", "magisk")
    };

    private static List<MfFile> BuildExpected(GitHubService.GhRelease release, MfComponent comp)
    {
        var list = new List<MfFile>();
        if (comp.MagiskApk is { } m)
        {
            var asset = release.Assets.FirstOrDefault(a => Regex.IsMatch(a.Name, m.Asset))
                ?? throw new Exception($"Release 中没有匹配 {m.Asset} 的 Magisk APK");
            var set = m.Variant.Equals("delta", StringComparison.OrdinalIgnoreCase) ? DeltaSet : ModernSet;
            foreach (var (inner, outName) in set)
                list.Add(new MfFile { Asset = asset.Name, Inner = inner, Out = outName });
        }
        if (comp.KmiLkm is { } k)
        {
            foreach (var kmi in Kmis)
                list.Add(new MfFile
                {
                    Asset = k.Asset.Replace("{kmi}", kmi),
                    Inner = k.Inner?.Replace("{kmi}", kmi),
                    Out = k.Out.Replace("{kmi}", kmi)
                });
        }
        // items：AssetPattern 先解析成当期 Release 里的具体资产名（版本号滚动的上游）
        foreach (var f0 in comp.Items)
        {
            if (string.IsNullOrEmpty(f0.AssetPattern))
            {
                list.Add(f0);
                continue;
            }
            var re = new Regex(f0.AssetPattern, RegexOptions.IgnoreCase);
            var asset = release.Assets.FirstOrDefault(x => re.IsMatch(x.Name))
                ?? throw new Exception($"Release 中没有匹配 {f0.AssetPattern} 的资产");
            list.Add(new MfFile { Asset = asset.Name, Inner = f0.Inner, Out = f0.Out, All = f0.All, Optional = f0.Optional });
        }
        return list;
    }

    // ---------- 解包：裸文件直拷 / zip·apk 取成员 / 7z·tar 走自带 tar ----------

    /// <summary>解出所有匹配 Inner 模式的成员（f.All=true 专用），各自落自身文件名。</summary>
    private static async Task<List<(string Out, string Path)>> ExtractAllMatching(MfFile f, string assetLocal, string stage, string work, CancellationToken ct)
    {
        var results = new List<(string Out, string Path)>();
        var ext = Path.GetExtension(assetLocal).ToLowerInvariant();
        var isTar = ext is ".gz" or ".tgz" or ".tar";
        if (isTar)
        {
            var extDir = await ExtractArchiveDir(assetLocal, work, ct);
            if (extDir is null) return results;
            foreach (var src in GlobFiles(extDir, f.Inner))
            {
                var outName = f.Out is "auto" or "" ? Path.GetFileName(src) : f.Out;
                var dest = Path.Combine(stage, outName);
                Directory.CreateDirectory(stage);
                File.Copy(src, dest, true);
                results.Add((outName, dest));
            }
            return results;
        }
        using var z = ZipFile.OpenRead(assetLocal);
        foreach (var e in SelectZipEntries(z, f.Inner))
        {
            var outName = f.Out is "auto" or "" ? Path.GetFileName(e.FullName) : f.Out;
            var dest = Path.Combine(stage, outName);
            Directory.CreateDirectory(stage);
            e.ExtractToFile(dest, true);
            results.Add((outName, dest));
        }
        return results;
    }

    /// <summary>用自带 tar（libarchive）把 7z/tar/tar.gz 解到临时目录，返回目录名；失败返回 null。</summary>
    private static async Task<string?> ExtractArchiveDir(string assetLocal, string work, CancellationToken ct)
    {
        var extDir = Path.Combine(work, "x_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(extDir);
        var tar = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "tar.exe");
        if (!File.Exists(tar)) tar = "tar";
        var psi = new ProcessStartInfo
        {
            FileName = tar,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        psi.ArgumentList.Add("-xf");
        psi.ArgumentList.Add(assetLocal);
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(extDir);
        using var p = Process.Start(psi);
        if (p is null) return null;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        await Task.WhenAll(outTask, errTask);
        return p.ExitCode == 0 ? extDir : null;
    }

    /// <summary>在解包目录里按 Inner 挑文件：相对精确 → 通配（* 匹配任意字符，递归）。</summary>
    private static IEnumerable<string> GlobFiles(string dir, string? inner)
    {
        if (inner is null) yield break;
        var rel = inner.Replace('/', Path.DirectorySeparatorChar);
        var exact = Path.Combine(dir, rel);
        if (!rel.Contains('*') && File.Exists(exact)) { yield return exact; yield break; }
        var re = new Regex('^' + string.Join(".*", rel.Split('*').Select(Regex.Escape)) + '$',
            RegexOptions.IgnoreCase);
        foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            if (re.IsMatch(f)) yield return f;
    }

    /// <summary>按 Inner 模式挑压缩包内条目：精确 → 规范化精确 → 通配（* 匹配任意字符）。</summary>
    private static IEnumerable<ZipArchiveEntry> SelectZipEntries(ZipArchive z, string? inner)
    {
        if (inner is null) yield break;
        if (!inner.Contains('*'))
        {
            var e = z.Entries.FirstOrDefault(x => string.Equals(x.FullName, inner, StringComparison.OrdinalIgnoreCase))
                ?? z.Entries.FirstOrDefault(x => string.Equals(
                    x.FullName.Replace('\\', '/'), inner, StringComparison.OrdinalIgnoreCase));
            if (e is not null) yield return e;
            yield break;
        }
        var re = new Regex('^' + string.Join(".*", inner.Split('*').Select(Regex.Escape)) + '$',
            RegexOptions.IgnoreCase);
        foreach (var e in z.Entries)
            if (e.Length > 0 && re.IsMatch(e.FullName.Replace('\\', '/'))) yield return e;
    }

    private static async Task<bool> ExtractAsync(MfFile f, string assetLocal, string dest, string work, CancellationToken ct)
    {
        try
        {
            var ext = Path.GetExtension(assetLocal).ToLowerInvariant();
            var isTar = ext is ".gz" or ".tgz" or ".tar";
            var isArchive = ext is ".zip" or ".apk" or ".7z" || isTar;
            if (f.Inner is null && !isArchive)
            {
                File.Copy(assetLocal, dest, true);
                return true;
            }
            if (ext is ".zip" or ".apk")
            {
                using var z = ZipFile.OpenRead(assetLocal);
                var e = SelectZipEntries(z, f.Inner).FirstOrDefault();
                if (e is null || e.Length == 0) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                e.ExtractToFile(dest, true);
                return true;
            }
            if (ext == ".7z" || isTar)
            {
                // Windows 自带 tar.exe（libarchive）可解 7z / tar / tar.gz
                var extDir = await ExtractArchiveDir(assetLocal, work, ct);
                if (extDir is null) return false;
                var src = GlobFiles(extDir, f.Inner).FirstOrDefault();
                if (src is null) return false;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.Copy(src, dest, true);
                return true;
            }
            return false;
        }
        catch (OperationCanceledException) { throw; }
        catch { return false; } // 单文件解包失败 → 计入 missing（原子组件整体中止）
    }

    private static string MakeSafeName(string name)
    {
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name;
    }

    // ==================== 恢复内置 ====================

    /// <summary>删除该组件的覆盖目录：所有路径立即回落内置文件。</summary>
    public static void RestoreBuiltin(string id)
    {
        var comp = GetManifest().Components.FirstOrDefault(c => c.Id == id)
            ?? throw new Exception("清单中没有该组件");
        var target = Path.Combine(OverrideRoot, comp.Dir);
        if (Directory.Exists(target)) Directory.Delete(target, true);
        RemoveState(id);
    }

    // ==================== 版本比较 ====================

    /// <summary>宽松比较：去掉 v 前缀与后缀，能解析成版本号就比大小，否则不同即视为可更新。</summary>
    public static bool LooksNewer(string? current, string latest)
    {
        var c = NormVer(current);
        var l = NormVer(latest);
        if (string.Equals(c, l, StringComparison.OrdinalIgnoreCase)) return false;
        if (Version.TryParse(c, out var vc) && Version.TryParse(l, out var vl)) return vl > vc;
        return true;
    }

    private static string NormVer(string? v)
    {
        if (string.IsNullOrWhiteSpace(v)) return "";
        v = v.Trim().TrimStart('v', 'V');
        var end = 0;
        while (end < v.Length && (char.IsDigit(v[end]) || v[end] == '.')) end++;
        return v[..end].Trim('.');
    }
}
