using System.Security.Cryptography;
using System.Text;
using ICSharpCode.SharpZipLib.Checksum;
using ICSharpCode.SharpZipLib.Zip;
using RomExtractor.Services;

PublishedExtractor? published = null;
if (args.Length > 0)
{
    if (args.Length != 2 || args[0] != "--published")
        throw new ArgumentException("Usage: archive-formats [--published <app-directory>]");
    published = new PublishedExtractor(args[1]);
    Console.WriteLine("Testing published implementation: " + Path.GetFullPath(args[1]));
}

const string FixturePassword = "fixture-pass-2026";
const string RarPassword = "test";
const string WrongPassword = "incorrect-fixture-password";
const string UnicodeFixturePassword = "\u6d4b\u8bd5\u5bc6\u7801!#2026";
var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
var root = Path.Combine(Path.GetTempPath(), "taocat-format-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var passed = 0;
var failures = new List<string>();
var rom = new Dictionary<string, byte[]>(StringComparer.Ordinal)
{
    ["rom/flash_all.bat"] = Encoding.UTF8.GetBytes("@echo fixture only\n"),
    ["rom/images/boot.img"] = Encoding.UTF8.GetBytes("This is a test image, not a device image.\n"),
    ["rom/notes.txt"] = Encoding.UTF8.GetBytes("This archive fixture is used only by automated tests.\n")
};
var fixedHashes = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["plain.7z"] = "ABBC750850843789E921E5124DFD27C546886619689AA00B0F6F4E32AC2BC545",
    ["encrypted-data.7z"] = "429002CAAF7453D5291F892BB76CCC784B2F2CDF759D9381399DFF8BF90CE96D",
    ["encrypted-headers.7z"] = "60F162E2C54F30E15563FBF9553C4F2EEDCA6C9CAD1C2B65586BCD8AAF16B6E1",
    ["Rar.rar"] = "60DB161DE57DC59AA12E0C45B1B70D78904DA3D104E74748972AC38643F12802",
    ["Rar.encrypted_filesOnly.rar"] = "52C0D575E01750AE643C65866B5E06E67773A0AED5EDEA6B2B04E7DE14A784A2",
    ["Rar.encrypted_filesAndHeader.rar"] = "3944A0CF36758D042C238DACAE56A4FA494B6F790C4F0DD719D9A47B7C845202",
    ["Rar5.encrypted_filesOnly.rar"] = "E5FB06AF812633B246430F029A051CC462D00180A0DF455A798644DECCDC7D07",
    ["Rar5.encrypted_filesAndHeader.rar"] = "63FC4B5576F7482311E950155607E171696588881BDD277C8C099EFD2F98B6E2"
};

