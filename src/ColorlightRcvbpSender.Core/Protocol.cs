namespace ColorlightRcvbpSender.Core;

public sealed record ReceiverInfo(
    int Index,
    int Model,
    int FirmwareMajor,
    int FirmwareMinor,
    int Width,
    int Height)
{
    public string Firmware => $"{FirmwareMajor}.{FirmwareMinor}";

    public bool LooksLike5A => Model is 0x05 or 0x5A;

    public string Label =>
        $"Card {Index} · {(LooksLike5A ? "5A" : $"0x{Model:X2}")} · firmware {Firmware} · {Width}×{Height}";
}

public static class Protocol
{
    public static readonly byte[] DstMac = [0x11, 0x22, 0x33, 0x44, 0x55, 0x66];
    public static readonly byte[] SrcMac = [0x22, 0x22, 0x33, 0x44, 0x55, 0x66];

    public const byte TypeDiscover = 0x07;
    public const byte TypeResponse = 0x08;

    public static byte[] DiscoverFrame(int cardIndex)
    {
        var frame = new byte[284];
        DstMac.CopyTo(frame, 0);
        SrcMac.CopyTo(frame, 6);
        frame[12] = TypeDiscover;
        frame[16] = (byte)(cardIndex & 0xFF);
        return frame;
    }

    public static ReceiverInfo? ParseResponse(ReadOnlySpan<byte> frame, int fallbackIndex)
    {
        if (frame.Length < 13 + 50)
            return null;
        if (!frame.Slice(6, 6).SequenceEqual(DstMac) || frame[12] != TypeResponse)
            return null;

        var data = frame[13..];
        var width = (data[21] << 8) | data[22];
        var height = (data[23] << 8) | data[24];
        var index = data.Length > 85 ? data[85] : fallbackIndex;
        return new ReceiverInfo(index, data[0], data[2], data[3], width, height);
    }
}
