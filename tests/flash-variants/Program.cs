using RomExtractor.Services;
using System.IO.Compression;

if (args.Length > 2 || (args.Length == 1 && args[0].StartsWith("--", StringComparison.Ordinal)) ||
    (args.Length == 2 && args[0].StartsWith("--", StringComparison.Ordinal) && args[0] != "--published"))
    throw new ArgumentException("Usage: flash-variants [romDirectory [publishedAppDirectory]] | --published publishedAppDirectory");
var publishedOnly = args.Length == 2 && args[0] == "--published";
using var syntheticRom = args.Length == 0 || publishedOnly ? SyntheticRom.Create() : null;
var dir = Path.GetFullPath(syntheticRom?.DirectoryPath ?? args[0]);
if (!Directory.Exists(dir)) throw new DirectoryNotFoundException("ROM directory not found: " + dir);
var expected = new[] { "flash_all.bat", "flash_all_except_storage.bat", "flash_all_lock.bat" };
if (args.Length == 2)
{
    var app = Path.GetFullPath(args[1]);
    System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (_, name) =>
    {
        var path = Path.Combine(app, name.Name + ".dll");
        return File.Exists(path) ? System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
    };
    var assembly = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(app, "RomExtractor.dll"));
    var type = assembly.GetType("RomExtractor.Services.FastbootFlasher", true)!;
    var variants = (System.Collections.IEnumerable)type.GetMethod("ListVariants")!.Invoke(null, new object[] { Path.Combine(dir, "flash_all.bat"), (Action<string>)Console.WriteLine })!;
    var publishedVariants = variants.Cast<object>().ToArray();
    var names = publishedVariants.Select(v => (string)v.GetType().GetProperty("Name")!.GetValue(v)!).ToArray();
    if (!names.OrderBy(n => n).SequenceEqual(expected.OrderBy(n => n))) throw new Exception("Published assembly did not find three real variants.");
    foreach (var name in names)
    {
        var resolved = (string)type.GetMethod("ResolveScriptPath")!.Invoke(null, new object[] { Path.Combine(dir, "flash_all.bat"), name })!;
        if (resolved != Path.Combine(dir, name)) throw new Exception("Published selection path mismatch.");
    }
    foreach (var variant in publishedVariants)
    {
        var name = (string)variant.GetType().GetProperty("Name")!.GetValue(variant)!;
        var analysis = variant.GetType().GetProperty("Analysis")!.GetValue(variant) ?? throw new Exception("Published script analysis missing.");
        var wipes = (bool)analysis.GetType().GetProperty("HasDataWipe")!.GetValue(analysis)!;
        var locks = (bool)analysis.GetType().GetProperty("HasRelock")!.GetValue(analysis)!;
        if (name != "flash_all_except_storage.bat" && !(bool)analysis.GetType().GetProperty("IsComplete")!.GetValue(analysis)!) throw new Exception("Published standard Xiaomi script retained unresolved invocation/control-flow warnings: " + name);
        var unresolved = (IEnumerable<string>)analysis.GetType().GetProperty("Uncertainties")!.GetValue(analysis)!;
        if (unresolved.Any(IsBlanketWarning)) throw new Exception("Published script retained blanket syntax warnings: " + name);
        if (wipes != (name != "flash_all_except_storage.bat") || locks != (name == "flash_all_lock.bat")) throw new Exception("Published script content risk classification mismatch.");
    }
    Console.WriteLine("PASS published obfuscated assembly: three real variants, matching selected paths, and actual script-content risks. No script executed.");
    return;
}
var all = Path.Combine(dir, "flash_all.bat");
foreach (var source in expected.Select(n => Path.Combine(dir, n)).Append(dir))
{
    var variants = FastbootFlasher.ListVariants(source, Console.WriteLine);
    if (!variants.Select(v => v.Name).OrderBy(n => n).SequenceEqual(expected.OrderBy(n => n))) throw new Exception("Expected three real script variants for " + source);
    foreach (var variant in variants)
    {
        var resolved = FastbootFlasher.ResolveScriptPath(source, variant.Name);
        if (resolved != Path.Combine(dir, variant.Name) || !File.Exists(resolved)) throw new Exception("Wrong execution path " + resolved);
        if (variant.Analysis is null) throw new Exception("Missing script content analysis for " + resolved);
        if (variant.Name != "flash_all_except_storage.bat" && !variant.Analysis.IsComplete) throw new Exception("Standard Xiaomi script retained unresolved invocation/control-flow warnings: " + resolved + "; " + string.Join("; ", variant.Analysis.Uncertainties));
        if (variant.Analysis.Uncertainties.Any(IsBlanketWarning)) throw new Exception("Standard Xiaomi script retained blanket syntax warnings: " + resolved);
        if (variant.Name == "flash_all.bat" && (!variant.Analysis.HasDataWipe || variant.Analysis.HasRelock)) throw new Exception("Full flash script content was misclassified.");
        if (variant.Name == "flash_all_except_storage.bat" && (variant.Analysis.HasDataWipe || variant.Analysis.HasRelock)) throw new Exception("Except-storage script content was misclassified.");
        if (variant.Name == "flash_all_lock.bat" && (!variant.Analysis.HasDataWipe || !variant.Analysis.HasRelock)) throw new Exception("Lock script content was misclassified.");
    }
}
if (FastbootFlasher.DescribeVariant("missing_flash_all_except_storage_lock.bat").Contains("保留数据")) throw new Exception("A missing script was classified as preserving data by filename.");
foreach (var invalid in new[] { "../flash_all.bat", "sub/flash_all.bat", "sub\\flash_all.bat", "C:\\flash_all.bat", "flash_all.sh" })
{
    try { FastbootFlasher.ResolveScriptPath(all, invalid); throw new Exception("Accepted invalid variant " + invalid); }
    catch (ArgumentException) { }
}
var root = Path.Combine(Path.GetTempPath(), "taocat-variant-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    var custom = Path.Combine(root, "custom.bat"); File.WriteAllText(custom, "@echo test only");
    var customVariants = FastbootFlasher.ListVariants(custom, Console.WriteLine);
    if (customVariants.Count != 1 || customVariants[0].Name != "custom.bat") throw new Exception("Manually selected custom BAT lost.");
    var misleading = Path.Combine(root, "flash_all_except_storage.bat");
    File.WriteAllText(misleading, "fastboot erase userdata\nfastboot flashing lock\n");
    var renamed = Path.Combine(root, "flash_all_lock.bat");
    File.WriteAllText(renamed, "fastboot flash boot boot.img\n");
    var localVariants = FastbootFlasher.ListVariants(root, Console.WriteLine);
    var destructive = localVariants.Single(v => v.Name == Path.GetFileName(misleading));
    var benign = localVariants.Single(v => v.Name == Path.GetFileName(renamed));
    if (destructive.Analysis is not { HasDataWipe: true, HasRelock: true }) throw new Exception("Misleading keep-data filename hid destructive commands.");
    if (benign.Analysis is not { HasDataWipe: false, HasRelock: false }) throw new Exception("Lock filename invented destructive commands.");
    if (FastbootFlasher.DescribeVariant(misleading) == FastbootFlasher.DescribeVariant(renamed)) throw new Exception("Descriptions did not follow different script content.");
    if (localVariants[0].Name != Path.GetFileName(renamed)) throw new Exception("Risk ordering still depended on a lock filename.");

    var zipPath = Path.Combine(root, "variants.zip");
    using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
    {
        void Add(string path, string text)
        {
            using var stream = new StreamWriter(zip.CreateEntry(path).Open());
            stream.Write(text);
        }
        Add("rom/flash_all_except_storage.bat", "fastboot erase userdata\nfastboot flashing lock\n");
        Add("rom/flash_all_lock.bat", "fastboot flash boot boot.img\n");
        Add("one/flash_duplicate.bat", "fastboot flash boot boot.img\n");
        Add("two/FLASH_DUPLICATE.BAT", "fastboot flashing lock\n");
    }
    var archiveVariants = FastbootFlasher.ListVariants(zipPath, Console.WriteLine);
    if (archiveVariants.Count != 2 || archiveVariants.Any(v => v.Name.Equals("flash_duplicate.bat", StringComparison.OrdinalIgnoreCase))) throw new Exception("Ambiguous ZIP script basenames remained selectable.");
    if (archiveVariants.Single(v => v.Name == "flash_all_except_storage.bat").Analysis is not { HasDataWipe: true, HasRelock: true }) throw new Exception("ZIP descriptions were not based on entry content.");
    if (archiveVariants.Single(v => v.Name == "flash_all_lock.bat").Analysis is not { HasDataWipe: false, HasRelock: false }) throw new Exception("ZIP lock filename invented a relock command.");
    Console.WriteLine("PASS real ROM discovery and script paths; content-based risk labels and ordering; misleading filenames; ZIP contents and ambiguous-name rejection. No scripts or device tools executed.");
}
finally
{
    var resolved = Path.GetFullPath(root);
    var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!resolved.StartsWith(temp, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(resolved).StartsWith("taocat-variant-test-", StringComparison.Ordinal)) throw new Exception("Unexpected cleanup directory.");
    Directory.Delete(resolved, true);
}

