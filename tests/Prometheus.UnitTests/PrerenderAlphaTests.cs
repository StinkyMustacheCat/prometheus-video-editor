using System.Text.Json;
using Prometheus.Client.Services;

namespace Prometheus.UnitTests;

public sealed class PrerenderAlphaTests
{
    [Theory]
    [InlineData("prores", "4444", "ap4h", "yuva444p12le", true)]
    [InlineData("prores", "4444", "ap4h", "yuv444p12le", false)]
    [InlineData("prores", "Standard", "apcn", "yuv422p10le", false)]
    [InlineData("h264", "High", "avc1", "yuv420p", false)]
    public void ValidationRequiresProRes4444WithActualAlphaFormat(string codec, string profile,
        string tag, string pixels, bool expected)
    {
        var stream = JsonSerializer.SerializeToElement(new
        {
            codec_name = codec, profile, codec_tag_string = tag, pix_fmt = pixels
        });
        Assert.Equal(expected, ExportOutputValidation.HasProRes4444Alpha(stream));
    }

    [Fact]
    public void SettingsFromEarlierReleasesStillUseH264()
    {
        var old = JsonSerializer.Deserialize<PrerenderSettings>(
            """{"Enabled":true,"ShortEdge":720,"VideoMbps":16,"Encoder":2,"DiskMiB":1024,"Automatic":false,"IdleSeconds":7}""");
        Assert.NotNull(old);
        Assert.Equal(ExportFormat.Mp4, old.Format);
        Assert.Equal(16, old.VideoMbps);
        Assert.False(old.Automatic);
        Assert.Equal(7, old.IdleSeconds);
    }
}
