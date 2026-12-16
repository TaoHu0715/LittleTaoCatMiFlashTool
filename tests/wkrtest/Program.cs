// 无头下载引擎测试台：真实 AbDownload 源码 + 本地 Range 服务器（按 range 起点分快慢档）
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using RomExtractor.AbDownload.Connection;
using RomExtractor.AbDownload.DownloadItem;
using RomExtractor.AbDownload.DownloadItem.Http;
using RomExtractor.AbDownload.Part;
using RomExtractor.AbDownload.Utils;

const int PORT = 19901;
const int THREADS = 64;
const long SLOW_BPS = 50 * 1024;       // 慢档 50KB/s（约 1/8 的 range 命中）
const long FAST_BPS = 6 * 1024 * 1024; // 快档 6MB/s
long FILE_SIZE = long.TryParse(args.ElementAtOrDefault(0), out var mb) ? mb * 1024 * 1024 : 36L * 1024 * 1024;
bool uniform = args.Length > 1 && args[1] == "uniform";
bool head200 = args.Length > 1 && args[1] == "head200"; // 模拟"HEAD 忽略 Range 一律回 200"的服务器（GitHub 产物签名 URL 类）

bool IsSlow(long a)
{
    if (uniform) return false; // 均速模式：全部快档
    unchecked
    {
        ulong z = (ulong)a * 0x9E3779B97F4A7C15UL;
        z ^= z >> 29;
        return (int)(z & 7) == 0;
    }
}

static int IndexOfBytes(byte[] hay, int len, ReadOnlySpan<byte> needle)
{
    for (int i = 0; i <= len - needle.Length; i++)
    {
        bool m = true;
        for (int j = 0; j < needle.Length; j++) if (hay[i + j] != needle[j]) { m = false; break; }
        if (m) return i;
    }
    return -1;
}

// ================= Range 服务器 =================
var listener = new TcpListener(IPAddress.Loopback, PORT);
listener.Start();
_ = Task.Run(async () =>
{
    while (true)
    {
        var tc = await listener.AcceptTcpClientAsync();
        _ = Task.Run(() => Serve(tc));
    }
});

