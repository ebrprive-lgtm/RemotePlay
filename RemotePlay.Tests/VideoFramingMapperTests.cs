using RemotePlay.Helpers;
using Xunit;

namespace RemotePlay.Tests;

public sealed class VideoFramingMapperTests
{
    [Fact]
    public void TryNormalize_AcceptsSupportedModesCaseInsensitively()
    {
        Assert.True(VideoFramingMapper.TryNormalize(" Fill ", out var framing));
        Assert.Equal(VideoFramingMapper.Fill, framing);
    }

    [Fact]
    public void TryNormalize_RejectsUnsupportedModes()
    {
        Assert.False(VideoFramingMapper.TryNormalize("stretch", out _));
    }

    [Fact]
    public void GetScale_FitKeepsTheDefaultContainedFrame()
    {
        Assert.Equal(1, VideoFramingMapper.GetScale("fit", 1920, 1080, 800, 600));
    }

    [Fact]
    public void GetScale_FillCoversViewportByCroppingTheLongerDimension()
    {
        Assert.Equal(4d / 3, VideoFramingMapper.GetScale("fill", 1920, 1080, 800, 600), 6);
    }

    [Fact]
    public void GetScale_OriginalUsesTheSourcePixelSize()
    {
        Assert.Equal(2.4, VideoFramingMapper.GetScale("original", 1920, 1080, 800, 600), 6);
    }
}
