using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

public static class EdlFirehoseCommand
{
    // Some fh_loader builds keep a 1 MiB host WritePort buffer but can still
    // coalesce a 2 MiB transmit buffer when the target advertises a larger
    // payload. Keep a conservative 512 KiB cap for affected 9008 devices.
    public const int MaxPayloadBytes = 512 * 1024;

    // The observed fh_loader build reports a 2 MiB target capability but then
    // fails with a 1 MiB host WritePort buffer. Keep every XML program entry
    // at the negotiated 512 KiB cap; larger entries are unsafe on this build.
    public const int MaxTransferChunkBytes = MaxPayloadBytes;

    public static string BuildBaseArguments(string comPort, string memoryName) =>
        $"--port=\\\\.\\{comPort} --memoryname={memoryName} --zlpawarehost=1 --noprompt " +
        $"--maxpayloadsizeinbytes={MaxPayloadBytes}";

    public static string BuildProgramArguments(string comPort, string memoryName, string xmlPath, string searchPath) =>
        BuildBaseArguments(comPort, memoryName) +
        $" --showpercentagecomplete --sendxml=\"{xmlPath}\" --search_path=\"{searchPath}\"";

    public static string BuildProgramXml(string fileName, int lun, string startSector, long sectors, int sectorSize) =>
        BuildProgramXml(new[] { (fileName, lun, startSector, sectors, sectorSize, 0L) });

    /// <summary>Build one sendxml containing sequential bounded program entries, so one fh_loader
    /// process streams the entire image without reconnect/configure overhead between chunks.</summary>
    public static string BuildProgramXml(
        IEnumerable<(string FileName, int Lun, string StartSector, long Sectors, int SectorSize, long FileSectorOffset)> entries)
    {
        var programs = entries.Select(e => new XElement("program",
            new XAttribute("SECTOR_SIZE_IN_BYTES", e.SectorSize),
            new XAttribute("filename", e.FileName),
            new XAttribute("physical_partition_number", e.Lun),
            new XAttribute("start_sector", e.StartSector),
            new XAttribute("num_partition_sectors", e.Sectors),
            new XAttribute("file_sector_offset", e.FileSectorOffset)));
        return "<?xml version=\"1.0\" ?>" +
            new XElement("data", programs).ToString(SaveOptions.DisableFormatting);
    }
}
