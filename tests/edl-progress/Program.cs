using RomExtractor.Services.Edl;

static void Check(bool value)
{
    if (!value) throw new InvalidOperationException("EDL progress assertion failed");
}

Check(EdlProgressMath.BytesAtPercent(-1, 1000) == -1);
Check(EdlProgressMath.BytesAtPercent(50, 1000) == 500);
Check(EdlProgressMath.BytesAtPercent(150, 1000) == 999);
Check(EdlProgressMath.BytesPerSecond(-1, 100, 1) == -1);
Check(EdlProgressMath.BytesPerSecond(100, 300, .5) == 400);
Check(EdlProgressMath.BytesPerSecond(100, 300, .1) == -1);
Check(EdlProgressMath.OverallPercent(1, 4, 50) == 37.5);
Check(EdlProgressMath.OverallPercent(1, 4, -1) == 25);
Check(EdlProgressMath.OverallPercent(0, 0, 50) == 0);
var sparse = args.Length > 0 ? Path.GetFullPath(args[0]) : null;
if (sparse is not null)
{
    var logical = EdlImageGeometry.GetSparseExpandedBytes(sparse);
    Check(logical == 48_318_382_080L);
    Check(EdlImageGeometry.ResolveDynamicSectors(true, new FileInfo(sparse).Length, 4096, sparse) == 11_796_480L);
}
var baseArguments = EdlFirehoseCommand.BuildBaseArguments("COM5", "ufs");
Check(baseArguments ==
    "--port=\\\\.\\COM5 --memoryname=ufs --zlpawarehost=1 --noprompt --maxpayloadsizeinbytes=1048576");
Check(!char.IsWhiteSpace(baseArguments[^1]));
Check(EdlFirehoseCommand.BuildBaseArguments("COM27", "emmc").StartsWith(
    "--port=\\\\.\\COM27 --memoryname=emmc ", StringComparison.Ordinal));
foreach (var action in new[]
{
    "--getstorageinfo=si.json",
    "--convertprogram2read --sendxml=read_luns.xml",
    "--sendxml=patch.xml",
    "--sendxml=erase.xml",
    "--power=reset,1"
})
{
    var commonCommand = baseArguments + " " + action;
    Check(commonCommand.Contains("--maxpayloadsizeinbytes=1048576 ", StringComparison.Ordinal));
    Check(commonCommand.Split("--maxpayloadsizeinbytes=", StringSplitOptions.None).Length == 2);
}
var command = EdlFirehoseCommand.BuildProgramArguments("COM5", "ufs", "C:\\work folder\\program.xml", "C:\\image folder");
Check(command.StartsWith(baseArguments + " ", StringComparison.Ordinal));
Check(command.Contains("--maxpayloadsizeinbytes=1048576", StringComparison.Ordinal));
Check(command.Split("--maxpayloadsizeinbytes=", StringSplitOptions.None).Length == 2);
Check(command.Contains("--sendxml=\"C:\\work folder\\program.xml\"", StringComparison.Ordinal));
Check(command.Contains("--search_path=\"C:\\image folder\"", StringComparison.Ordinal));
Check(!command.Contains("--configure", StringComparison.Ordinal));
Console.WriteLine("PASS EDL Firehose common commands and sendxml keep the 1MiB cap; progress math passes; no device operations.");
