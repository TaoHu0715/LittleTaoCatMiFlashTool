using System.IO.Compression;
using System.Security.Cryptography;
using RomExtractor.Services;

internal static class MagiskApkChecks
{
    private const string Arm = "lib/arm64-v8a/";
    private const string Arm32 = "lib/armeabi-v7a/";
    private const string Main32 = "libmagisk32.so", Main64 = "libmagisk64.so";

    public static void Run(string scratch, string[] args)
    {
        string Fixture(string name, params string[] libs)
        {
            var path = Path.Combine(scratch, name + ".apk");
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach (var entry in new[] { "assets/boot_patch.sh", "assets/util_functions.sh", Arm + "libmagiskinit.so" }.Concat(libs))
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write(entry);
            }
            return path;
        }

        Verify(Fixture("split", Arm32 + Main32, Arm + Main64), ("magisk32", Arm32 + Main32), ("magisk64", Arm + Main64));
        Verify(Fixture("both", Arm32 + Main32, Arm + Main32, Arm + Main64), ("magisk32", Arm + Main32));
        Verify(Fixture("unified", Arm + "libmagisk.so", Arm32 + "libmagisk.so"), ("magisk", Arm + "libmagisk.so"));
        var incomplete = Fixture("incomplete", Arm32 + Main32, "lib/x86_64/" + Main64);
        Reject(() => MagiskBootPatcher.ValidateApk(incomplete));
        Reject(() => Directory.Delete(MagiskBootPatcher.ExtractApkAssets(incomplete, _ => { }), true));

        for (var i = 0; i < args.Length; i++)
        {
            if (args[i] != "--magisk-apk") continue;
            var apk = args[++i];
            using var zip = ZipFile.OpenRead(apk);
            if (zip.GetEntry(Arm + "libmagisk.so") != null)
                Verify(apk, ("magisk", Arm + "libmagisk.so"), ("magiskinit", Arm + "libmagiskinit.so"));
            else
                Verify(apk, ("magisk32", zip.GetEntry(Arm + Main32) == null ? Arm32 + Main32 : Arm + Main32), ("magisk64", Arm + Main64));
        }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("Unexpectedly accepted an incomplete Magisk APK");
    }

    private static void Verify(string path, params (string Output, string Entry)[] expected)
    {
        MagiskBootPatcher.ValidateApk(path);
        var stage = MagiskBootPatcher.ExtractApkAssets(path, _ => { });
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var (output, entry) in expected)
            {
                using var source = zip.GetEntry(entry)!.Open();
                using var actual = File.OpenRead(Path.Combine(stage, output));
                if (!SHA256.HashData(source).SequenceEqual(SHA256.HashData(actual)))
                    throw new Exception("Incorrect file extracted for " + output);
            }
            Console.WriteLine("PASS: Magisk APK validation and extraction: " + Path.GetFileName(path));
        }
        finally { Directory.Delete(stage, true); }
    }
}
