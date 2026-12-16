using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using RomExtractor.Services;

internal static class ArchiveBenchmark
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("--benchmark <new-work-directory> <label>");
        var root = Path.GetFullPath(args[0]);
        if (Directory.Exists(root)) throw new IOException("Benchmark requires a new directory.");
        Directory.CreateDirectory(root);
        var image = new byte[256 * 1024 * 1024 + 127];
        var random = new Random(20261201);
        // Mixed compressible metadata and incompressible image sections, not an all-zero speed claim.
        for (var i = 0; i < image.Length; i += 8192)
            random.NextBytes(image.AsSpan(i, Math.Min(4096, image.Length - i)));
        var hash = SHA256.HashData(image);
        var results = new List<object>();
        foreach (var suffix in new[] { "tar", "tgz", "zip" })
        {
            var archive = Path.Combine(root, "synthetic." + suffix);
            using (var file = File.Create(archive))
            {
                if (suffix == "zip")
                {
                    using var zip = new ZipArchive(file, ZipArchiveMode.Create, true);
                    using (var output = zip.CreateEntry("rom/images/super.img", CompressionLevel.Fastest).Open()) output.Write(image);
                    using var script = zip.CreateEntry("rom/flash_all.bat").Open(); script.Write("@echo synthetic fixture only"u8);
                }
                else
                {
                    using Stream stream = suffix == "tgz" ? new GZipStream(file, CompressionLevel.Fastest, true) : file;
                    using var tar = new TarWriter(stream, TarEntryFormat.Gnu, true);
                    tar.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, "rom/images/super.img") { DataStream = new MemoryStream(image, false) });
                    tar.WriteEntry(new GnuTarEntry(TarEntryType.RegularFile, "rom/flash_all.bat") { DataStream = new MemoryStream("@echo synthetic fixture only"u8.ToArray(), false) });
                }
            }
            for (var run = 0; run < 3; run++)
            {
                var destination = Path.Combine(root, suffix + "-" + run);
                var process = Process.GetCurrentProcess();
                var cpu = process.TotalProcessorTime;
                var allocated = GC.GetTotalAllocatedBytes(true);
                var clock = Stopwatch.StartNew();
                await ArchiveExtractor.ExtractFlashPackageAsync(archive, destination, _ => { }, null, default);
                clock.Stop();
                var cpuSeconds = (process.TotalProcessorTime - cpu).TotalSeconds;
                var allocatedMiB = (GC.GetTotalAllocatedBytes(true) - allocated) / 1048576.0;
                using (var input = File.OpenRead(Path.Combine(destination, "images/super.img")))
                    if (!SHA256.HashData(input).SequenceEqual(hash)) throw new InvalidDataException("Benchmark output hash mismatch.");
                var result = new { Label = args[1], Format = suffix, Run = run + 1, Bytes = image.LongLength,
                    Seconds = clock.Elapsed.TotalSeconds, MiBps = image.LongLength / 1048576.0 / clock.Elapsed.TotalSeconds,
                    CpuSeconds = cpuSeconds, AllocatedMiB = allocatedMiB, Sha256Verified = true };
                results.Add(result); Console.WriteLine(JsonSerializer.Serialize(result));
                Directory.Delete(destination, true); // Only the fixture directory created by this benchmark.
            }
            File.Delete(archive);
        }
        await File.WriteAllTextAsync(Path.Combine(root, "results.json"), JsonSerializer.Serialize(results, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }
}
