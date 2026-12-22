using ColorlightRcvbpSender.Core;
using Xunit;

namespace ColorlightRcvbpSender.Tests;

public class RcvbpFileTests
{
    [Fact]
    public void SampleFileParsesAsFiveA75EStyleParameters()
    {
        var file = RcvbpFile.BuildSample();
        var summary = RcvbpFile.Inspect(file, "sample-5a-75e.rcvbp");
        Assert.Equal("rcvbp", summary.Variant);
        Assert.Equal(4u, summary.Version);
        Assert.True(summary.CrcOk);
        Assert.NotNull(summary.Main);
        Assert.Equal(64, summary.Main.ModuleWidth);
        Assert.Equal(32, summary.Main.ModuleHeightStored);
        Assert.Equal(16, summary.Main.Scan);
        Assert.Equal(256, summary.Main.MaxWidth);
        Assert.Equal(128, summary.Main.MaxHeight);
        Assert.True(summary.Main.ThirtyTwoGroup);
        Assert.Equal("0x016B", summary.Main.ChipIdHex);
        Assert.Equal(4, summary.Records.Count);
        Assert.Empty(summary.Warnings);
    }

    [Fact]
    public void FixtureFileMatchesThePracticeSample()
    {
        var path = FindFixture();
        Assert.True(File.Exists(path), path);
        var summary = RcvbpFile.Inspect(File.ReadAllBytes(path), "sample-5a-75e.rcvbp");
        Assert.True(summary.CrcOk);
        Assert.Equal(64, summary.Main?.ModuleWidth);
        Assert.Equal(16, summary.Main?.Scan);
        Assert.Equal(4, summary.Records.Count);
    }

    [Fact]
    public void ChecksumMismatchIsReportedWhenTheTrailerIsWrong()
    {
        var file = RcvbpFile.BuildSample();
        file[^1] ^= 0xFF;
        var summary = RcvbpFile.Inspect(file, "broken.rcvbp");
        Assert.False(summary.CrcOk);
        Assert.Contains("checksum", summary.Warnings[0], StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsAFileThatIsNotAColorlightParameterFile()
    {
        var error = Assert.Throws<InvalidDataException>(() => RcvbpFile.Inspect(new byte[64], "nope.bin"));
        Assert.Contains("signature", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DiscoverFrameUsesTheColorlightLayout()
    {
        var frame = Protocol.DiscoverFrame(3);
        Assert.Equal(284, frame.Length);
        Assert.Equal(new byte[] { 0x11, 0x22, 0x33, 0x44, 0x55, 0x66 }, frame[..6]);
        Assert.Equal(0x07, frame[12]);
        Assert.Equal(3, frame[16]);
    }

    [Fact]
    public void ParsesADiscoverReply()
    {
        var frame = new byte[13 + 90];
        Protocol.DstMac.CopyTo(frame, 6);
        frame[12] = Protocol.TypeResponse;
        frame[13] = 0x5A;
        frame[15] = 7;
        frame[16] = 12;
        frame[13 + 21] = 0x01;
        frame[13 + 22] = 0x00;
        frame[13 + 23] = 0x00;
        frame[13 + 24] = 0x80;
        frame[13 + 85] = 2;
        var card = Protocol.ParseResponse(frame, 0);
        Assert.NotNull(card);
        Assert.Equal(2, card.Index);
        Assert.Equal(0x5A, card.Model);
        Assert.Equal("7.12", card.Firmware);
        Assert.Equal(256, card.Width);
        Assert.Equal(128, card.Height);
    }

    [Fact]
    public void RejectsPublicHosts()
    {
        var error = Assert.Throws<InvalidOperationException>(() => LocalAddress.Parse("8.8.8.8", "80", 80));
        Assert.Contains("local address", error.Message, StringComparison.OrdinalIgnoreCase);
        var local = LocalAddress.Parse("192.168.42.129", "80", 80);
        Assert.Equal("192.168.42.129", local.Host);
    }

    private static string FindFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "fixtures", "sample-5a-75e.rcvbp");
            if (File.Exists(candidate))
                return candidate;
            dir = dir.Parent;
        }
        return Path.GetFullPath(Path.Combine("fixtures", "sample-5a-75e.rcvbp"));
    }
}
