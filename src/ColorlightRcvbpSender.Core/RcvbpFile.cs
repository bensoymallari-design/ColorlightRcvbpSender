using System.IO.Compression;

namespace ColorlightRcvbpSender.Core;

public sealed record MainParameters(
    int ModuleWidth,
    int ModuleHeightStored,
    int Scan,
    int SerialClock,
    int GrayLevel,
    float Gamma,
    int ColorSwap,
    string LineDirLabel,
    int ChipId,
    string ChipIdHex,
    int MaxWidth,
    int MaxHeight,
    bool ThirtyTwoGroup);

public sealed record RcvbpRecord(string Id, string Name, int Bytes, bool Empty);

public sealed class RcvbpSummary
{
    public required string Filename { get; init; }
    public required int Bytes { get; init; }
    public required string Variant { get; init; }
    public required uint Version { get; init; }
    public bool? CrcOk { get; init; }
    public MainParameters? Main { get; init; }
    public required IReadOnlyList<string> Warnings { get; init; }
    public required IReadOnlyList<RcvbpRecord> Records { get; init; }
}

public static class RcvbpFile
{
    private static readonly byte[] SignatureCompressed =
    [
        0x20, 0x20, 0x19, 0xBE, 0x74, 0x23, 0x43, 0x45, 0xB1, 0xC7, 0x93, 0x03, 0x9B, 0x83, 0xAE, 0xAB
    ];

    private static readonly byte[] SignatureInline =
    [
        0xCB, 0x3A, 0x3F, 0x21, 0x52, 0x07, 0x3D, 0x45, 0xA8, 0xD6, 0x08, 0x43, 0x5F, 0x7A, 0x6C, 0xD5
    ];

    private static readonly Dictionary<byte, string> RecordNames = new()
    {
        [0x01] = "Main receiver parameters",
        [0x03] = "Pixel and row mapping",
        [0x07] = "Gamma or calibration table",
        [0x83] = "RGB coefficients",
        [0x84] = "Driver-chip registers",
        [0x86] = "Switch status",
        [0x89] = "RGB coefficients",
        [0x8A] = "Secondary parameters",
        [0x8D] = "Void row and column table",
        [0x8E] = "Gamma calibration table",
        [0x8F] = "8-bit gamma control points",
        [0x91] = "Gamma calibration gray",
        [0x95] = "Gamma calibration delta",
        [0xCA] = "Cabinet geometry",
        [0xCD] = "Cabinet identity",
        [0xD8] = "Calibration filler",
        [0xDA] = "Gamma calibration delta"
    };

    private static readonly string[] LineDirs = ["Right to left", "Left to right", "Top to bottom", "Bottom to top"];