void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
bool IsPasswordError(Exception error) => published?.IsPasswordError(error) ?? error is ArchivePasswordException;
Task Extract(string path, string destination, string? password, Action<ArchiveExtractor.ProgressInfo> progress,
    Action<string>? log, CancellationToken cancellation, bool flashPackage = false, bool legacy = false)
{
    if (published is not null)
        return published.ExtractAsync(path, destination, password, progress, log, cancellation, flashPackage, legacy);
    if (legacy) return ArchiveExtractor.ExtractFlashPackageAsync(path, destination, progress, log, cancellation);
    return flashPackage
        ? ArchiveExtractor.ExtractFlashPackageWithPasswordAsync(path, destination, password, progress, log, cancellation)
        : MultiFormatArchiveExtractor.ExtractAsync(path, destination, password, progress, log, cancellation);
}
string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
async Task Check(string name, Func<Task> test)
{
    try { await test(); passed++; Console.WriteLine("PASS " + name); }
    catch (Exception ex)
    {
        failures.Add(name + ": " + ex.GetType().Name + " " + ex.Message);
        Console.WriteLine("FAIL " + failures[^1]);
    }
}
void VerifyRom(string destination, bool flattened = false)
{
    var files = Directory.GetFiles(destination, "*", SearchOption.AllDirectories);
    Assert(files.Length == rom.Count, "Unexpected extracted ROM file count.");
    foreach (var (name, bytes) in rom)
    {
        var relative = flattened ? name[4..] : name;
        var path = Path.Combine(destination, relative);
        Assert(File.Exists(path), "Missing expected output: " + relative);
        Assert(Hash(path) == Convert.ToHexString(SHA256.HashData(bytes)), "Output hash mismatch: " + relative);
    }
}
void VerifyRar(string destination)
{
    var expected = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["exe/test.exe"] = "8557928804F57ECC340B3BB38B095A3607474EC8DEB0076F316FCFE02B562106",
        ["jpg/test.jpg"] = "B251C7501FB0F55DD4A92FEABE0A6F5733BC40A02679498155FAE9B30138FC53",
        ["\u0442\u0435\u0441\u0442.txt"] = "4D581D93D369F6E1C9B295FF38D82DABD577F927DFAF0C35818C015C85E322D9"
    };
    Assert(Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == expected.Count, "Unexpected RAR output count.");
    foreach (var (name, hash) in expected)
        Assert(File.Exists(Path.Combine(destination, name)) && Hash(Path.Combine(destination, name)) == hash, "RAR output hash mismatch: " + name);
}
void VerifyCompletion(List<ArchiveExtractor.ProgressInfo> progress)
{
    Assert(progress.Count > 0 && progress[^1].Percent == 100, "Successful extraction did not report completion.");
    Assert(progress.Take(progress.Count - 1).All(p => p.Percent < 100), "Completion was reported before the final callback.");
    Assert(progress.Zip(progress.Skip(1)).All(p => p.First.Percent <= p.Second.Percent), "Progress moved backwards.");
}
void VerifyNoPasswordLeak(IEnumerable<string> logs, Exception? error = null)
{
    var text = string.Join("\n", logs) + error?.Message;
    foreach (var secret in new[] { FixturePassword, WrongPassword, UnicodeFixturePassword })
        Assert(!text.Contains(secret, StringComparison.Ordinal), "A fixture password leaked into log/error output.");
}
string CreateZip(string name, IReadOnlyDictionary<string, byte[]> files, string? password = null, bool aes = false, bool stored = false)
{
    var path = Path.Combine(root, name);
    using var stream = new ZipOutputStream(File.Create(path));
    stream.SetLevel(stored ? 0 : 6);
    if (password is not null) stream.Password = password;
    foreach (var (entryName, bytes) in files)
    {
        var entry = new ZipEntry(entryName) { DateTime = new DateTime(2020, 1, 1), Size = bytes.Length, IsUnicodeText = true };
        if (aes) entry.AESKeySize = 256;
        if (stored)
        {
            var crc = new Crc32(); crc.Update(bytes);
            entry.CompressionMethod = CompressionMethod.Stored;
            entry.Crc = crc.Value;
        }
        stream.PutNextEntry(entry);
        stream.Write(bytes);
        stream.CloseEntry();
    }
    stream.Finish();
    return path;
}
string CreateDescriptorZip(string name, IReadOnlyDictionary<string, byte[]> files)
{
    var path = Path.Combine(root, name);
    using var output = File.Create(path);
    using var forward = new ForwardOnlyOutput(output);
    using var zip = new System.IO.Compression.ZipArchive(forward, System.IO.Compression.ZipArchiveMode.Create, true);
    foreach (var (entryName, bytes) in files)
    { using var entry = zip.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Fastest).Open(); entry.Write(bytes); }
    return path;
}
async Task ExtractAndVerify(string path, string? password, string testName, Action<string> verify, bool flashPackage = false)
{
    var destination = Path.Combine(root, testName);
    var progress = new List<ArchiveExtractor.ProgressInfo>();
    var logs = new List<string>();
    var completedTooSoon = false;
    void OnProgress(ArchiveExtractor.ProgressInfo info)
    {
        progress.Add(info);
        if (info.Percent == 100)
        {
            try { verify(destination); }
            catch { completedTooSoon = true; }
        }
    }
    await Extract(path, destination, password, OnProgress, logs.Add, CancellationToken.None, flashPackage);
    verify(destination);
    VerifyCompletion(progress);
    var writtenBytes = Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Sum(file => new FileInfo(file).Length);
    Assert(progress[^1].WrittenBytes == writtenBytes, "Reported output bytes do not match the extracted file sizes.");
    VerifyNoPasswordLeak(logs);
    Assert(!completedTooSoon, "Completion callback ran before outputs were complete.");
    Assert(!Directory.EnumerateDirectories(destination, ".taocat-extract-*").Any(), "Staging directory remained after success.");
}
async Task<Exception> ExpectFailure(string path, string? password, string testName, CancellationToken ct = default, bool flashPackage = false)
{
    var progress = new List<ArchiveExtractor.ProgressInfo>();
    var logs = new List<string>();
    var destination = Path.Combine(root, testName);
    Exception? caught = null;
    try
    {
        await Extract(path, destination, password, progress.Add, logs.Add, ct, flashPackage);
    }
    catch (Exception ex) { caught = ex; }
    Assert(caught is not null, "Extraction unexpectedly succeeded.");
    Assert(progress.All(p => p.Percent < 100), "Failed/cancelled extraction reported completion.");
    VerifyNoPasswordLeak(logs, caught);
    if (password is not null && !IsPasswordError(caught!))
        Console.WriteLine("INFO failure classification for " + testName + ": " + caught!.GetType().FullName + " " + caught.Message);
    if (flashPackage && Directory.Exists(destination))
        Assert(!Directory.EnumerateDirectories(destination, ".taocat-extract-*").Any(), "Failed extraction left a staging directory.");
    return caught!;
}

