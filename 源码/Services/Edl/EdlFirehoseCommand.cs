using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

public static class EdlFirehoseCommand
{
    public const int MaxPayloadBytes = 1_048_576;

    public static string BuildBaseArguments(string comPort, string memoryName) =>
        $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt " +
        $"--maxpayloadsizeinbytes={MaxPayloadBytes}";

    public static string BuildProgramArguments(string comPort, string memoryName, string xmlPath, string searchPath) =>
        BuildBaseArguments(comPort, memoryName) +
        $" --sendxml=\"{xmlPath}\" --search_path=\"{searchPath}\"";

    public static string BuildProgramXml(string fileName, int lun, string startSector, long sectors, int sectorSize) =>
        "<?xml version=\"1.0\" ?>" +
        new XElement("data", new XElement("program",
            new XAttribute("SECTOR_SIZE_IN_BYTES", sectorSize),
            new XAttribute("filename", fileName),
            new XAttribute("physical_partition_number", lun),
            new XAttribute("start_sector", startSector),
            new XAttribute("num_partition_sectors", sectors),
            new XAttribute("file_sector_offset", 0))).ToString(SaveOptions.DisableFormatting);
}
