using RomExtractor.Services;

var checks = 0;
void Check(bool condition, string label)
{
    if (!condition) throw new InvalidOperationException("FAIL: " + label);
    Console.WriteLine("PASS: " + label);
    checks++;
}

const string invalidWindowsCharacters = "<>:\"/\\|?*";
bool IsSafeFileName(string name) => Path.GetFileName(name) == name
    && !name.Any(c => c < 32 || invalidWindowsCharacters.Contains(c));

var wirelessName = AdbReadbackFiles.CreateFileName("192.168.31.122:37167", "abl_a");
Check(wirelessName == "192.168.31.122_37167_abl_a.img", "wireless ADB port separator becomes an underscore");
Check(AdbReadbackFiles.CreateFileName("ABC123", "boot_a") == "ABC123_boot_a.img", "ordinary USB serial and partition remain unchanged");
Check(IsSafeFileName(AdbReadbackFiles.CreateFileName("[fe80::abcd]:37167", "boot")), "IPv6 wireless serial cannot create an NTFS stream");
Check(IsSafeFileName(AdbReadbackFiles.CreateFileName("ABC123", "boot:/\\*?\"<>|")), "partition name cannot introduce Windows-invalid characters");
Check(IsSafeFileName(AdbReadbackFiles.CreateFileName("USB\t123\n", "boot\u0001_a")), "serial and partition control characters are sanitized");
var traversalName = AdbReadbackFiles.CreateFileName("../USB", "../../boot_a");
Check(IsSafeFileName(traversalName), "directory traversal components remain inside one filename");

var directory = Path.Combine(Path.GetTempPath(), "taocat-adb-readback-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
try
{
    var valid = Path.Combine(directory, wirelessName);
    var empty = Path.Combine(directory, "empty.img");
    var truncated = Path.Combine(directory, "truncated.img");
    var oversized = Path.Combine(directory, "oversized.img");
    var missing = Path.Combine(directory, "missing.img");
    File.WriteAllBytes(valid, new byte[8]);
    File.WriteAllBytes(empty, Array.Empty<byte>());
    File.WriteAllBytes(truncated, new byte[7]);
    File.WriteAllBytes(oversized, new byte[9]);

    Check(Path.GetDirectoryName(Path.GetFullPath(Path.Combine(directory, traversalName))) == Path.GetFullPath(directory), "sanitized output path cannot escape its selected directory");
    var successfulPull = new[] { "/data/local/tmp/abl_a.img: 1 file pulled, 0 skipped. 1.0 MB/s (8 bytes in 0.001s)" };
    Check(AdbReadbackFiles.TryValidatePull(valid, successfulPull, out var successError) && string.IsNullOrEmpty(successError), "nonempty ordinary file with matching transfer size succeeds");
    Check(AdbReadbackFiles.TryValidatePull(valid, new[] { "1 file pulled, 0 skipped." }, out _), "successful pull without a byte summary still checks the real local file");
    Check(AdbReadbackFiles.TryValidatePull(valid, new[] { "2 files pulled, 0 skipped. (8 bytes in 0.001s)" }, out _), "positive plural files-pulled output is recognized");

    void Reject(string path, IEnumerable<string> output, string label)
    {
        var accepted = AdbReadbackFiles.TryValidatePull(path, output, out var error);
        Check(!accepted && !string.IsNullOrWhiteSpace(error), label);
    }

    Reject(missing, successfulPull, "reported pull success cannot hide a missing local file");
    Reject(empty, successfulPull, "reported pull success cannot hide an empty local file");
    Reject(truncated, successfulPull, "truncated local image is rejected");
    Reject(oversized, successfulPull, "local image larger than reported transfer is rejected");
    Reject(valid, new[] { "1 file pulled. (9 bytes in 0.001s)" }, "reported byte count must equal actual file length");
    Reject(valid, new[] { "0 files pulled, 0 skipped. (8 bytes in 0.001s)" }, "zero files pulled is not success even when an old local image exists");
    Reject(valid, new[] { "adb: error: failed to copy remote image" }, "ADB error output rejects an old local image");
    Reject(valid, successfulPull.Concat(new[] { "adb: error: cannot close destination" }), "an ADB error overrides a successful transfer line");
    Reject(valid, successfulPull.Concat(new[] { "failed to copy remote image" }), "copy failure overrides a successful transfer line");
    Reject(valid, Array.Empty<string>(), "empty process output cannot confirm a transfer");
    Reject(valid, new[] { "8 bytes transferred" }, "a positive files-pulled report is required");
    Reject(valid + ":hidden", successfulPull, "an ADS destination is rejected");
    Reject(Path.Combine(directory, "192.168.31.122:37167_abl_a.img"), successfulPull, "unsanitized wireless serial cannot be accepted as a normal image path");
}
finally
{
    Directory.Delete(directory, recursive: true);
}

Console.WriteLine($"ALL {checks} CHECKS PASSED. Local temporary files only; no adb or device commands.");
