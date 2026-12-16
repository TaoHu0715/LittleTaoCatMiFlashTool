using System.Buffers.Binary;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace RomExtractor.Services.Edl;

public static class EdlProbeProtocol
{
    public static bool TryTakeSaharaPacket(List<byte> buffer, out byte[] packet)
    {
        packet = Array.Empty<byte>();
        if (buffer.Count < 8) return false;
        var header = buffer.GetRange(0, 8).ToArray();
        var length = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
        if (length < 8 || length > 1_048_576)
            throw new InvalidDataException("Sahara 响应长度无效，已停止握手。");
        if (buffer.Count < length) return false;
        packet = buffer.GetRange(0, (int)length).ToArray();
        buffer.RemoveRange(0, (int)length);
        return true;
    }

    public static (long Offset, int Length) ParseReadRequest(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 8) throw new InvalidDataException("Sahara 读请求头不完整。");
        var command = BinaryPrimitives.ReadUInt32LittleEndian(packet);
        var expected = command switch { 3 => 20, 18 => 32, _ => 0 };
        if (expected == 0 || packet.Length < expected
            || BinaryPrimitives.ReadUInt32LittleEndian(packet[4..]) != packet.Length)
            throw new InvalidDataException("Sahara 读请求长度或命令无效。");
        var offset = command == 3
            ? BinaryPrimitives.ReadUInt32LittleEndian(packet[12..])
            : BinaryPrimitives.ReadUInt64LittleEndian(packet[16..]);
        var length = command == 3
            ? BinaryPrimitives.ReadUInt32LittleEndian(packet[16..])
            : BinaryPrimitives.ReadUInt64LittleEndian(packet[24..]);
        if (offset > long.MaxValue || length > int.MaxValue)
            throw new InvalidDataException("Sahara 读请求超出支持范围。");
        return ((long)offset, (int)length);
    }

    public static bool HasFirehoseCommandResponse(string text)
    {
        var commandMode = false;
        foreach (Match match in Regex.Matches(text, @"<data\b[^>]*>[\s\S]*?</data\s*>", RegexOptions.IgnoreCase))
        {
            try
            {
                var data = XElement.Parse(match.Value);
                foreach (var response in data.Elements().Where(e => e.Name.LocalName.Equals("response", StringComparison.OrdinalIgnoreCase)))
                {
                    string? Attribute(string name) => response.Attributes()
                        .FirstOrDefault(a => a.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value;
                    var value = Attribute("value");
                    if (!string.Equals(value, "ACK", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(value, "NAK", StringComparison.OrdinalIgnoreCase)) continue;

                    // ACK can also start a raw transfer. The last response must leave the device in XML command mode.
                    var rawMode = Attribute("rawmode");
                    commandMode = rawMode is null or "0" || rawMode.Equals("false", StringComparison.OrdinalIgnoreCase);
                }
            }
            catch (System.Xml.XmlException) { }
        }
        return commandMode;
    }
}
