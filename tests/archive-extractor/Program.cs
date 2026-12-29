using System.Formats.Tar;
using System.IO.Compression;
using RomExtractor.Services;

if (args.FirstOrDefault() == "--benchmark") return await ArchiveBenchmark.RunAsync(args[1..]);

if (args.Length >= 3 && args[0] == "--real")
{
    var archive = Path.GetFullPath(args[1]);
    var destination = Path.GetFullPath(args[2]);
    if (Directory.Exists(destination)) throw new IOException("Use a new output directory.");
    var clock = System.Diagnostics.Stopwatch.StartNew();
    double last = -10;
    await ArchiveExtractor.ExtractAsync(archive, destination, p =>
    {
        if (p.Percent - last >= 2 || last < 0)
        {
            last = p.Percent;
            Console.WriteLine($"{p.Percent:F1}% written={p.WrittenBytes / 1073741824.0:F2}GiB speed={p.SpeedMBps:F1}MiB/s {p.CurrentFile}");
        }
    }, Console.WriteLine, CancellationToken.None);
    var scripts = Directory.GetFiles(destination, "flash_all*.bat", SearchOption.AllDirectories);
    if (scripts.Length == 0) throw new InvalidDataException("No actual flash_all scripts extracted.");
    Console.WriteLine($"PASS real ROM extraction in {clock.Elapsed.TotalSeconds:F1}s; files={Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length}; scripts={scripts.Length}");
    return 0;
}

