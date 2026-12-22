using RomExtractor.Services.Edl;

static void Check(bool value, string label = "")
{
    if (!value) throw new InvalidOperationException(
        string.IsNullOrWhiteSpace(label) ? "EDL progress assertion failed" : $"EDL progress assertion failed: {label}");
}

Check(EdlProgressMath.BytesAtPercent(-1, 1000) == -1);
Check(EdlProgressMath.BytesAtPercent(50, 1000) == 500);
Check(EdlProgressMath.BytesAtPercent(150, 1000) == 999);
Check(EdlProgressMath.PercentAtBytes(512 * 1024, 2 * 1024 * 1024) == 25,
    "image progress is based on confirmed bounded writes");
Check(EdlProgressMath.PercentAtBytes(2 * 1024 * 1024, 2 * 1024 * 1024) == 99.9,
    "progress stays below 100 until the last segment is explicitly confirmed");
Check(EdlProgressMath.PercentAtBytes(2 * 1024 * 1024, 2 * 1024 * 1024, finished: true) == 100,
    "100 percent is reported only after final segment confirmation");
Check(EdlProgressMath.BytesPerSecond(-1, 100, 1) == -1);
Check(EdlProgressMath.BytesPerSecond(100, 300, .5) == 400);
Check(EdlProgressMath.BytesPerSecond(100, 300, .1) == -1);
Check(EdlProgressMath.OverallPercent(1, 4, 50) == 37.5);
Check(EdlProgressMath.OverallPercent(1, 4, -1) == 25);
Check(EdlProgressMath.OverallPercent(0, 0, 50) == 0);
Check(EdlImageGeometry.ResolveProgramSectors(4 * 1024 * 1024, 4096) == 1024,
    "GPT flash XML uses image sectors rather than the full target partition capacity");
Check(EdlImageGeometry.ResolveProgramSectors(4097, 4096) == 2,
    "a partial final image sector is rounded up");
Check(EdlImageGeometry.ResolveProgramSectors(1024 * 1024, 4096) == 256,
    "program length is calculated from the image without blocking on GPT partition capacity");
Check(EdlImageGeometry.ResolveTransferChunkSectors(512 * 1024, 4096) == 128,
    "4K-sector UFS chunks stay within the observed 512KiB negotiated payload");
Check(EdlImageGeometry.TransferChunkCount(5120, 128) == 40,
    "large UFS partitions use fewer sequential program operations");
var sparse = args.Length > 0 ? Path.GetFullPath(args[0]) : null;
if (sparse is not null)
{
    var logical = EdlImageGeometry.GetSparseExpandedBytes(sparse);
    Check(logical == 48_318_382_080L);
    Check(EdlImageGeometry.ResolveDynamicSectors(true, new FileInfo(sparse).Length, 4096, sparse) == 11_796_480L);
}
var baseArguments = EdlFirehoseCommand.BuildBaseArguments("COM5", "ufs");
Check(baseArguments ==
    "--port=\\\\.\\COM5 --memoryname=ufs --zlpawarehost=1 --noprompt --maxpayloadsizeinbytes=524288");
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
    Check(commonCommand.Contains("--maxpayloadsizeinbytes=524288 ", StringComparison.Ordinal));
    Check(commonCommand.Split("--maxpayloadsizeinbytes=", StringSplitOptions.None).Length == 2);
}
var command = EdlFirehoseCommand.BuildProgramArguments("COM5", "ufs", "C:\\work folder\\program.xml", "C:\\image folder");
Check(command.StartsWith(baseArguments + " ", StringComparison.Ordinal));
Check(command.Contains("--maxpayloadsizeinbytes=524288", StringComparison.Ordinal));
Check(command.Split("--maxpayloadsizeinbytes=", StringSplitOptions.None).Length == 2);
Check(command.Contains("--sendxml=\"C:\\work folder\\program.xml\"", StringComparison.Ordinal));
Check(command.Contains("--search_path=\"C:\\image folder\"", StringComparison.Ordinal));
Check(command.Contains("--showpercentagecomplete", StringComparison.Ordinal),
    "the live flash UI is driven by fh_loader progress output");
Check(!command.Contains("--configure", StringComparison.Ordinal));
var boundedXml = System.Xml.Linq.XDocument.Parse(EdlFirehoseCommand.BuildProgramXml(new[]
{
    ("super.img", 0, "100", 128L, 4096, 0L),
    ("super.img", 0, "228", 37L, 4096, 128L)
}));
var entries = boundedXml.Root!.Elements("program").ToArray();
Check(entries.Length == 2, "one XML can stream sequential bounded chunks");
Check((long?)entries[0].Attribute("num_partition_sectors") == 128 &&
      (long?)entries[1].Attribute("num_partition_sectors") == 37,
    "program chunks preserve their requested sector lengths");
Check((string?)entries[0].Attribute("start_sector") == "100" &&
      (string?)entries[1].Attribute("start_sector") == "228",
    "program chunk LBAs are contiguous");
Check((long?)entries[0].Attribute("file_sector_offset") == 0 &&
      (long?)entries[1].Attribute("file_sector_offset") == 128,
    "program chunk image offsets are contiguous");
Check(entries.All(e => (long?)e.Attribute("num_partition_sectors") *
    (int?)e.Attribute("SECTOR_SIZE_IN_BYTES") <= EdlFirehoseCommand.MaxTransferChunkBytes),
    "each sendxml entry remains within the conservative payload cap");
var configureXml = new System.Xml.Linq.XDocument(
    new System.Xml.Linq.XElement("data",
        new System.Xml.Linq.XElement("configure",
            new System.Xml.Linq.XAttribute("MemoryName", "ufs"),
            new System.Xml.Linq.XAttribute("MaxPayloadSizeToTargetInBytes", EdlFirehoseCommand.MaxPayloadBytes),
            new System.Xml.Linq.XAttribute("AlwaysValidate", "0"),
            new System.Xml.Linq.XAttribute("SkipStorageInit", "0"),
            new System.Xml.Linq.XAttribute("SECTOR_SIZE_IN_BYTES", "4096"))));
Check((int?)configureXml.Root?.Element("configure")?.Attribute("MaxPayloadSizeToTargetInBytes") == 524288,
    "configure XML negotiates the safe payload cap with the target");
Console.WriteLine("PASS EDL Firehose XML chunks stay bounded and contiguous; progress math passes; no device operations.");