    public static uint TrailerCrc(ReadOnlySpan<byte> data)
    {
        uint crc = 0;
        foreach (var value in data)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        }
        return crc;
    }

    public static RcvbpSummary Inspect(byte[] file, string filename)
    {
        if (file.Length < 36)
            throw new InvalidDataException("This file is too small to be a Colorlight parameter file.");
        if (file.Length > 2 * 1024 * 1024)
            throw new InvalidDataException("This file is larger than 2 MB.");

        var compressed = file.AsSpan(0, 16).SequenceEqual(SignatureCompressed);
        var inline = file.AsSpan(0, 16).SequenceEqual(SignatureInline);
        if (!compressed && !inline)
            throw new InvalidDataException("This file does not start with a Colorlight .rcvbp or .rcvp signature.");

        var version = BitConverter.ToUInt32(file, 0x10);
        byte[] blob;
        bool? crcOk = null;

        if (compressed)
        {
            var compressedSize = BitConverter.ToInt32(file, 0x14);
            var rawSize = BitConverter.ToInt32(file, 0x18);
            if (rawSize is < 0 or > 4 * 1024 * 1024)
                throw new InvalidDataException("The decompressed parameter data is too large.");
            var bodyLength = file.Length - 0x20 - 4;
            if (compressedSize != 0 && bodyLength != compressedSize)
                throw new InvalidDataException("The compressed size in the header does not match the file.");
            try
            {
                using var input = new MemoryStream(file, 0x20, bodyLength);
                using var zlib = new ZLibStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                blob = output.ToArray();
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException("The parameter data could not be decompressed.");
            }
            if (rawSize != 0 && blob.Length != rawSize)
                throw new InvalidDataException("The decompressed size in the header does not match the file.");
            var stored = BitConverter.ToUInt32(file, file.Length - 4);
            crcOk = stored == TrailerCrc(file.AsSpan(0, file.Length - 4));
        }
        else
        {
            blob = file[0x14..];
        }

        var records = ParseRecords(blob, compressed ? 0 : 4);
        var mainRecord = records.FirstOrDefault(record => record.IdByte == 0x01);
        var main = ReadMain(mainRecord?.Payload);
        var warnings = WarningsFor(main, records);
        if (crcOk == false)
            warnings.Insert(0, "The file checksum does not match. The file may be damaged.");
        if (version != 4)
            warnings.Add($"File version is {version}. Colorlight tools normally write version 4.");

        return new RcvbpSummary
        {
            Filename = filename,
            Bytes = file.Length,
            Variant = compressed ? "rcvbp" : "rcvp",
            Version = version,
            CrcOk = crcOk,
            Main = main,
            Warnings = warnings,
            Records = records.Select(record => new RcvbpRecord(
                $"0x{record.IdByte:x2}",
                RecordNames.GetValueOrDefault(record.IdByte, "Undocumented record"),
                record.Payload.Length,
                record.Payload.All(value => value == 0))).ToList()
        };
    }

    public static byte[] BuildSample()
    {
        var main = new byte[760];
        main[0x000] = 64;
        main[0x001] = 32;
        main[0x020] = 16;
        BitConverter.GetBytes((ushort)8).CopyTo(main, 0x021);
        main[0x023] = 14;
        BitConverter.GetBytes(2.8f).CopyTo(main, 0x01C);
        main[0x02B] = 3;
        main[0x02C] = 2;
        main[0x02D] = 1;
        main[0x02E] = 0;
        main[0x032] = 43;
        main[0x033] = 43;
        main[0x034] = 43;
        main[0x036] = 0x6B;
        main[0x03C] = 1;
        main[0x04E] = 1;
        BitConverter.GetBytes(60f).CopyTo(main, 0x0AA);
        BitConverter.GetBytes((ushort)256).CopyTo(main, 0x0C0);
        BitConverter.GetBytes((ushort)128).CopyTo(main, 0x0C2);
        main[0x204] = 0x01;

        var mapping = new byte[3 + 16 * 3];
        mapping[0] = 1;
        var secondary = new byte[256];
        BitConverter.GetBytes((ushort)128).CopyTo(secondary, 0x10);
        BitConverter.GetBytes((ushort)256).CopyTo(secondary, 0x12);
        var geometry = new byte[256];
        BitConverter.GetBytes((ushort)64).CopyTo(geometry, 0);
        BitConverter.GetBytes((ushort)16).CopyTo(geometry, 2);

        using var blob = new MemoryStream();
        WriteRecord(blob, 0x0A, 0x01, main);
        WriteRecord(blob, 0x0A, 0x03, mapping);
        WriteRecord(blob, 0x0A, 0x8A, secondary);
        WriteRecord(blob, 0x0A, 0xCA, geometry);
        var raw = blob.ToArray();

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            zlib.Write(raw);

        var payload = compressed.ToArray();
        var file = new byte[0x20 + payload.Length + 4];
        SignatureCompressed.CopyTo(file, 0);
        BitConverter.GetBytes(4u).CopyTo(file, 0x10);
        BitConverter.GetBytes((uint)payload.Length).CopyTo(file, 0x14);
        BitConverter.GetBytes((uint)raw.Length).CopyTo(file, 0x18);
        payload.CopyTo(file, 0x20);
        BitConverter.GetBytes(TrailerCrc(file.AsSpan(0, file.Length - 4))).CopyTo(file, file.Length - 4);
        return file;
    }

    private static void WriteRecord(Stream stream, byte marker, byte id, byte[] payload)
    {
        var header = new byte[4];
        BitConverter.GetBytes((ushort)(payload.Length + 4)).CopyTo(header, 0);
        header[2] = marker;
        header[3] = id;
        stream.Write(header);
        stream.Write(payload);
    }

    private sealed record ParsedRecord(byte IdByte, byte[] Payload);

    private static List<ParsedRecord> ParseRecords(byte[] blob, int slack)
    {
        var records = new List<ParsedRecord>();
        var offset = 0;
        while (offset + 4 + slack <= blob.Length)
        {
            var size = BitConverter.ToUInt16(blob, offset);
            if (size < 4)
                throw new InvalidDataException($"Record at offset {offset} has an invalid size.");
            if (offset + size > blob.Length)
                throw new InvalidDataException($"Record at offset {offset} runs past the end of the file.");
            records.Add(new ParsedRecord(blob[offset + 3], blob[(offset + 4)..(offset + size)]));
            offset += size;
        }
        if (blob.Length - offset > slack)
            throw new InvalidDataException("The record stream does not fill the decompressed file.");
        return records;
    }

    private static MainParameters? ReadMain(byte[]? payload)
    {
        if (payload is null || payload.Length < 0x0C4)
            return null;
        var chipHigh = payload.Length > 0x204 ? payload[0x204] : 0;
        var chipId = payload[0x036] | (chipHigh << 8);
        var lineDir = payload[0x03C];
        return new MainParameters(
            payload[0x000],
            payload[0x001],
            payload[0x020],
            BitConverter.ToUInt16(payload, 0x021),
            payload[0x023],
            BitConverter.ToSingle(payload, 0x01C),
            payload[0x02B],
            lineDir < LineDirs.Length ? LineDirs[lineDir] : $"Code {lineDir}",
            chipId,
            $"0x{chipId:X4}",
            BitConverter.ToUInt16(payload, 0x0C0),
            BitConverter.ToUInt16(payload, 0x0C2),
            (payload[0x04E] & 1) != 0);
    }

    private static List<string> WarningsFor(MainParameters? main, List<ParsedRecord> records)
    {
        var warnings = new List<string>();
        if (main is null)
        {
            warnings.Add("This file has no main parameter record, so the panel settings cannot be shown.");
            return warnings;
        }
        if (main.Scan is < 1 or > 128)
            warnings.Add($"Scan 1/{main.Scan} is outside the 5A-75E range of 1/1 through 1/128.");
        if (main.MaxWidth > 1024)
            warnings.Add($"Control width {main.MaxWidth} is above the 5A-75E limit of 1024 pixels.");
        if (main.MaxHeight > 256)
            warnings.Add($"Control height {main.MaxHeight} is above the 5A-75E PWM limit of 256 pixels.");
        else if (main.MaxHeight > 128)
            warnings.Add($"Control height {main.MaxHeight} fits a PWM or ShiXin build. A normal-chip 5A-75E is limited to 128 pixels of height.");
        if (!main.ThirtyTwoGroup)
            warnings.Add("The file is not marked for 32 data groups. A 5A-75E cabinet is normally configured for 32 groups.");
        var mapping = records.FirstOrDefault(record => record.IdByte == 0x03);
        if (mapping is null || mapping.Payload.All(value => value == 0))
            warnings.Add("The pixel mapping table is empty. Confirm this file was saved from a working cabinet.");
        if (main.ModuleWidth == 0 || main.Scan == 0)
            warnings.Add("Module width or scan is zero. Do not send this file to a cabinet.");
        return warnings;
    }
}