var root = Path.Combine(Path.GetTempPath(), "taocat-archive-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
Console.WriteLine("Test output (retained): " + root);
int failures = 0;
async Task Check(string name, Func<Task> test)
{
    try { await test(); Console.WriteLine("PASS " + name); }
    catch (Exception ex) { failures++; Console.WriteLine("FAIL " + name + ": " + ex.GetType().Name + " " + ex.Message); }
}
string Archive(string name, TarEntryFormat format, bool gzip, params (string Name, byte[] Data)[] files)
{
    var path = Path.Combine(root, name);
    using var fs = File.Create(path);
    using Stream stream = gzip ? new GZipStream(fs, CompressionLevel.Fastest, leaveOpen: true) : fs;
    using var writer = new TarWriter(stream, format, leaveOpen: true);
    foreach (var (entryName, data) in files)
    {
        TarEntry entry = format switch
        {
            TarEntryFormat.V7 => new V7TarEntry(TarEntryType.V7RegularFile, entryName),
            TarEntryFormat.Gnu => new GnuTarEntry(TarEntryType.RegularFile, entryName),
            _ => new PaxTarEntry(TarEntryType.RegularFile, entryName)
        };
        entry.DataStream = new MemoryStream(data);
        writer.WriteEntry(entry);
    }
    return path;
}
Task Extract(string archive, string dest, CancellationToken ct = default) =>
    ArchiveExtractor.ExtractAsync(archive, dest, _ => { }, _ => { }, ct);
Task ExtractFlash(string archive, string dest, CancellationToken ct = default) =>
    ArchiveExtractor.ExtractFlashPackageAsync(archive, dest, _ => { }, _ => { }, ct);

if (args.Length == 2 && args[0] == "--published")
{
    var appDir = Path.GetFullPath(args[1]);
    System.Runtime.Loader.AssemblyLoadContext.Default.Resolving += (_, name) =>
    {
        var dll = Path.Combine(appDir, name.Name + ".dll");
        return File.Exists(dll) ? System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(dll) : null;
    };
    var assembly = System.Runtime.Loader.AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(appDir, "RomExtractor.dll"));
    var method = assembly.GetType("RomExtractor.Services.ArchiveExtractor", true)!.GetMethod("ExtractAsync")!;
    var callbackType = method.GetParameters()[2].ParameterType;
    var arg = System.Linq.Expressions.Expression.Parameter(callbackType.GenericTypeArguments[0]);
    var percentages = new List<double>();
    var record = System.Linq.Expressions.Expression.Call(System.Linq.Expressions.Expression.Constant(percentages), typeof(List<double>).GetMethod("Add")!, System.Linq.Expressions.Expression.Property(arg, "Percent"));
    var callback = System.Linq.Expressions.Expression.Lambda(callbackType, record, arg).Compile();
    var fixture = Archive("published-binary.tar", TarEntryFormat.Gnu, false, ("rom/images/super.img", new byte[1024]));
    var data = File.ReadAllBytes(fixture); Array.Clear(data, 124, 12); data[124] = 0x80; data[134] = 4;
    Array.Fill(data, (byte)' ', 148, 8);
    System.Text.Encoding.ASCII.GetBytes(Convert.ToString(data.Take(512).Sum(b => (int)b), 8).PadLeft(6, '0') + "\0 ").CopyTo(data, 148);
    File.WriteAllBytes(fixture, data);
    var dest = Path.Combine(root, "published");
    await (Task)method.Invoke(null, new object?[] { fixture, dest, callback, null, CancellationToken.None })!;
    if (new FileInfo(Path.Combine(dest, "rom/images/super.img")).Length != 1024) throw new Exception("Published extraction output mismatch.");
    if (percentages.Count == 0 || percentages[^1] != 100 || percentages.Take(percentages.Count - 1).Any(p => p >= 100)) throw new Exception("Published completion percentage invalid.");
    Console.WriteLine("PASS published obfuscated assembly: GNU binary-size entry, missing parent directories, final progress 100.");
    var flashMethod = assembly.GetType("RomExtractor.Services.ArchiveExtractor", true)!.GetMethod("ExtractFlashPackageAsync")!;
    var flashFixture = Archive("published-rom.tar.gz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "fastboot flash boot images/boot.img"u8.ToArray()), ("rom/images/boot.img", new byte[] { 3, 1, 4 }));
    var flashDest = Path.Combine(root, "published-rom");
    percentages.Clear();
    await (Task)flashMethod.Invoke(null, new object?[] { flashFixture, flashDest, callback, null, CancellationToken.None })!;
    if (!File.Exists(Path.Combine(flashDest, "flash_all.bat")) || !File.ReadAllBytes(Path.Combine(flashDest, "images/boot.img")).SequenceEqual(new byte[] { 3, 1, 4 }) || Directory.Exists(Path.Combine(flashDest, "rom"))) throw new Exception("Published flash package layout mismatch.");
    if (percentages.Count == 0 || percentages[^1] != 100 || percentages.Take(percentages.Count - 1).Any(p => p >= 100)) throw new Exception("Published flash package completion percentage invalid.");
    Console.WriteLine("PASS published obfuscated assembly: flash-package wrapper removed, relative image path intact, final progress 100.");
    return 0;
}

await Check("Supported archive suffixes and default directories remain consistent", () =>
{
    foreach (var suffix in new[] { ".tar.gz", ".tgz", ".tar", ".zip", ".7z", ".rar" })
    {
        var path = Path.Combine(root, "rom.name" + suffix.ToUpperInvariant());
        if (!ArchiveExtractor.IsSupported(path)) throw new Exception("Supported suffix rejected: " + suffix);
        if (ArchiveExtractor.DefaultDestDir(path) != Path.Combine(root, "rom.name")) throw new Exception("Incomplete suffix removal: " + suffix);
    }
    foreach (var name in new[] { "rom.gz", "rom.tar.gz.exe", "rom.zip.tmp", "rom.rar.001", "rom" })
        if (ArchiveExtractor.IsSupported(name)) throw new Exception("Unsupported suffix accepted: " + name);
    if (ArchiveExtractor.DefaultDestDir(Path.Combine(root, ".zip")) != Path.Combine(root, "extracted")) throw new Exception("Empty archive basename fallback missing.");
    return Task.CompletedTask;
});
await Check("V7 normal files without directory headers", async () =>
{
    var bytes = "echo genuine file contents\r\n"u8.ToArray();
    var file = Archive("v7.tgz", TarEntryFormat.V7, true, ("rom/flash_all.bat", bytes));
    var dest = Path.Combine(root, "v7");
    await Extract(file, dest);
    if (!File.Exists(Path.Combine(dest, "rom/flash_all.bat")) || !File.ReadAllBytes(Path.Combine(dest, "rom/flash_all.bat")).SequenceEqual(bytes)) throw new Exception("Valid V7 file skipped or corrupted.");
});
await Check("GNU small and large entries create missing parents", async () =>
{
    var bytes = new byte[17 * 1024 * 1024]; new Random(42).NextBytes(bytes);
    var file = Archive("gnu.tgz", TarEntryFormat.Gnu, true, ("rom/images/boot.img", bytes), ("rom/scripts/flash_all.bat", "script"u8.ToArray()));
    var dest = Path.Combine(root, "gnu");
    await Extract(file, dest);
    if (!File.ReadAllBytes(Path.Combine(dest, "rom/images/boot.img")).SequenceEqual(bytes)) throw new Exception("Large file mismatch.");
    if (!File.Exists(Path.Combine(dest, "rom/scripts/flash_all.bat"))) throw new Exception("Small file missing.");
});
foreach (var format in new[] { TarEntryFormat.V7, TarEntryFormat.Gnu, TarEntryFormat.Pax })
{
    await Check(format + " bulk payload preserves odd sizes, padding and following entries", async () =>
    {
        var random = new Random(215);
        var files = new[] { 0, 1, 511, 512, 513, 1048577, 17 * 1024 * 1024 + 129 }
            .Select(size => (Name: "rom/images/part-" + size, Data: new byte[size])).ToArray();
        foreach (var file in files) random.NextBytes(file.Data);
        var archive = Archive("bulk-" + format + ".tgz", format, true, files);
        var destination = Path.Combine(root, "bulk-" + format);
        await Extract(archive, destination);
        foreach (var file in files)
            if (!File.ReadAllBytes(Path.Combine(destination, file.Name)).SequenceEqual(file.Data))
                throw new Exception("Bulk data or tail padding mismatch at size " + file.Data.Length);
    });
}
foreach (var format in new[] { TarEntryFormat.Gnu, TarEntryFormat.Pax })
{
    await Check(format + " long names and skipped entries remain aligned before bulk data", async () =>
    {
        var name = "rom/" + new string('d', 55) + "/" + new string('f', 70) + ".img";
        var data = new byte[17 * 1024 * 1024 + 19]; new Random(217).NextBytes(data);
        var archive = Archive("bulk-long-" + format + ".tar", format, false,
            ("../escaped-bulk-file", new byte[1025]), (name, data), ("rom/after.txt", "aligned"u8.ToArray()));
        var destination = Path.Combine(root, "bulk-long-" + format);
        await Extract(archive, destination);
        if (!File.ReadAllBytes(Path.Combine(destination, name)).SequenceEqual(data) ||
            File.ReadAllText(Path.Combine(destination, "rom/after.txt")) != "aligned" || File.Exists(Path.Combine(root, "escaped-bulk-file")))
            throw new Exception("Metadata or skipped payload changed bulk boundaries.");
    });
}
await Check("Truncated bulk payload fails without completion", async () =>
{
    var archive = Archive("bulk-truncated.tar", TarEntryFormat.Gnu, false, ("rom/images/super.img", new byte[17 * 1024 * 1024]));
    using (var file = new FileStream(archive, FileMode.Open, FileAccess.Write)) file.SetLength(1024 * 1024 + 512);
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractAsync(archive, Path.Combine(root, "bulk-truncated"), p => reports.Add(p.Percent), null, default); throw new Exception("Truncated bulk data was accepted."); }
    catch (EndOfStreamException) { }
    if (reports.Any(p => p >= 100)) throw new Exception("Truncated bulk payload reported completion.");
});
await Check("GNU base-256 size above 8 GiB reaches the bulk reader without numeric overflow", async () =>
{
    var archive = Archive("bulk-huge-header.tar", TarEntryFormat.Gnu, false, ("rom/images/super.img", new byte[1]));
    var bytes = File.ReadAllBytes(archive);
    Array.Clear(bytes, 124, 12); bytes[124] = 0x80;
    var size = 9L * 1024 * 1024 * 1024;
    for (var index = 135; size > 0; index--, size >>= 8) bytes[index] = (byte)size;
    Array.Fill(bytes, (byte)' ', 148, 8);
    System.Text.Encoding.ASCII.GetBytes(Convert.ToString(bytes.Take(512).Sum(b => (int)b), 8).PadLeft(6, '0') + "\0 ").CopyTo(bytes, 148);
    File.WriteAllBytes(archive, bytes);
    try { await Extract(archive, Path.Combine(root, "bulk-huge-header")); throw new Exception("Synthetic huge header unexpectedly had real data."); }
    catch (EndOfStreamException) { /* Header parsed; deliberately absent payload was rejected without allocating 9 GiB. */ }
});
await Check("Bulk extraction still validates TAR header checksums", async () =>
{
    var archive = Archive("bulk-bad-checksum.tar", TarEntryFormat.Gnu, false, ("rom/test.bin", new byte[2048]));
    var bytes = File.ReadAllBytes(archive); bytes[0] ^= 1; File.WriteAllBytes(archive, bytes);
    try { await Extract(archive, Path.Combine(root, "bulk-bad-checksum")); throw new Exception("Bad TAR checksum was ignored."); }
    catch (ICSharpCode.SharpZipLib.Tar.TarException) { }
});
await Check("Cancellation during bulk extraction preserves the prior destination", async () =>
{
    var archive = Archive("bulk-cancel.tar", TarEntryFormat.Gnu, false,
        ("rom/flash_all.bat", "synthetic script"u8.ToArray()), ("rom/images/super.img", new byte[17 * 1024 * 1024 + 3]));
    var destination = Path.Combine(root, "bulk-cancel"); Directory.CreateDirectory(destination);
    File.WriteAllText(Path.Combine(destination, "keep.txt"), "existing");
    using var cancel = new CancellationTokenSource();
    var reports = new List<double>();
    try
    {
        await ArchiveExtractor.ExtractFlashPackageAsync(archive, destination, p =>
        { reports.Add(p.Percent); if (p.WrittenBytes >= 1048576) cancel.Cancel(); }, null, cancel.Token);
        throw new Exception("Bulk cancellation was ignored.");
    }
    catch (OperationCanceledException) { }
    if (reports.Any(p => p >= 100) || File.ReadAllText(Path.Combine(destination, "keep.txt")) != "existing" ||
        Directory.GetFileSystemEntries(destination).Length != 1) throw new Exception("Cancelled bulk extraction merged or retained partial output.");
});
await Check("Writer error surfaces promptly instead of waiting for full queue", async () =>
{
    var file = Archive("write-error.tar", TarEntryFormat.Pax, false, Enumerable.Range(0, 48).Select(i => ("blocked/file" + i, new byte[64])).ToArray());
    var dest = Path.Combine(root, "write-error"); Directory.CreateDirectory(dest); File.WriteAllText(Path.Combine(dest, "blocked"), "parent is a file");
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    try { await Extract(file, dest, cts.Token); throw new Exception("Write failure ignored."); }
    catch (OperationCanceledException) { throw new Exception("Write failure stalled until cancellation."); }
    catch (IOException) { }
});
await Check("Plain tar extracts with nested directories and zero-byte file", async () =>
{
    var file = Archive("plain.tar", TarEntryFormat.Pax, false, ("rom/images/empty.img", Array.Empty<byte>()));
    if (await ArchiveExtractor.EstimateExpandedSizeAsync(file, null, CancellationToken.None) != 0) throw new Exception("Zero-byte TAR estimate mismatch.");
    var dest = Path.Combine(root, "plain"); await Extract(file, dest);
    if (new FileInfo(Path.Combine(dest, "rom/images/empty.img")).Length != 0) throw new Exception("Empty file missing.");
});
await Check("TAR and TGZ metadata scan estimates exact regular-file output size", async () =>
{
    var files = new[] { ("rom/one.img", new byte[513]), ("rom/zero.img", Array.Empty<byte>()), ("rom/two.img", new byte[12345]) };
    foreach (var gzip in new[] { false, true })
    {
        var archive = Archive(gzip ? "estimate.tgz" : "estimate.tar", TarEntryFormat.Pax, gzip, files);
        var estimated = await ArchiveExtractor.EstimateExpandedSizeAsync(archive, null, CancellationToken.None);
        if (estimated != 513 + 12345) throw new Exception($"Expected 12858 bytes, got {estimated} (gzip={gzip}).");
    }
});
await Check("Archive without extractable files does not report success", async () =>
{
    var file = Archive("empty.tar", TarEntryFormat.Pax, false);
    try { await Extract(file, Path.Combine(root, "empty")); throw new Exception("Empty archive reported as success."); }
    catch (InvalidDataException) { }
});
await Check("Traversal entry cannot write outside destination", async () =>
{
    var file = Archive("traversal.tar", TarEntryFormat.Pax, false, ("../escape.txt", "escape"u8.ToArray()), ("rom/ok.txt", "ok"u8.ToArray()));
    await Extract(file, Path.Combine(root, "traversal"));
    if (File.Exists(Path.Combine(root, "escape.txt"))) throw new Exception("Escaped output root.");
});
await Check("Worker write failure wakes a blocked producer", async () =>
{
    var file = Archive("worker-error.tar", TarEntryFormat.Pax, false, Enumerable.Range(0, 48).Select(i => ("locked.bin", new byte[64])).ToArray());
    var dest = Path.Combine(root, "worker-error"); Directory.CreateDirectory(dest);
    using var locked = new FileStream(Path.Combine(dest, "locked.bin"), FileMode.Create, FileAccess.Write, FileShare.None);
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    try { await Extract(file, dest, cts.Token); throw new Exception("Worker failure ignored."); }
    catch (OperationCanceledException) { throw new Exception("Worker failure stalled until cancellation."); }
    catch (IOException) { }
});
await Check("GNU binary size encoding is decoded", async () =>
{
    var bytes = new byte[1024]; new Random(63).NextBytes(bytes);
    var file = Archive("binary-size.tar", TarEntryFormat.Gnu, false, ("rom/images/super.img", bytes));
    var tar = File.ReadAllBytes(file);
    Array.Clear(tar, 124, 12); tar[124] = 0x80; tar[134] = 4;
    Array.Fill(tar, (byte)' ', 148, 8);
    var sum = tar.Take(512).Sum(b => (int)b);
    System.Text.Encoding.ASCII.GetBytes(Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ").CopyTo(tar, 148);
    File.WriteAllBytes(file, tar);
    var dest = Path.Combine(root, "binary-size"); await Extract(file, dest);
    if (!File.ReadAllBytes(Path.Combine(dest, "rom/images/super.img")).SequenceEqual(bytes)) throw new Exception("GNU binary-size entry corrupted.");
});
await Check("100 percent only after all files finish writing", async () =>
{
    var bytes = new byte[4096]; new Random(12).NextBytes(bytes);
    var file = Archive("completion.tgz", TarEntryFormat.Gnu, true, Enumerable.Range(0, 24).Select(i => ("rom/part" + i, bytes)).ToArray());
    var dest = Path.Combine(root, "completion");
    var reports = new List<ArchiveExtractor.ProgressInfo>();
    var premature = false;
    await ArchiveExtractor.ExtractAsync(file, dest, p =>
    {
        reports.Add(p);
        if (p.Percent == 100 && (Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Length != 24 ||
            Directory.GetFiles(dest, "*", SearchOption.AllDirectories).Any(f => new FileInfo(f).Length != bytes.Length)))
            premature = true;
    }, null, CancellationToken.None);
    if (premature || reports.Count == 0 || reports[^1].Percent != 100 || reports[^1].EtaSeconds != 0 ||
        reports[^1].WrittenBytes != 24L * bytes.Length || reports.Take(reports.Count - 1).Any(p => p.Percent >= 100))
        throw new Exception("Invalid completion progress.");
});
await Check("Failed and cancelled jobs never report 100 percent", async () =>
{
    var file = Archive("failure-progress.tar", TarEntryFormat.Pax, false);
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractAsync(file, Path.Combine(root, "failure-progress"), p => reports.Add(p.Percent), null, CancellationToken.None); }
    catch (InvalidDataException) { }
    using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
    try { await ArchiveExtractor.ExtractAsync(file, Path.Combine(root, "cancelled-progress"), p => reports.Add(p.Percent), null, cancelled.Token); }
    catch (OperationCanceledException) { }
    if (reports.Any(p => p >= 100)) throw new Exception("Unsuccessful job reported completion.");
});

