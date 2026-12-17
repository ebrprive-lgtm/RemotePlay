using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using RemotePlay.Models;
using RemotePlay.Services;
using Xunit;

namespace RemotePlay.Tests;

/// <summary>
/// Integration tests that start a real <see cref="WebServer"/> on a random local port
/// and exercise the most critical API routes over HTTP.
/// </summary>
public sealed partial class WebServerApiTests : IDisposable
{
    private readonly WebServer _server;
    private readonly HttpClient _client;
    private readonly HttpClient _podcastUpstreamClient;
    private readonly HttpClient _podcastCatalogHttpClient;
    private readonly TestPodcastHttpMessageHandler _podcastHttpHandler;
    private readonly TestPodcastCatalogHttpMessageHandler _podcastCatalogHttpHandler;
    private readonly TestPodcastHostResolver _podcastHostResolver;
    private readonly TestPodcastCacheTimeProvider _podcastCacheTimeProvider;
    private readonly string _podcastTopPoolCacheDirectory;
    private readonly string _podcastTopPoolCacheFile;
    private readonly List<(string Url, string Name)> _liveTvPlayRequests = [];
    private readonly List<(string Url, string Title)> _radioPlayRequests = [];
    private readonly List<(string Path, double Position)> _videoPositionPlayRequests = [];
    private readonly List<double> _contrastRequests = [];
    private readonly List<double> _gammaRequests = [];
    private readonly List<string> _videoFramingRequests = [];
    private PlaybackStatus _playbackStatus = new();

