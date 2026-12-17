using RemotePlay.Helpers;
using Xunit;

namespace RemotePlay.Tests;

public sealed class VideoAdjustmentMapperTests
{
    [Fact]
    public void Map_DefaultBrightness_ProducesNeutralVideoAdjustments()
    {
        var adjustments = VideoAdjustmentMapper.Map(brightness: 0.5, saturation: 1);

        Assert.Equal(1f, adjustments.Brightness);
        Assert.Equal(1f, adjustments.Contrast);
        Assert.Equal(1f, adjustments.Gamma);
        Assert.Equal(1f, adjustments.Saturation);
        Assert.False(VideoAdjustmentMapper.RequiresAdjustment(adjustments));
    }

    [Fact]
    public void Map_ClampsBrightnessToLibVlcRange()
    {
        Assert.Equal(0f, VideoAdjustmentMapper.Map(brightness: 0, saturation: 1).Brightness);
        Assert.Equal(2f, VideoAdjustmentMapper.Map(brightness: 1, saturation: 1).Brightness);
    }

    [Fact]
    public void Map_UsesContrastAndGammaWithoutChangingOtherAdjustments()
    {
        var adjustments = VideoAdjustmentMapper.Map(
            brightness: 0.5,
            saturation: 1,
            contrast: 1.25,
            gamma: 0.8);

        Assert.Equal(1f, adjustments.Brightness);
        Assert.Equal(1.25f, adjustments.Contrast);
        Assert.Equal(0.8f, adjustments.Gamma);
        Assert.Equal(1f, adjustments.Saturation);
        Assert.True(VideoAdjustmentMapper.RequiresAdjustment(adjustments));
    }

    [Fact]
    public void Map_ClampsContrastAndGammaToLibVlcRange()
    {
        var adjustments = VideoAdjustmentMapper.Map(
            brightness: 0.5,
            saturation: 1,
            contrast: 3,
            gamma: -1);

        Assert.Equal(2f, adjustments.Contrast);
        Assert.Equal(0f, adjustments.Gamma);
    }

    [Theory]
    [InlineData(0.25, 1.0)]
    [InlineData(0.5, 1.25)]
    public void Map_NonNeutralBrightnessOrSaturationRequiresAdjustment(double brightness, double saturation)
    {
        var adjustments = VideoAdjustmentMapper.Map(brightness, saturation);

        Assert.True(VideoAdjustmentMapper.RequiresAdjustment(adjustments));
        Assert.Equal(1f, adjustments.Contrast);
        Assert.Equal(1f, adjustments.Gamma);
    }
}