foreach (var extension in new[] { ".tgz", ".tar.gz" })
{
    await Check("Flash package removes one ROM wrapper from " + extension, async () =>
    {
        var script = "@echo off\r\nfastboot flash boot \"%~dp0images\\boot.img\"\r\n"u8.ToArray();
        var image = new byte[] { 1, 2, 3, 4, 5 };
        var file = Archive("wrapped" + extension, TarEntryFormat.Gnu, true, ("rom/flash_all.bat", script), ("rom/images/boot.img", image), ("rom/images/sub/keep.bin", new byte[] { 6 }));
        var dest = Path.Combine(root, "wrapped-" + extension.Replace('.', '-'));
        var reports = new List<ArchiveExtractor.ProgressInfo>();
        var premature = false;
        await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p =>
        {
            reports.Add(p);
            if (p.Percent == 100 && (!File.Exists(Path.Combine(dest, "flash_all.bat")) || !File.Exists(Path.Combine(dest, "images/boot.img")) || Directory.Exists(Path.Combine(dest, "rom")))) premature = true;
        }, null, CancellationToken.None);
        if (!File.ReadAllBytes(Path.Combine(dest, "flash_all.bat")).SequenceEqual(script) || !File.ReadAllBytes(Path.Combine(dest, "images/boot.img")).SequenceEqual(image)) throw new Exception("ROM script or image changed.");
        if (!File.Exists(Path.Combine(dest, "images/sub/keep.bin"))) throw new Exception("Relative image subtree was flattened.");
        if (!Directory.GetFileSystemEntries(dest).Select(Path.GetFileName).OrderBy(n => n).SequenceEqual(new[] { "flash_all.bat", "images" })) throw new Exception("Wrapper or staging directory remains.");
        if (premature || reports.Count == 0 || reports[^1].Percent != 100 || reports.Take(reports.Count - 1).Any(p => p.Percent >= 100)) throw new Exception("Completion was reported before layout normalization.");
    });
}
await Check("Flash package already at archive root keeps relative paths", async () =>
{
    var script = "fastboot flash boot images/boot.img"u8.ToArray();
    var file = Archive("root-rom.tar.gz", TarEntryFormat.Pax, true, ("flash_all.bat", script), ("images/boot.img", new byte[] { 7 }));
    var dest = Path.Combine(root, "root-rom");
    await ExtractFlash(file, dest);
    if (!File.ReadAllBytes(Path.Combine(dest, "flash_all.bat")).SequenceEqual(script) || !File.Exists(Path.Combine(dest, "images/boot.img"))) throw new Exception("Root ROM layout was changed.");
});
await Check("Root readme with a ROM directory prevents wrapper removal", async () =>
{
    var file = Archive("mixed-root.tgz", TarEntryFormat.Gnu, true, ("readme.txt", "keep"u8.ToArray()), ("rom/flash_all.bat", "script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 8 }));
    var dest = Path.Combine(root, "mixed-root");
    await ExtractFlash(file, dest);
    if (!File.Exists(Path.Combine(dest, "readme.txt")) || !File.Exists(Path.Combine(dest, "rom/flash_all.bat")) || File.Exists(Path.Combine(dest, "flash_all.bat"))) throw new Exception("Mixed archive roots were flattened.");
});
await Check("Multiple top-level ROMs are not combined", async () =>
{
    var file = Archive("multiple-roms.tar", TarEntryFormat.Pax, false, ("rom-a/flash_all.bat", "a"u8.ToArray()), ("rom-a/images/boot.img", new byte[] { 1 }), ("rom-b/flash_all.bat", "b"u8.ToArray()), ("rom-b/images/boot.img", new byte[] { 2 }));
    var dest = Path.Combine(root, "multiple-roms");
    await ExtractFlash(file, dest);
    if (!File.Exists(Path.Combine(dest, "rom-a/flash_all.bat")) || !File.Exists(Path.Combine(dest, "rom-b/flash_all.bat")) || File.Exists(Path.Combine(dest, "flash_all.bat"))) throw new Exception("Distinct ROM roots were combined.");
});
await Check("A directory without a direct flash script retains its wrapper", async () =>
{
    var file = Archive("images-only.tgz", TarEntryFormat.V7, true, ("rom/images/boot.img", new byte[] { 9 }));
    var dest = Path.Combine(root, "images-only");
    await ExtractFlash(file, dest);
    if (!File.Exists(Path.Combine(dest, "rom/images/boot.img")) || Directory.Exists(Path.Combine(dest, "images"))) throw new Exception("A non-ROM wrapper was removed.");
});
await Check("Normalization does not recursively remove nested wrappers", async () =>
{
    var file = Archive("deep-wrapper.tar.gz", TarEntryFormat.Gnu, true, ("outer/rom/flash_all.bat", "script"u8.ToArray()), ("outer/rom/images/boot.img", new byte[] { 3 }));
    var dest = Path.Combine(root, "deep-wrapper");
    await ExtractFlash(file, dest);
    if (!File.Exists(Path.Combine(dest, "outer/rom/flash_all.bat")) || File.Exists(Path.Combine(dest, "flash_all.bat"))) throw new Exception("Nested package layout was inferred recursively.");
});
await Check("Wrapper detection accepts a direct script without directory headers", async () =>
{
    var file = Archive("script-only.tgz", TarEntryFormat.V7, true, ("rom/flash_all_custom.bat", "script"u8.ToArray()));
    var dest = Path.Combine(root, "script-only");
    await ExtractFlash(file, dest);
    if (!File.Exists(Path.Combine(dest, "flash_all_custom.bat")) || Directory.Exists(Path.Combine(dest, "rom"))) throw new Exception("A unique script wrapper was not removed.");
});
await Check("Flash extraction preserves old unrelated files and old wrapper contents", async () =>
{
    var file = Archive("existing-rom.tar.gz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "new script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 4, 5, 6 }));
    var dest = Path.Combine(root, "existing-rom");
    Directory.CreateDirectory(Path.Combine(dest, "images"));
    Directory.CreateDirectory(Path.Combine(dest, "rom"));
    File.WriteAllText(Path.Combine(dest, "keep.txt"), "unrelated root file");
    File.WriteAllText(Path.Combine(dest, "rom/keep.txt"), "unrelated old wrapper file");
    File.WriteAllText(Path.Combine(dest, "images/extra.img"), "unrelated image");
    File.WriteAllText(Path.Combine(dest, "flash_all.bat"), "old script");
    File.WriteAllBytes(Path.Combine(dest, "images/boot.img"), new byte[] { 0 });
    await ExtractFlash(file, dest);
    if (File.ReadAllText(Path.Combine(dest, "keep.txt")) != "unrelated root file" || File.ReadAllText(Path.Combine(dest, "rom/keep.txt")) != "unrelated old wrapper file" || File.ReadAllText(Path.Combine(dest, "images/extra.img")) != "unrelated image") throw new Exception("An unrelated target entry was changed or moved.");
    if (File.ReadAllText(Path.Combine(dest, "flash_all.bat")) != "new script" || !File.ReadAllBytes(Path.Combine(dest, "images/boot.img")).SequenceEqual(new byte[] { 4, 5, 6 })) throw new Exception("Matching ROM files were not overwritten.");
    if (File.Exists(Path.Combine(dest, "rom/flash_all.bat"))) throw new Exception("Old wrapper contents affected detection of this archive.");
});
await Check("Target file blocking a ROM directory fails before overwriting any file", async () =>
{
    var file = Archive("directory-conflict.tgz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "new script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 6 }));
    var dest = Path.Combine(root, "directory-conflict");
    Directory.CreateDirectory(dest);
    File.WriteAllText(Path.Combine(dest, "flash_all.bat"), "old script");
    File.WriteAllText(Path.Combine(dest, "images"), "existing file");
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => reports.Add(p.Percent), null, CancellationToken.None); throw new Exception("Type conflict was ignored."); }
    catch (IOException) { }
    if (File.ReadAllText(Path.Combine(dest, "flash_all.bat")) != "old script" || File.ReadAllText(Path.Combine(dest, "images")) != "existing file") throw new Exception("Type conflict modified old content before preflight completed.");
    if (reports.Any(p => p >= 100)) throw new Exception("Type conflict reported completion.");
});
await Check("Target directory blocking a ROM file leaves old files intact", async () =>
{
    var file = Archive("file-conflict.tar.gz", TarEntryFormat.Gnu, true, ("rom/images/boot.img", new byte[] { 5 }), ("rom/flash_all.bat", "new script"u8.ToArray()));
    var dest = Path.Combine(root, "file-conflict");
    Directory.CreateDirectory(Path.Combine(dest, "flash_all.bat"));
    Directory.CreateDirectory(Path.Combine(dest, "images"));
    File.WriteAllText(Path.Combine(dest, "flash_all.bat/keep.txt"), "keep directory");
    File.WriteAllBytes(Path.Combine(dest, "images/boot.img"), new byte[] { 0 });
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => reports.Add(p.Percent), null, CancellationToken.None); throw new Exception("File conflict was ignored."); }
    catch (IOException) { }
    if (File.ReadAllText(Path.Combine(dest, "flash_all.bat/keep.txt")) != "keep directory" || !File.ReadAllBytes(Path.Combine(dest, "images/boot.img")).SequenceEqual(new byte[] { 0 })) throw new Exception("File conflict modified old content.");
    if (reports.Any(p => p >= 100)) throw new Exception("File conflict reported completion.");
});
await Check("A cancelled flash extraction never reports completion", async () =>
{
    var file = Archive("cancelled-rom.tgz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 1 }));
    var dest = Path.Combine(root, "cancelled-rom");
    Directory.CreateDirectory(dest);
    File.WriteAllText(Path.Combine(dest, "keep.txt"), "keep");
    var reports = new List<double>();
    using var cts = new CancellationTokenSource(); cts.Cancel();
    try { await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => reports.Add(p.Percent), null, cts.Token); throw new Exception("Cancellation was ignored."); }
    catch (OperationCanceledException) { }
    if (reports.Any(p => p >= 100) || File.Exists(Path.Combine(dest, "flash_all.bat")) || File.ReadAllText(Path.Combine(dest, "keep.txt")) != "keep") throw new Exception("Cancelled extraction changed final ROM content or reported completion.");
});
await Check("Cancellation after decompression prevents final completion", async () =>
{
    var file = Archive("cancel-before-merge.tar.gz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 1 }));
    var dest = Path.Combine(root, "cancel-before-merge");
    var reports = new List<double>();
    using var cts = new CancellationTokenSource();
    try
    {
        await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => { reports.Add(p.Percent); if (p.Percent >= 99) cts.Cancel(); }, null, cts.Token);
        throw new Exception("Cancellation before merge was ignored.");
    }
    catch (OperationCanceledException) { }
    if (reports.Any(p => p >= 100)) throw new Exception("Cancellation during normalization reported completion.");
});
await Check("Failed flash extraction never reports completion", async () =>
{
    var file = Archive("empty-rom.tgz", TarEntryFormat.Gnu, true);
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractFlashPackageAsync(file, Path.Combine(root, "empty-rom"), p => reports.Add(p.Percent), null, CancellationToken.None); throw new Exception("Empty flash package succeeded."); }
    catch (InvalidDataException) { }
    if (reports.Any(p => p >= 100)) throw new Exception("Invalid flash package reported completion.");
});
await Check("A locked final ROM file surfaces a write failure without completion", async () =>
{
    var file = Archive("locked-rom.tgz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "new script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 2, 3 }));
    var dest = Path.Combine(root, "locked-rom");
    Directory.CreateDirectory(dest);
    var scriptPath = Path.Combine(dest, "flash_all.bat");
    File.WriteAllText(scriptPath, "old script");
    var reports = new List<double>();
    using (var locked = new FileStream(scriptPath, FileMode.Open, FileAccess.Read, FileShare.None))
    {
        try { await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => reports.Add(p.Percent), null, CancellationToken.None); throw new Exception("Locked target file was silently replaced."); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    if (File.ReadAllText(scriptPath) != "old script" || reports.Any(p => p >= 100)) throw new Exception("Failed write changed a locked file or reported completion.");
});
await Check("Flash extraction does not follow an existing target directory link", async () =>
{
    var file = Archive("linked-target.tgz", TarEntryFormat.Gnu, true, ("rom/flash_all.bat", "script"u8.ToArray()), ("rom/images/boot.img", new byte[] { 9 }));
    var dest = Path.Combine(root, "linked-target");
    var outside = Path.Combine(root, "link-destination");
    Directory.CreateDirectory(dest); Directory.CreateDirectory(outside);
    File.WriteAllText(Path.Combine(outside, "keep.txt"), "outside sentinel");
    try { Directory.CreateSymbolicLink(Path.Combine(dest, "images"), outside); }
    catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException) { Console.WriteLine("SKIP target link fixture: " + ex.GetType().Name); return; }
    var reports = new List<double>();
    try { await ArchiveExtractor.ExtractFlashPackageAsync(file, dest, p => reports.Add(p.Percent), null, CancellationToken.None); throw new Exception("Target link was followed."); }
    catch (IOException) { }
    if (File.Exists(Path.Combine(outside, "boot.img")) || File.ReadAllText(Path.Combine(outside, "keep.txt")) != "outside sentinel" || reports.Any(p => p >= 100)) throw new Exception("Target link modified outside data or reported completion.");
});
Console.WriteLine($"Result: {failures} failed");
return failures == 0 ? 0 : 1;
