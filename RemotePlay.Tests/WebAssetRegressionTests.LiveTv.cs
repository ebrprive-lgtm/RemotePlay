using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    [Fact]
    public void LiveTvPlaybackWaitCorrelatesStatusAndUsesBoundedStartupBudget()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");

        AssertContainsAll(
            liveTvJs,
            "const _liveTvPlaybackStartTimeoutMs = 15_000;",
            "const _liveTvPlaybackStartBudgetMs = 45_000;",
            "async function _waitForLiveTvPlaybackStart(expectedUrl, deadline, attemptId)",
            "if (_liveTvAttemptingUrl || !_liveTvCurrentUrl) return false;",
            "if (!_liveTvPlaybackUrlsMatch(expectedUrl, statusUrl))",
            "await _liveTvTryStartChannel(candidate, name, candidateDeadline, attemptId, requestController)");
    }

    [Fact]
    public void LiveTvPlaybackStatusMatchingDecodesEncodedStatusPaths()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");

        AssertContainsAll(
            liveTvJs,
            "function _liveTvDecodeStatusUrl(value)",
            "const binary = atob(raw);",
            "new TextDecoder('utf-8').decode(bytes).trim();",
            "const left = _liveTvDecodeStatusUrl(first);",
            "const right = _liveTvDecodeStatusUrl(second);");
    }

    [Fact]
    public void LiveTvStopCancelsStartupAndDoesNotMarkTheChannelFailed()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");
        var appJs = ReadConcatenatedAppJs();

        AssertContainsAll(
            liveTvJs,
            "function liveTvCancelPendingPlaybackStart(reason = 'user')",
            "_liveTvPlaybackAttemptGeneration += 1;",
            "_liveTvPlayRequestController?.abort();",
            "if (attemptId !== _liveTvPlaybackAttemptGeneration) return;",
            "if (sawExpectedUrl && status)",
            "if (!started) {",
            "liveTvCancelPendingPlaybackStart('server');");
        AssertContainsAll(
            appJs,
            "async function stop() {",
            "if (currentMode === 'live-tv' && typeof liveTvCancelPendingPlaybackStart === 'function')",
            "liveTvCancelPendingPlaybackStart();");
    }

    [Fact]
    public void LiveTvFailureAndHiddenChannelFiltersAreRecoverable()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");

        AssertContainsAll(
            liveTvJs,
            "let _liveTvHideFailed = false;",
            "_liveTvHideFailed = _liveTvHideFailedExplicit && raw.hideFailed === true;",
            "raw.hideFailedExplicit === true",
            "function liveTvToggleShowHidden()",
            "if (_isLiveTvHidden(c.url) && !_liveTvShowHidden) return false;",
            "liveTvUnhideChannel(decodeURIComponent(");
    }

    [Fact]
    public void LiveTvShowsCachedChannelsImmediatelyAndDefaultsToAllChannels()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");

        AssertContainsAll(
            liveTvJs,
            "_liveTvShowFavoritesOnly = false;",
            "const initialChannels = hasCachedChannels ? cached.channels : _liveTvFallbackChannels.slice();",
            "_liveTvApplyChannels(initialChannels);",
            "if (_liveTvAttemptingUrl || !_liveTvCurrentUrl) return false;",
            "const reportedUrl = _liveTvDecodeStatusUrl(statusUrl);",
            "clearTimeout(timeout);",
            "async function _liveTvTryStartChannel(url, name, deadline, attemptId, requestController)",
            "signal: requestController?.signal",
            "_liveTvPlayRequestController?.abort();",
            "clearPlaybackErrorDedup('Live TV');");
    }

    [Fact]
    public void LiveTvPermanentUpstreamFailuresAreNotPassedToThePlayer()
    {
        var playbackHandler = ReadProjectFile("Services/Web/WebServer.Handlers.VideoPlayback.cs");

        AssertContainsAll(
            playbackHandler,
            "var upstreamStatusCode = (int)response.StatusCode;",
            "upstreamStatusCode is >= 400 and < 500",
            "response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests",
            "$\"Stream provider returned HTTP {upstreamStatusCode} {response.ReasonPhrase}.\"");
    }

    [Fact]
    public void LiveTvPlaybackIsSupersededWhenPlaybackIsStoppedOrReplaced()
    {
        var playbackHandler = ReadProjectFile("Services/Web/WebServer.Handlers.VideoPlayback.cs");
        var requestHandler = ReadProjectFile("Services/Web/WebServer.Handlers.Request.cs");
        var server = ReadProjectFile("Services/Web/WebServer.cs");

        AssertContainsAll(
            server,
            "private readonly object _liveTvPlaybackRequestGate = new();",
            "private long _liveTvPlaybackRequestGeneration;");
        AssertContainsAll(
            playbackHandler,
            "requestGeneration = ++_liveTvPlaybackRequestGeneration;",
            "if (requestGeneration != _liveTvPlaybackRequestGeneration",
            "|| requestCancellation.IsCancellationRequested",
            "invalidatePendingLiveTvRequest: false",
            "TrySendResponse(ctx, 409, \"text/plain\", \"Live TV playback request was superseded.\");");
        AssertContainsAll(
            requestHandler,
            "case \"/api/stop\":",
            "_liveTvPlaybackRequestGeneration++;",
            "_liveTvPlaybackRequestCancellation?.Cancel();",
            "_callbacks.Stop();");
    }

    [Fact]
    public void LiveTvProbeUsesValidatedDestinationsAndBoundedCancellation()
    {
        var playbackHandler = ReadProjectFile("Services/Web/WebServer.Handlers.VideoPlayback.cs");
        var server = ReadProjectFile("Services/Web/WebServer.cs");

        AssertContainsAll(
            playbackHandler,
            "new CancellationTokenSource(TimeSpan.FromSeconds(8))",
            "_podcastFeedHttpClient.GetAsync(",
            "catch (PodcastDestinationRejectedException)",
            "catch (PodcastHostResolutionException)",
            "requestCancellation.IsCancellationRequested");
        AssertContainsAll(
            server,
            "CreateLinkedTokenSource(lifetimeToken)",
            "_source.CancelAsync()",
            "_liveTvPlaybackRequestCancellation?.Cancel();");
    }

    [Fact]
    public void LiveTvHealthProbeTreatsOpaqueAndTransientFailuresAsUnknown()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");
        var probeStart = liveTvJs.IndexOf("async function _liveTvProbeChannelHealth(", StringComparison.Ordinal);
        var probeEnd = liveTvJs.IndexOf("\nfunction _liveTvProbeVisibleChannels(", probeStart, StringComparison.Ordinal);
        Assert.True(probeStart >= 0 && probeEnd > probeStart, "Expected the channel-health probe implementation.");

        var probe = liveTvJs[probeStart..probeEnd];
        AssertContainsAll(
            probe,
            "response.type !== 'opaque' && response.status !== 0",
            "probeResult = null;",
            "reason: response.type === 'opaque' ? 'opaque_response' : 'status_unavailable'",
            "if (err?.name !== 'AbortError')");
        Assert.DoesNotContain("probeResult = false;", probe, StringComparison.Ordinal);
    }

    [Fact]
    public void LiveTvTelemetrySharesRequestIdsAndOmitsFullStreamUrls()
    {
        var liveTvJs = ReadWebAsset("app-live-tv.js");
        var playbackHandler = ReadProjectFile("Services/Web/WebServer.Handlers.VideoPlayback.cs");

        AssertContainsAll(
            liveTvJs,
            "let _liveTvCurrentRequestId = '';",
            "'X-RemotePlay-Request-Id': _liveTvCurrentRequestId",
            "requestId,",
            "phase: 'startup_confirmed'",
            "requestedHost: _liveTvHostLabel(url)",
            "playedHost: _liveTvHostLabel(playedUrl)",
            "_liveTvEmitTelemetry('play_cancelled'");
        Assert.Contains("\"X-RemotePlay-Request-Id\"", playbackHandler, StringComparison.Ordinal);
    }
}