void Serve(TcpClient tc)
{
    try
    {
        using var _ = tc;
        tc.NoDelay = true;
        var s = tc.GetStream();
        var headerBytes = new byte[8192];
        int hn = 0;
        while (hn < headerBytes.Length)
        {
            int r = s.Read(headerBytes, hn, headerBytes.Length - hn);
            if (r <= 0) return;
            hn += r;
            int idx = IndexOfBytes(headerBytes, hn, "\r\n\r\n"u8);
            if (idx >= 0) { hn = idx + 4; break; }
        }
        var head = Encoding.ASCII.GetString(headerBytes, 0, hn);
        var lines = head.Split("\r\n");
        var parts0 = lines[0].Split(' ');
        var method = parts0[0];
        long? rs = null, re = null;
        foreach (var l in lines.Skip(1))
        {
            var c = l.IndexOf(':');
            if (c < 0) continue;
            var k = l[..c].Trim();
            if (!k.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
            var v = l[(c + 1)..].Trim();
            if (v.StartsWith("bytes="))
            {
                var seg = v[6..].Split('-');
                if (long.TryParse(seg[0], out var a)) rs = a;
                if (seg.Length > 1 && long.TryParse(seg[1], out var b)) re = b;
            }
        }

        long start = rs ?? 0;
        long end = re ?? (FILE_SIZE - 1);
        if (end >= FILE_SIZE) end = FILE_SIZE - 1;
        if (start > end) start = end;
        long len = end - start + 1;
        bool partial = rs.HasValue;
        if (method == "HEAD" && head200) partial = false; // HEAD 一律回 200（忽略 Range），GET 仍正常支持

        var sb = new StringBuilder();
        sb.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        if (partial) sb.Append($"Content-Range: bytes {start}-{end}/{FILE_SIZE}\r\n");
        sb.Append("Content-Type: application/octet-stream\r\n");
        sb.Append("Connection: close\r\n");
        sb.Append($"Content-Length: {(method == "HEAD" ? (partial ? len : FILE_SIZE) : len)}\r\n");
        sb.Append("\r\n");
        var hb = Encoding.ASCII.GetBytes(sb.ToString());
        s.Write(hb, 0, hb.Length);
        if (method == "HEAD") return;

        long bps = IsSlow(start) ? SLOW_BPS : FAST_BPS;
        var buf = new byte[32 * 1024];
        long sent = 0;
        var sw = Stopwatch.StartNew();
        while (sent < len)
        {
            int n = (int)Math.Min(buf.Length, len - sent);
            for (int i = 0; i < n; i++) buf[i] = (byte)((start + sent + i) & 0xFF);
            s.Write(buf, 0, n);
            sent += n;
            while (true)
            {
                var delay = (long)(sent * 1000.0 / bps) - sw.ElapsedMilliseconds;
                if (delay <= 0) break;
                Thread.Sleep((int)Math.Min(delay, 40));
            }
        }
    }
    catch { /* 连接被客户端掐断属正常 */ }
}

// ================= 运行 =================
var dir = Path.Combine(Path.GetTempPath(), "wkrtest_" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(dir);
using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };
var item = new HttpDownloadItem($"http://127.0.0.1:{PORT}/big.bin", 1, dir, "big.bin")
{
    PreferredConnectionCount = THREADS,
};
var job = new HttpDownloadJob(item, new Host(new HttpClientDownloaderClient(http), THREADS));

var ablog = new ConcurrentQueue<string>();
AbLog.Sink = (lvl, step, det) => ablog.Enqueue($"{DateTime.Now:HH:mm:ss.fff} [{lvl}] {step} | {det}");

var done = new TaskCompletionSource();
job.StatusChanged += st =>
{
    Console.WriteLine($"STATUS {st.GetType().Name}");
    if (st is DownloadJobStatus.Finished or DownloadJobStatus.Canceled) done.TrySetResult();
};

var dlField = typeof(HttpDownloadJob).GetField("_partDownloaders", BindingFlags.NonPublic | BindingFlags.Instance)!;
var swRun = Stopwatch.StartNew();
double wasted = 0;
int minActiveWithWork = THREADS;
Console.WriteLine($"=== run size={FILE_SIZE / (1024 * 1024)}MB threads={THREADS} ===");
var resumeTask = job.ResumeAsync();
while (!done.Task.IsCompleted && swRun.Elapsed.TotalSeconds < 300)
{
    await Task.Delay(500);
    var dict = (Dictionary<long, HttpPartDownloader>)dlField.GetValue(job)!;
    int active;
    lock (dict) active = dict.Values.Count(d => d.Active); // 引擎侧同对象加锁，采样也要 lock 防枚举竞态
    var parts = job.GetParts();
    int pending = parts.Count(p => !p.IsCompleted);
    int pct = job.GetPercent();
    long bytes = job.GetDownloadedSize();
    if (pct < 100)
    {
        wasted += Math.Max(0, THREADS - active) * 0.5;
        if (pending > 0 && pct > 0) minActiveWithWork = Math.Min(minActiveWithWork, active);
    }
    Console.WriteLine($"t={swRun.Elapsed.TotalSeconds,6:F1}s active={active,3}/{THREADS} parts={parts.Count,3} pending={pending,3} pct={pct,3}% bytes={bytes / 1024,8}KB");
}
try { await resumeTask; } catch (Exception e) { Console.WriteLine("resume-exception: " + e.GetType().Name + " " + e.Message); }
Console.WriteLine($"=== DONE total={swRun.Elapsed.TotalSeconds:F1}s wastedSlotSec={wasted:F0} minActiveWithWork={minActiveWithWork} ===");

// 完整性
var outPath = Path.Combine(dir, "big.bin");
if (File.Exists(outPath))
{
    var fi = new FileInfo(outPath);
    bool sizeOk = fi.Length == FILE_SIZE;
    bool byteOk = true;
    using var fs = File.OpenRead(outPath);
    var tmp = new byte[4096];
    var rnd = new Random(7);
    for (int i = 0; i < 40 && byteOk; i++)
    {
        long pos = rnd.NextInt64(0, FILE_SIZE - 4096);
        fs.Seek(pos, SeekOrigin.Begin);
        fs.ReadExactly(tmp, 0, 4096);
        for (int j = 0; j < 4096; j++) if (tmp[j] != (byte)((pos + j) & 0xFF)) { byteOk = false; break; }
    }
    Console.WriteLine($"file-size={(sizeOk ? "OK" : "BAD:" + fi.Length)} byte-pattern={(byteOk ? "OK" : "BAD")}");
}
var bp = ablog.Where(l => l.Contains("BeginParts")).ToList();
Console.WriteLine($"BeginParts-logs={bp.Count}");
foreach (var l in bp.Take(3)) Console.WriteLine("  " + l);
foreach (var l in bp.TakeLast(3)) Console.WriteLine("  " + l);
try { Directory.Delete(dir, true); } catch { }
listener.Stop();

// ================= 宿主实现（类型声明放文件末尾） =================
class Host : IHttpJobHost
{
    private readonly int _threads;
    public EmptyFileCreator EmptyFileCreator { get; } = new();
    public SpeedLimiter GlobalSpeedLimiter { get; } = new();
    public bool AppendExtensionToIncompleteDownloads => false;
    public int DefaultThreadCount => _threads;
    public long MinPartSize => 128 * 1024;
    public int MaxDownloadRetryCount => 10;
    public bool DynamicPartCreationMode => true;
    public bool UseServerLastModifiedTime => false;
    public HttpDownloaderClient Client { get; }
    // Only one synthetic job writes to this isolated output directory.
    public string DedupOutputName(string folder, string name, long selfId) => name;
    public Host(HttpDownloaderClient c, int threads) { Client = c; _threads = threads; }
}