static bool IsBlanketWarning(string text) =>
    text.Contains("IF 分支的执行和变量展开", StringComparison.Ordinal) ||
    text.Contains("FOR 循环的实际执行内容", StringComparison.Ordinal) ||
    text.Contains("fastboot 含外部参数或未解析变量", StringComparison.Ordinal);

sealed class SyntheticRom : IDisposable
{
    private SyntheticRom(string directoryPath) => DirectoryPath = directoryPath;

    public string DirectoryPath { get; }

    public static SyntheticRom Create()
    {
        var directory = Path.Combine(Path.GetTempPath(), "taocat-variant-fixture-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var fixture = new SyntheticRom(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "flash_all.bat"), "@echo off\nfastboot flash boot images\\boot.img\nfastboot erase userdata\n");
            File.WriteAllText(Path.Combine(directory, "flash_all_except_storage.bat"), "@echo off\nfastboot flash boot images\\boot.img\n");
            File.WriteAllText(Path.Combine(directory, "flash_all_lock.bat"), "@echo off\nfastboot flash userdata images\\userdata.img\nfastboot flashing lock\n");
            return fixture;
        }
        catch
        {
            fixture.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        var resolved = Path.GetFullPath(DirectoryPath);
        var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(temp, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetFileName(resolved).StartsWith("taocat-variant-fixture-", StringComparison.Ordinal))
            throw new InvalidOperationException("Unexpected fixture cleanup directory.");
        if (Directory.Exists(resolved)) Directory.Delete(resolved, true);
    }
}