try
{
    await Check("fixture hashes are pinned", () =>
    {
        foreach (var (name, hash) in fixedHashes)
            Assert(File.Exists(Path.Combine(fixtures, name)) && Hash(Path.Combine(fixtures, name)) == hash, "Fixture changed: " + name);
        return Task.CompletedTask;
    });

    var plainZip = CreateZip("plain.zip", rom);
    var zipCrypto = CreateZip("zipcrypto.zip", rom, FixturePassword);
    var aesZip = CreateZip("aes.zip", rom, FixturePassword, aes: true);
    var unicodeAesZip = CreateZip("unicode-aes.zip", rom, UnicodeFixturePassword, aes: true);
    foreach (var (name, path, password) in new[]
    {
        ("ZIP plain", plainZip, (string?)null),
        ("ZIP ZipCrypto", zipCrypto, FixturePassword),
        ("ZIP AES256", aesZip, FixturePassword),
        ("ZIP AES256 Unicode password", unicodeAesZip, UnicodeFixturePassword),
        ("7z plain", Path.Combine(fixtures, "plain.7z"), (string?)null),
        ("7z encrypted data", Path.Combine(fixtures, "encrypted-data.7z"), FixturePassword),
        ("7z encrypted names", Path.Combine(fixtures, "encrypted-headers.7z"), FixturePassword)
    })
    {
        var caseName = name.Replace(' ', '-');
        await Check(name + " output hashes", () => ExtractAndVerify(path, password, caseName, dest => VerifyRom(dest)));
        if (password is not null)
        {
            await Check(name + " missing password", async () => Assert(IsPasswordError(await ExpectFailure(path, null, caseName + "-missing")), "Missing password did not use ArchivePasswordException."));
            await Check(name + " wrong password", async () => Assert(IsPasswordError(await ExpectFailure(path, WrongPassword, caseName + "-wrong")), "Wrong password did not use ArchivePasswordException."));
        }
    }

    foreach (var name in new[] { "Rar.rar", "Rar.encrypted_filesOnly.rar", "Rar.encrypted_filesAndHeader.rar", "Rar5.encrypted_filesOnly.rar", "Rar5.encrypted_filesAndHeader.rar" })
    {
        var path = Path.Combine(fixtures, name);
        var encrypted = name.Contains("encrypted", StringComparison.OrdinalIgnoreCase);
        await Check(name + " output hashes", () => ExtractAndVerify(path, encrypted ? RarPassword : null, name + "-output", VerifyRar));
        if (encrypted)
        {
            await Check(name + " missing password", async () => Assert(IsPasswordError(await ExpectFailure(path, null, name + "-missing")), "Missing RAR password did not use ArchivePasswordException."));
            await Check(name + " wrong password", async () => Assert(IsPasswordError(await ExpectFailure(path, WrongPassword, name + "-wrong")), "Wrong RAR password did not use ArchivePasswordException."));
        }
    }

    await Check("ZIP flash package removes one ROM wrapper", () => ExtractAndVerify(plainZip, null, "flash-zip", dest => VerifyRom(dest, flattened: true), flashPackage: true));
    await Check("legacy five-parameter flash API dispatches ZIP", async () =>
    {
        var destination = Path.Combine(root, "flash-legacy-zip");
        var reports = new List<ArchiveExtractor.ProgressInfo>();
        await Extract(plainZip, destination, null, reports.Add, null, CancellationToken.None, flashPackage: true, legacy: true);
        VerifyRom(destination, flattened: true);
        VerifyCompletion(reports);
    });
    await Check("AES ZIP flash package accepts password and removes wrapper", () => ExtractAndVerify(aesZip, FixturePassword, "flash-aes", dest => VerifyRom(dest, flattened: true), flashPackage: true));
    await Check("Unicode AES ZIP flash package accepts password", () => ExtractAndVerify(unicodeAesZip, UnicodeFixturePassword, "flash-unicode-aes", dest => VerifyRom(dest, flattened: true), flashPackage: true));
    await Check("7z encrypted names flash package removes wrapper", () => ExtractAndVerify(Path.Combine(fixtures, "encrypted-headers.7z"), FixturePassword, "flash-7z", dest => VerifyRom(dest, flattened: true), flashPackage: true));
    await Check("wrong-password flash package preserves existing files", async () =>
    {
        var destination = Path.Combine(root, "flash-password-failure");
        Directory.CreateDirectory(destination);
        var existing = Path.Combine(destination, "boot.img");
        File.WriteAllText(existing, "existing data");
        Assert(IsPasswordError(await ExpectFailure(aesZip, WrongPassword, "flash-password-failure", flashPackage: true)), "Wrong main-flow password was not distinguished.");
        Assert(File.ReadAllText(existing) == "existing data" && Directory.GetFiles(destination).Length == 1, "Failed password changed existing files.");
    });
    await Check("flash package retries the same destination after a wrong password", async () =>
    {
        const string testName = "flash-password-retry";
        Assert(IsPasswordError(await ExpectFailure(aesZip, WrongPassword, testName, flashPackage: true)), "Retry setup did not reject the wrong password.");
        await ExtractAndVerify(aesZip, FixturePassword, testName, dest => VerifyRom(dest, flattened: true), flashPackage: true);
    });
    await Check("pre-cancelled ZIP has no completion", async () =>
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert(await ExpectFailure(plainZip, null, "cancelled-zip", cts.Token) is OperationCanceledException, "Cancellation was not preserved.");
    });
    await Check("pre-cancelled flash package has no completion", async () =>
    {
        using var cts = new CancellationTokenSource(); cts.Cancel();
        Assert(await ExpectFailure(plainZip, null, "cancelled-flash", cts.Token, flashPackage: true) is OperationCanceledException, "Main-flow cancellation was not preserved.");
    });
    await Check("cancellation before final merge preserves destination", async () =>
    {
        var destination = Path.Combine(root, "cancelled-merge"); Directory.CreateDirectory(destination);
        var existing = Path.Combine(destination, "notes.txt"); File.WriteAllText(existing, "keep existing");
        var reports = new List<ArchiveExtractor.ProgressInfo>();
        using var cts = new CancellationTokenSource();
        Exception? error = null;
        try
        {
            await Extract(plainZip, destination, null, info =>
            {
                reports.Add(info);
                if (info.Percent >= 99.9) cts.Cancel();
            }, null, cts.Token, flashPackage: true);
        }
        catch (Exception ex) { error = ex; }
        Assert(error is OperationCanceledException, "Cancellation before merge was not preserved.");
        Assert(reports.All(info => info.Percent < 100), "Cancelled merge reported completion.");
        Assert(File.ReadAllText(existing) == "keep existing" && Directory.GetFiles(destination).Length == 1, "Cancelled merge changed existing destination files.");
        Assert(!Directory.GetDirectories(destination).Any(), "Cancelled merge left staging or extracted directories.");
    });
    await Check("Cancellation during accelerated Deflate preserves the prior destination", async () =>
    {
        var payload = new byte[4 * 1024 * 1024 + 129]; new Random(616).NextBytes(payload);
        var path = CreateZip("cancel-deflate.zip", new Dictionary<string, byte[]> { ["rom/images/super.img"] = payload });
        var destination = Path.Combine(root, "cancel-deflate-output"); Directory.CreateDirectory(destination);
        var existing = Path.Combine(destination, "keep.txt"); File.WriteAllText(existing, "keep existing");
        var reports = new List<ArchiveExtractor.ProgressInfo>();
        using var cts = new CancellationTokenSource();
        Exception? error = null;
        try
        {
            await Extract(path, destination, null, info =>
            {
                reports.Add(info);
                if (info.WrittenBytes > 0 && info.WrittenBytes < payload.Length) cts.Cancel();
            }, null, cts.Token, flashPackage: true);
        }
        catch (Exception ex) { error = ex; }
        Assert(cts.IsCancellationRequested && error is OperationCanceledException, "In-flight Deflate cancellation was not preserved.");
        Assert(reports.All(info => info.Percent < 100), "Cancelled Deflate reported completion.");
        Assert(File.ReadAllText(existing) == "keep existing" && Directory.GetFiles(destination).Length == 1, "Cancelled Deflate changed existing files.");
        Assert(!Directory.GetDirectories(destination).Any(), "Cancelled Deflate left staging or extracted directories.");
    });
    await Check("malformed ZIP is not a password error and has no completion", async () =>
    {
        var path = Path.Combine(root, "broken.zip"); File.WriteAllBytes(path, "PK-not-an-archive"u8.ToArray());
        Assert(!IsPasswordError(await ExpectFailure(path, null, "broken-output")), "Ordinary malformed ZIP was called a password error.");
        Assert(!IsPasswordError(await ExpectFailure(path, WrongPassword, "broken-output-with-password")), "Supplying a password changed a malformed plain ZIP into a password error.");
    });
    await Check("truncated RAR has no completion", async () =>
    {
        var path = Path.Combine(root, "truncated.rar");
        File.WriteAllBytes(path, File.ReadAllBytes(Path.Combine(fixtures, "Rar.rar"))[..4096]);
        Assert(!IsPasswordError(await ExpectFailure(path, null, "truncated-output")), "Ordinary truncated RAR was called a password error.");
        Assert(!IsPasswordError(await ExpectFailure(path, WrongPassword, "truncated-output-with-password")), "Supplying a password changed a truncated plain RAR into a password error.");
    });
    await Check("ZIP payload CRC failure has no completion", async () =>
    {
        var path = CreateZip("corrupt-payload.zip", rom, stored: true);
        var bytes = File.ReadAllBytes(path);
        var offset = bytes.AsSpan().IndexOf(rom["rom/images/boot.img"]);
        Assert(offset >= 0, "Stored ZIP fixture payload was not found.");
        bytes[offset] ^= 0x5a; File.WriteAllBytes(path, bytes);
        Assert(!IsPasswordError(await ExpectFailure(path, null, "corrupt-payload-output")), "Plain ZIP CRC failure was called a password error.");
        Assert(!IsPasswordError(await ExpectFailure(path, WrongPassword, "corrupt-payload-output-with-password")), "Supplying a password changed a plain ZIP CRC failure into a password error.");
    });
    await Check("Accelerated Deflate still rejects a payload CRC mismatch", async () =>
    {
        var path = CreateZip("deflate-crc.zip", rom);
        var bytes = File.ReadAllBytes(path);
        var central = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4b, 1, 2 });
        Assert(central > 0 && bytes[8] == 8, "Deflate ZIP fixture metadata missing.");
        bytes[14] ^= 1; bytes[central + 16] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert(!IsPasswordError(await ExpectFailure(path, null, "deflate-crc-output")), "Deflate CRC mismatch did not retain ordinary failure classification.");
    });
    await Check("Unknown-length ZIP descriptors preserve all following entries", async () =>
    {
        var payload = new byte[131077]; new Random(219).NextBytes(payload);
        var files = new Dictionary<string, byte[]> { ["rom/first.bin"] = payload, ["rom/empty.bin"] = [], ["rom/second.bin"] = payload.Reverse().ToArray(), ["rom/after.txt"] = "tail intact"u8.ToArray() };
        var path = CreateDescriptorZip("descriptors.zip", files);
        var header = File.ReadAllBytes(path);
        Assert((header[6] & 8) != 0 && BitConverter.ToInt32(header, 18) == 0, "ZIP fixture did not omit local compressed length.");
        await ExtractAndVerify(path, null, "descriptors-output", destination =>
        {
            foreach (var (name, bytes) in files)
                Assert(Hash(Path.Combine(destination, name)) == Convert.ToHexString(SHA256.HashData(bytes)), "Descriptor boundary corrupted " + name);
        });
    });
    await Check("Descriptor ZIP still rejects a payload CRC mismatch", async () =>
    {
        var path = CreateDescriptorZip("descriptor-crc.zip", rom);
        var bytes = File.ReadAllBytes(path);
        var central = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4b, 1, 2 });
        Assert(central > 0 && (bytes[6] & 8) != 0, "Descriptor fixture metadata missing.");
        var descriptor = 30 + BitConverter.ToUInt16(bytes, 26) + BitConverter.ToUInt16(bytes, 28) + BitConverter.ToInt32(bytes, central + 20);
        Assert(bytes.AsSpan(descriptor, 4).SequenceEqual(new byte[] { 0x50, 0x4b, 7, 8 }), "Descriptor signature missing.");
        bytes[descriptor + 4] ^= 1; bytes[central + 16] ^= 1;
        File.WriteAllBytes(path, bytes);
        Assert(!IsPasswordError(await ExpectFailure(path, null, "descriptor-crc-output")), "Descriptor CRC mismatch was accepted or misclassified.");
    });
    await Check("pure traversal ZIP writes nowhere and has no completion", async () =>
    {
        var path = CreateZip("escape-only.zip", new Dictionary<string, byte[]> { ["../escape-only.txt"] = "no escape"u8.ToArray() });
        await ExpectFailure(path, null, "escape-only-output");
        Assert(!File.Exists(Path.Combine(root, "escape-only.txt")), "Traversal wrote outside extraction root.");
    });
    await Check("mixed traversal ZIP skips escape and keeps valid data", async () =>
    {
        var path = CreateZip("escape-mixed.zip", new Dictionary<string, byte[]> { ["../escape-mixed.txt"] = "no escape"u8.ToArray(), ["safe/ok.txt"] = "safe data"u8.ToArray() });
        await ExtractAndVerify(path, null, "escape-mixed-output", destination =>
        {
            Assert(File.ReadAllText(Path.Combine(destination, "safe/ok.txt")) == "safe data", "Valid mixed-archive output missing.");
            Assert(Directory.GetFiles(destination, "*", SearchOption.AllDirectories).Length == 1, "Unexpected mixed-archive output.");
        });
        Assert(!File.Exists(Path.Combine(root, "escape-mixed.txt")), "Mixed archive wrote outside extraction root.");
    });

    Console.WriteLine($"RESULT: {passed} passed, {failures.Count} failed. Only synthetic/upstream fixtures were read; no scripts or device tools ran.");
    return failures.Count == 0 ? 0 : 1;
}
finally
{
    var full = Path.GetFullPath(root);
    var temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
    if (!full.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(full).StartsWith("taocat-format-check-", StringComparison.Ordinal))
        throw new InvalidOperationException("Unexpected test cleanup directory.");
    Directory.Delete(full, recursive: true);
}
