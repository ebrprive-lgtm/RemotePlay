using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using RemotePlay.Models;
using RemotePlay.Services;
using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebServerApiTests
{
    // â”€â”€ /api/status â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task Status_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Status_ResponseContainsIsPlayingField()
    {
        var response = await _client.GetAsync("/api/status");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.TryGetProperty("isPlaying", out _));
    }

    [Fact]
    public async Task Status_ResponseContainsVolumeField()
    {
        var response = await _client.GetAsync("/api/status");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.TryGetProperty("volume", out _));
    }

    [Fact]
    public async Task VideoPlay_PassesStartPositionToPositionAwareCallback()
    {
        Directory.CreateDirectory(_podcastTopPoolCacheDirectory);
        var filePath = Path.Combine(_podcastTopPoolCacheDirectory, "position-handoff.mp4");
        await File.WriteAllBytesAsync(filePath, [0x00]);
        var encodedPath = WebPathHelpers.EncodePath(filePath);

        var response = await _client.GetAsync(
            "/api/video/play?path=" + Uri.EscapeDataString(encodedPath) + "&pos=123.45");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal((filePath, 123.45), Assert.Single(_videoPositionPlayRequests));
    }

    [Fact]
    public async Task VideoPlay_RejectsNegativeStartPosition()
    {
        Directory.CreateDirectory(_podcastTopPoolCacheDirectory);
        var filePath = Path.Combine(_podcastTopPoolCacheDirectory, "invalid-position.mp4");
        await File.WriteAllBytesAsync(filePath, [0x00]);
        var encodedPath = WebPathHelpers.EncodePath(filePath);

        var response = await _client.GetAsync(
            "/api/video/play?path=" + Uri.EscapeDataString(encodedPath) + "&pos=-1");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_videoPositionPlayRequests);
    }

    [Fact]
    public async Task VideoStatus_SavesProgressForTheClientThatStartedServerPlayback()
    {
        Directory.CreateDirectory(_podcastTopPoolCacheDirectory);
        var filePath = Path.Combine(_podcastTopPoolCacheDirectory, "server-progress.mp4");
        await File.WriteAllBytesAsync(filePath, [0x00]);
        var encodedPath = WebPathHelpers.EncodePath(filePath);

        using var play = await _client.GetAsync("/api/video/play?path=" + Uri.EscapeDataString(encodedPath));
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);

        _playbackStatus = new PlaybackStatus
        {
            IsPlaying = true,
            FilePath = filePath,
            PositionSeconds = 42.5,
            DurationSeconds = 1800,
        };
        using var activeStatus = await _client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, activeStatus.StatusCode);

        _playbackStatus = _playbackStatus with
        {
            IsPlaying = false,
            PositionSeconds = 1790,
        };
        using var stoppedStatus = await _client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, stoppedStatus.StatusCode);

        var history = new PlaybackHistory(Path.Combine(_podcastTopPoolCacheDirectory, "history.json"));
        var entry = Assert.Single(history.GetRecent(10), item => item.FilePath == filePath);
        Assert.Equal(1800, entry.PositionSeconds);
        Assert.Contains(filePath, history.GetWatchedSet());
    }

    [Fact]
    public async Task VideoStop_SavesLatestProgressForTheClientThatStartedServerPlayback()
    {
        Directory.CreateDirectory(_podcastTopPoolCacheDirectory);
        var filePath = Path.Combine(_podcastTopPoolCacheDirectory, "server-stop-progress.mp4");
        await File.WriteAllBytesAsync(filePath, [0x00]);
        var encodedPath = WebPathHelpers.EncodePath(filePath);

        using var play = await _client.GetAsync("/api/video/play?path=" + Uri.EscapeDataString(encodedPath));
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);

        _playbackStatus = new PlaybackStatus
        {
            IsPlaying = true,
            FilePath = filePath,
            PositionSeconds = 60,
            DurationSeconds = 1800,
        };
        using var activeStatus = await _client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, activeStatus.StatusCode);

        _playbackStatus = _playbackStatus with { PositionSeconds = 120 };
        using var stop = await _client.GetAsync("/api/stop");
        Assert.Equal(HttpStatusCode.OK, stop.StatusCode);

        var history = new PlaybackHistory(Path.Combine(_podcastTopPoolCacheDirectory, "history.json"));
        var entry = Assert.Single(history.GetRecent(10), item => item.FilePath == filePath);
        Assert.Equal(120, entry.PositionSeconds);
    }

    // â”€â”€ /api/library-status â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task LibraryStatus_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/library-status");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task LibraryStatus_ResponseContainsIsScanning()
    {
        var response = await _client.GetAsync("/api/library-status");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        // The endpoint serializes the LibraryScanStatus record with default (PascalCase) naming.
        Assert.True(
            doc.RootElement.TryGetProperty("IsScanning", out _) ||
            doc.RootElement.TryGetProperty("isScanning", out _));
    }

    // â”€â”€ /api/version â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task Version_ReturnsOk()
    {
        var response = await _client.GetAsync("/api/version");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Version_ResponseContainsVersionField()
    {
        var response = await _client.GetAsync("/api/version");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.True(doc.RootElement.TryGetProperty("version", out _));
    }

    // â”€â”€ /health â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task Health_ReturnsOk()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Health_ResponseContainsHtmlDoctype()
    {
        var response = await _client.GetAsync("/health");
        var html = await response.Content.ReadAsStringAsync();

        Assert.Contains("<!DOCTYPE html>", html, StringComparison.OrdinalIgnoreCase);
    }

    // â”€â”€ 404 for unknown paths â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task UnknownPath_Returns404()
    {
        var response = await _client.GetAsync("/api/this-does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // â”€â”€ Rate limiting â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    [Fact]
    public async Task RateLimiting_BypassesLocalAddresses()
    {
        var (tightServer, port) = WebServerTestServer.Start(candidatePort =>
            new WebServer(
                new AppConfig
                {
                    Port = candidatePort,
                    MaxRequestsPerIpPerWindow = 2,
                    RateLimitWindowSeconds = 60,
                },
                BuildStubCallbacks()));
        using var tightClient = new HttpClient();
        tightClient.BaseAddress = new Uri($"http://localhost:{port}");

        try
        {
            for (var i = 0; i < 3; i++)
            {
                using var response = await tightClient.GetAsync("/api/version");
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            }
        }
        finally
        {
            tightServer.Stop();
        }
    }

    [Fact]
    public void RateLimiting_LimitsNonLocalAddressesAfterConfiguredQuota()
    {
        var config = new AppConfig { MaxRequestsPerIpPerWindow = 2, RateLimitWindowSeconds = 60 };
        var server = new WebServer(config, BuildStubCallbacks());

        try
        {
            Assert.False(server.IsRateLimited("203.0.113.42"));
            Assert.False(server.IsRateLimited("203.0.113.42"));
            Assert.True(server.IsRateLimited("203.0.113.42"));
        }
        finally
        {
            server.Stop();
        }
    }

    [Fact]
    public async Task RateLimiting_Disabled_WhenLimitIsZero()
    {
        var (openServer, port) = WebServerTestServer.Start(candidatePort =>
            new WebServer(
                new AppConfig { Port = candidatePort, MaxRequestsPerIpPerWindow = 0 },
                BuildStubCallbacks()));
        using var openClient = new HttpClient();
        openClient.BaseAddress = new Uri($"http://localhost:{port}");

        for (var i = 0; i < 10; i++)
        {
            var response = await openClient.GetAsync("/api/version");
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        openServer.Stop();
    }
}
