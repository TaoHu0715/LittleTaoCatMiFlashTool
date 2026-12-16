using RomExtractor.Services.Edl;
using System.Xml.Linq;

static void Check(bool value, string context = "readback XML")
{
    if (!value) throw new InvalidOperationException($"EDL assertion failed: {context}");
}

var root = Path.Combine(Path.GetTempPath(), "taocat-readback-xml-" + Guid.NewGuid().ToString("N"));
try
{
    var xmlFiles = EdlReadbackXml.Write(root, [
        ("boot.img", "boot_a", 0, 2048, 16384, 4096),
        ("system.img", "system_a", 1, 4096, 8192, 4096),
        ("userdata.img", "userdata", 0, 65536, 32768, 4096),
    ]);
    Check(xmlFiles.Count == 2);
    Check(Path.GetFileName(xmlFiles[0]) == "rawprogram0.xml");
    Check(Path.GetFileName(xmlFiles[1]) == "rawprogram1.xml");
    var lun0 = XDocument.Load(Path.Combine(root, "rawprogram0.xml")).Descendants("program").ToList();
    Check(lun0.Count == 2);
    Check(lun0.Select(e => (string?)e.Attribute("label")).SequenceEqual(["boot_a", "userdata"]));
    Check(lun0.All(e => (string?)e.Attribute("filename") != ""));
    Check(lun0.All(e => (string?)e.Attribute("SECTOR_SIZE_IN_BYTES") == "4096"));
    Check((string?)lun0[0].Attribute("start_sector") == "2048");
    Check((string?)lun0[0].Attribute("num_partition_sectors") == "16384");

    var lun1 = XDocument.Load(Path.Combine(root, "rawprogram1.xml")).Descendants("program").ToList();
    Check(lun1.Count == 1 && (string?)lun1[0].Attribute("label") == "system_a");
    Check((string?)lun1[0].Attribute("filename") == "system.img");
    Check((string?)lun1[0].Attribute("start_sector") == "4096");
    Check((string?)lun1[0].Attribute("num_partition_sectors") == "8192");
    Check(EdlRawProgramXml.Read(xmlFiles[1]).Single() is
        { StartSector: 4096, StartSectorExpression: null, NumSectors: 8192, SectorSize: 4096, PhysicalPartition: 1 },
        "the production importer can reopen readback XML");

    var fixtures = Path.Combine(AppContext.BaseDirectory, "fixtures");
    var entries = EdlRawProgramXml.Read(Path.Combine(fixtures, "rawprogram-preview.xml"));
    Check(entries.Count == 5 && entries[0] is { StartSector: 0, FileName: "primary&gpt.bin" }, "LBA 0 and XML escaping");
    var backup = entries[1];
    Check(backup is { StartSector: -1, StartSectorExpression: "NUM_DISK_SECTORS-5.", SectorSize: 4096 }, "backup GPT disk-end address");
    Check(entries[2] is { StartSector: 2048, PhysicalPartition: 2, SectorSize: 512, FileSectorOffset: 4 }, "hex start and file slice");
    Check(entries[3] is { NumSectors: 0, Sparse: true } && entries[4].FileName == "", "dynamic sparse and unassigned rows");

    var commandXml = EdlFirehoseCommand.BuildProgramXml("backup&gpt.bin", backup.PhysicalPartition,
        backup.StartSectorExpression!, backup.NumSectors, backup.SectorSize);
    var commandPath = Path.Combine(root, "program_one.xml");
    File.WriteAllText(commandPath, commandXml);
    Check(EdlRawProgramXml.Read(commandPath).Single() is
        { FileName: "backup&gpt.bin", StartSectorExpression: "NUM_DISK_SECTORS-5.", NumSectors: 5, PhysicalPartition: 0 },
        "the write XML keeps the disk-end address and correctly escapes the actual filename");

    try
    {
        EdlRawProgramXml.Read(Path.Combine(fixtures, "rawprogram-invalid.xml"));
        throw new InvalidOperationException("Invalid start sector was accepted");
    }
    catch (InvalidDataException ex)
    {
        Check(ex.Message.Contains("start_sector") && ex.Message.Contains("invalid") && ex.Message.Contains("4"),
            "a malformed entry prevents import and identifies the XML line and field");
    }
}
finally
{
    try { Directory.Delete(root, true); } catch { }
}
Console.WriteLine("PASS EDL per-LUN XML round trip, rawprogram addresses, and invalid entry rejection.");
