using RemotePlay.Helpers;
using Xunit;

namespace RemotePlay.Tests;

public sealed class VideoSharpnessMapperTests
{
    [Theory]
    [InlineData(-1, false, 0)]
    [InlineData(0, false, 0)]
    [InlineData(0.0005, false, 0.001)]
    [InlineData(0.5, true, 1)]
    [InlineData(1, true, 2)]
    [InlineData(2, true, 2)]
    public void Map_UsesVlcStrengthRangeForTwoSharpenPasses(
        double input,
        bool expectedEnabled,
        double expectedSigma)
    {
        var settings = VideoSharpnessMapper.Map(input);

        Assert.Equal(expectedEnabled, settings.Enabled);
        Assert.Equal(expectedSigma, settings.Sigma, precision: 3);
    }
}