    public WebServerApiTests()
    {
        _podcastTopPoolCacheDirectory = Path.Combine(
            Path.GetTempPath(),
            "RemotePlayPodcastCacheTests",
            Guid.NewGuid().ToString("N"));
        _podcastTopPoolCacheFile = Path.Combine(_podcastTopPoolCacheDirectory, "podcast-top-pool.json");
        _podcastHttpHandler = new TestPodcastHttpMessageHandler();
        _podcastCatalogHttpHandler = new TestPodcastCatalogHttpMessageHandler();
        _podcastHostResolver = new TestPodcastHostResolver();
        _podcastCacheTimeProvider = new TestPodcastCacheTimeProvider();
        var playbackHistory = new PlaybackHistory(Path.Combine(_podcastTopPoolCacheDirectory, "history.json"));
        _podcastUpstreamClient = new HttpClient(_podcastHttpHandler);
        _podcastCatalogHttpClient = new HttpClient(_podcastCatalogHttpHandler);
        var podcastFeedHttpClient = new PodcastFeedHttpClient(_podcastUpstreamClient, _podcastHostResolver);
        var started = WebServerTestServer.Start(port => new WebServer(
            new AppConfig { Port = port },
            BuildStubCallbacks(
                (url, title) => _radioPlayRequests.Add((url, title)),
                (path, position) => _videoPositionPlayRequests.Add((path, position)),
                () => _playbackStatus,
                (url, name) => _liveTvPlayRequests.Add((url, name)),
                contrast: value => _contrastRequests.Add(value),
                gamma: value => _gammaRequests.Add(value),
                videoFraming: value => _videoFramingRequests.Add(value)),
            playbackHistory: playbackHistory,
            podcastFeedHttpClient: podcastFeedHttpClient,
            podcastFeedCacheTimeProvider: _podcastCacheTimeProvider,
            podcastCatalogHttpClient: _podcastCatalogHttpClient,
            podcastTopPoolCacheFilePath: _podcastTopPoolCacheFile));
        _server = started.Server;
        _client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };
    }

    public void Dispose()
    {
        _server.Stop();
        _client.Dispose();
        _podcastUpstreamClient.Dispose();
        _podcastCatalogHttpClient.Dispose();
        if (Directory.Exists(_podcastTopPoolCacheDirectory))
            Directory.Delete(_podcastTopPoolCacheDirectory, recursive: true);
    }

    [Fact]
    public async Task VideoDisplayApiValidatesAndForwardsNewControls()
    {
        using var contrastResponse = await _client.GetAsync("/api/contrast?value=1.25");
        using var gammaResponse = await _client.GetAsync("/api/gamma?value=0.85");
        using var framingResponse = await _client.GetAsync("/api/framing?value=Fill");
        using var invalidFramingResponse = await _client.GetAsync("/api/framing?value=stretch");

        Assert.Equal(HttpStatusCode.OK, contrastResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, gammaResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, framingResponse.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidFramingResponse.StatusCode);
        Assert.Equal(1.25, Assert.Single(_contrastRequests));
        Assert.Equal(0.85, Assert.Single(_gammaRequests));
        Assert.Equal("fill", Assert.Single(_videoFramingRequests));
    }

    private static HttpResponseMessage PodcastFeedResponse(
        string xml,
        string? cacheControl = null,
        string? etag = null,
        DateTimeOffset? lastModified = null,
        DateTimeOffset? responseDate = null,
        TimeSpan? age = null,
        DateTimeOffset? expires = null)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml),
        };
        if (cacheControl is not null)
            response.Headers.TryAddWithoutValidation("Cache-Control", cacheControl);
        if (etag is not null)
            response.Headers.TryAddWithoutValidation("ETag", etag);
        if (lastModified.HasValue)
            response.Content.Headers.LastModified = lastModified;
        if (responseDate.HasValue)
            response.Headers.Date = responseDate;
        if (age.HasValue)
            response.Headers.Age = age;
        if (expires.HasValue)
            response.Content.Headers.Expires = expires;

        return response;
    }

    private static async Task WaitForPodcastTopPoolCacheAsync(string path, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (!File.Exists(path) && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(File.Exists(path), $"Expected podcast top-pool cache at '{path}'.");
    }

    private static async Task<JsonDocument> WaitForPodcastRefreshStateAsync(
        HttpClient client,
        string requestUri,
        bool refreshing,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var response = await client.GetAsync(requestUri).WaitAsync(timeout);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            if (document.RootElement.GetProperty("refreshing").GetBoolean() == refreshing)
                return document;

            document.Dispose();
            await Task.Delay(10);
        }

        throw new TimeoutException($"Podcast refresh state did not become refreshing={refreshing}.");
    }

    private async Task WaitForPodcastCatalogRequestsAsync(int expectedCount, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (_podcastCatalogHttpHandler.RequestedCount < expectedCount && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(10);

        Assert.True(
            _podcastCatalogHttpHandler.RequestedCount >= expectedCount,
            $"Expected at least {expectedCount} catalog requests, received {_podcastCatalogHttpHandler.RequestedCount}.");
    }

    private static string GetPodcastChartCountry(HttpRequestMessage request)
    {
        var segments = request.RequestUri!.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
            throw new InvalidOperationException($"Unexpected podcast chart URL: {request.RequestUri}");

        return segments[2].ToUpperInvariant();
    }

    private static HttpResponseMessage BuildPodcastTopChartResponse(string country, string titlePrefix)
    {
        var safePrefix = titlePrefix.Replace(' ', '-').ToLowerInvariant();
        var results = Enumerable.Range(1, 25)
            .Select(index => new
            {
                name = $"{titlePrefix} {country} Top {index}",
                artistName = $"{titlePrefix} {country} Author",
                url = $"https://feeds.test/{safePrefix}-{country.ToLowerInvariant()}-{index}.xml",
                artworkUrl100 = string.Empty,
                genres = new[] { new { name = "News" } },
            })
            .ToArray();
        var json = JsonSerializer.Serialize(new { feed = new { results } });
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json),
        };
    }

    internal static WebServerCallbacks BuildStubCallbacks(
        Action<string, string>? radioPlay = null,
        Action<string, double>? videoPlayAtPosition = null,
        Func<PlaybackStatus>? getStatus = null,
        Action<string, string>? liveTvPlay = null,
        Action<double>? contrast = null,
        Action<double>? gamma = null,
        Action<string>? videoFraming = null) => new()
    {
        Play                  = _ => { },
        PlayNamed             = liveTvPlay ?? ((_, _) => { }),
        PlayAtPosition        = videoPlayAtPosition,
        Stop                  = () => { },
        Pause                 = () => { },
        GetStatus             = getStatus ?? (() => new PlaybackStatus()),
        Seek                  = _ => { },
        Skip                  = _ => { },
        SetVolume             = _ => { },
        ToggleMute            = () => { },
        SetBrightness         = _ => { },
        SetContrast           = contrast ?? (_ => { }),
        SetGamma              = gamma ?? (_ => { }),
        SetSharpness          = _ => { },
        SetSaturation         = _ => { },
        SetZoom               = _ => { },
        SetVideoFraming       = videoFraming ?? (_ => { }),
        SetAudioBoost         = _ => { },
        SetPlaybackSpeed      = _ => { },
        ToggleSubtitles       = () => { },
        SetAudioTrack         = _ => { },
        SetSubtitleTrack      = _ => { },
        SeekToChapter         = _ => { },
        SetEqPreset           = _ => { },
        SetReverbPreset       = _ => { },
        SetMusicReverbPreset  = _ => { },
        SetMusicReverbStrength = _ => { },
        SetMusicReverbDryLevel = _ => { },
        SetMusicReverbPreDelayMs = _ => { },
        SetMusicReverbBypass = _ => { },
        SetMusicVocalRemovalMode = _ => { },
        PlayAdjacent          = _ => { },
        Enqueue               = _ => { },
        RemoveFromQueue       = _ => { },
        MoveQueueItem         = (_, _) => { },
        ClearQueue            = () => { },
        ClearPlaybackHistory  = _ => { },
        MarkWatchedHistory    = (_, _) => { },
        GetDisplayDiagnostics = () => new DisplayDiagnostics(),
        FixAudio              = () => { },
        PlayMusic             = (_, _) => { },
        PauseMusic            = () => { },
        StopMusic             = () => { },
        GetMusicStatus        = () => new MusicStatus(false, false, string.Empty, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty, -1, 0, 1.0, 1.0, 0.0, false, false),
        SeekMusic             = _ => { },
        SetMusicVolume        = _ => { },
        SetMusicBoost         = _ => { },
        SetMusicNextTrack     = _ => { },
        RadioSearch           = (_, _, _, _, _) => Task.FromResult(new List<RadioStation>()),
        RadioTopStations      = (_, _) => Task.FromResult(new List<RadioStation>()),
        RadioGetTags          = _ => Task.FromResult(new List<string>()),
        RadioGetCountries     = () => Task.FromResult(new List<(string Code, string Name)>()),
        RadioPlay             = radioPlay ?? ((_, _) => { }),
        RadioStop             = () => { },
        RadioSetVolume        = _ => { },
        RadioSetBoost         = _ => { },
        RadioGetStatus        = () => new RadioStatus(false, string.Empty, string.Empty, string.Empty, 1, 1, 0, false, string.Empty, -1, 0),
        RadioGetFavorites     = () => new List<RadioStation>(),
        RadioToggleFavorite   = _ => { },
        RadioIsFavorite       = _ => false,
        RadioIsFavoriteByUrl  = _ => false,
        RadioIsFavoriteByName = (_, _) => false,
        RadioNotifyAlive      = () => { },
        RadioResolveUrl       = (_, _) => Task.FromResult(string.Empty),
        RadioSetReverbPreset  = _ => { },
        SetMusicEqPreset      = _ => { },
        RadioSetEqPreset      = _ => { },
        SaveExpertMode        = _ => { },
        SaveDebugMode         = _ => { },
        SaveSettings          = _ => { },
        RestartApp            = () => { },
                RestartServer         = () => { },
    };

    private sealed class TestPodcastHttpMessageHandler : HttpMessageHandler
    {
        private readonly object _requestGate = new();

        internal List<Uri> RequestedUris { get; } = [];
        internal List<(Uri Uri, string? IfNoneMatch, DateTimeOffset? IfModifiedSince)> RequestedRequests { get; } = [];

        internal Func<HttpRequestMessage, HttpResponseMessage> ResponseFactory { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<rss><channel /></rss>"),
            };
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponseFactory { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_requestGate)
            {
                RequestedUris.Add(request.RequestUri!);
                RequestedRequests.Add((
                    request.RequestUri!,
                    request.Headers.IfNoneMatch.FirstOrDefault()?.ToString(),
                    request.Headers.IfModifiedSince));
            }

            var asyncFactory = AsyncResponseFactory;
            if (asyncFactory is not null)
                return await asyncFactory(request, cancellationToken).ConfigureAwait(false);

            return ResponseFactory(request);
        }
    }

    private sealed class TestPodcastCatalogHttpMessageHandler : HttpMessageHandler
    {
        private readonly object _requestGate = new();

        internal List<Uri> RequestedUris { get; } = [];
        internal int RequestedCount
        {
            get
            {
                lock (_requestGate)
                    return RequestedUris.Count;
            }
        }

        internal Func<HttpRequestMessage, HttpResponseMessage> ResponseFactory { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"resultCount\":0,\"results\":[]}"),
            };
        internal Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>? AsyncResponseFactory { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            lock (_requestGate)
                RequestedUris.Add(request.RequestUri!);

            var asyncFactory = AsyncResponseFactory;
            if (asyncFactory is not null)
                return await asyncFactory(request, cancellationToken).ConfigureAwait(false);

            return ResponseFactory(request);
        }
    }

    private sealed class TestPodcastHostResolver : IPodcastHostResolver
    {
        private readonly Dictionary<string, IPAddress[]> _addresses = new(StringComparer.OrdinalIgnoreCase);

        internal void Set(string host, params IPAddress[] addresses)
            => _addresses[host] = addresses;

        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var addresses = _addresses.TryGetValue(host, out var configured)
                ? configured
                : [IPAddress.Parse("93.184.216.34")];
            return Task.FromResult(addresses);
        }
    }

    private sealed class TestPodcastCacheTimeProvider : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _utcNow = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow()
        {
            lock (_gate)
                return _utcNow;
        }

        internal void Advance(TimeSpan amount)
        {
            lock (_gate)
                _utcNow += amount;
        }
    }
}
