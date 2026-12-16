using RemotePlay;
using Xunit;

namespace RemotePlay.Tests;

public sealed class WebServerScanScheduleTests
{
    [Fact]
    public void AutomaticLibraryScanRequiresNightWindowAndThirtyMinutesIdle()
    {
        var now = new DateTimeOffset(2026, 12, 16, 2, 30, 0, TimeSpan.FromHours(1));

        Assert.True(WebServer.IsAutomaticLibraryScanDue(
            now,
            now.AddMinutes(-30).ToUniversalTime(),
            lastIndexRefreshUtc: null));
        Assert.False(WebServer.IsAutomaticLibraryScanDue(
            now,
            now.AddMinutes(-29).ToUniversalTime(),
            lastIndexRefreshUtc: null));
        Assert.False(WebServer.IsAutomaticLibraryScanDue(
            now.AddHours(-1),
            now.AddHours(-2).ToUniversalTime(),
            lastIndexRefreshUtc: null));
        Assert.False(WebServer.IsAutomaticLibraryScanDue(
            now.AddHours(3.5),
            now.AddHours(2).ToUniversalTime(),
            lastIndexRefreshUtc: null));
    }

    [Fact]
    public void AutomaticLibraryScanRunsOnlyOncePerNightWindow()
    {
        var now = new DateTimeOffset(2026, 12, 16, 3, 0, 0, TimeSpan.FromHours(1));

        Assert.False(WebServer.IsAutomaticLibraryScanDue(
            now,
            now.AddMinutes(-45).ToUniversalTime(),
            now.AddHours(-1).ToUniversalTime()));
        Assert.True(WebServer.IsAutomaticLibraryScanDue(
            now,
            now.AddMinutes(-45).ToUniversalTime(),
            now.AddDays(-1).ToUniversalTime()));
    }
}
