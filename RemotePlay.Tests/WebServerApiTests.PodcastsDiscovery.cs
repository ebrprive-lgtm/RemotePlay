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
    [Fact]
    public async Task PodcastsCountries_ReturnsCountryDirectory()
    {
        var response = await _client.GetAsync("/api/podcasts/countries");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var hasUnitedStates = false;

        foreach (var country in doc.RootElement.EnumerateArray())
        {
            if (country.GetProperty("code").GetString() == "US")
            {
                hasUnitedStates = true;
                break;
            }
        }

        Assert.True(hasUnitedStates);
    }

    [Fact]
    public async Task PodcastsSearch_GlobalFallbackBalancesCountriesAndCachesStableDeduplicatedOrder()
    {
        var countries = new[] { "US", "GB", "CA", "AU", "DE", "FR", "ES", "IT", "NL", "BE" };
        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            var country = request.RequestUri!.AbsolutePath
                .Split('/', StringSplitOptions.RemoveEmptyEntries)[2]
                .ToUpperInvariant();
            var sharedFeedUrl = country == "GB"
                ? "https://FEEDS.test/shared.xml"
                : "https://feeds.test/shared.xml";
            var results = Enumerable.Range(0, 25)
                .Select(index => new
                {
                    name = index == 1
                        ? "Shared Top"
                        : $"{country} Top {(index == 0 ? 1 : index)}",
                    artistName = index == 1 ? "Shared Author" : $"{country} Author",
                    url = index == 1
                        ? sharedFeedUrl
                        : $"https://feeds.test/{country.ToLowerInvariant()}-{index}.xml",
                    artworkUrl100 = string.Empty,
                    genres = new[] { new { name = "News" } },
                })
                .ToArray();
            if (country == "BE")
                results = results[..1];

            var json = JsonSerializer.Serialize(new { feed = new { results } });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            };
        };

        using var firstResponse = await _client.GetAsync("/api/podcasts/search?limit=50");
        var firstJson = await firstResponse.Content.ReadAsStringAsync();
        using var firstDocument = JsonDocument.Parse(firstJson);
        var firstRoot = firstDocument.RootElement;
        var firstTitles = firstRoot.GetProperty("shows")
            .EnumerateArray()
            .Select(show => show.GetProperty("title").GetString())
            .ToArray();

        using var secondResponse = await _client.GetAsync("/api/podcasts/search?limit=5&offset=5");
        var secondJson = await secondResponse.Content.ReadAsStringAsync();
        using var secondDocument = JsonDocument.Parse(secondJson);
        var secondRoot = secondDocument.RootElement;
        var secondTitles = secondDocument.RootElement.GetProperty("shows")
            .EnumerateArray()
            .Select(show => show.GetProperty("title").GetString())
            .ToArray();
        using var stableResponse = await _client.GetAsync("/api/podcasts/search?limit=49");
        var stableJson = await stableResponse.Content.ReadAsStringAsync();
        using var stableDocument = JsonDocument.Parse(stableJson);
        var stableTitles = stableDocument.RootElement.GetProperty("shows")
            .EnumerateArray()
            .Select(show => show.GetProperty("title").GetString())
            .ToArray();

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, stableResponse.StatusCode);
        Assert.False(firstRoot.GetProperty("refreshing").GetBoolean());
        Assert.Equal(countries.Select(country => $"{country} Top 1"), firstTitles.Take(countries.Length));
        Assert.Equal(50, firstTitles.Length);
        Assert.Equal(1, firstTitles.Count(title => title == "Shared Top"));
        Assert.Equal(firstTitles.Skip(5).Take(5), secondTitles);
        Assert.Equal(firstTitles.Take(49), stableTitles);
        Assert.True(firstRoot.GetProperty("hasMore").GetBoolean());
        Assert.Equal(200, firstRoot.GetProperty("total").GetInt32());
        Assert.True(secondRoot.GetProperty("hasMore").GetBoolean());
        Assert.Equal(200, secondRoot.GetProperty("total").GetInt32());
        Assert.Equal(countries.Length, _podcastCatalogHttpHandler.RequestedUris.Count);
        Assert.All(
            _podcastCatalogHttpHandler.RequestedUris,
            uri =>
            {
                Assert.Equal("rss.marketingtools.apple.com", uri.Host);
                Assert.Contains("/top/100/", uri.AbsolutePath, StringComparison.Ordinal);
            });
    }

    [Fact]
    public async Task PodcastsSearch_ColdGlobalPoolReturnsProgressBeforeBalancedRefreshCompletes()
    {
        var secondCountryGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _podcastCatalogHttpHandler.AsyncResponseFactory = async (request, cancellationToken) =>
        {
            var country = GetPodcastChartCountry(request);
            if (country == "GB")
                await secondCountryGate.Task.WaitAsync(cancellationToken);

            return BuildPodcastTopChartResponse(country, "Progress");
        };

        try
        {
            var initialResponseTask = _client.GetAsync("/api/podcasts/search?limit=12");
            await WaitForPodcastCatalogRequestsAsync(2, TimeSpan.FromSeconds(5));

            using var initialResponse = await initialResponseTask.WaitAsync(TimeSpan.FromSeconds(5));
            var initialJson = await initialResponse.Content.ReadAsStringAsync();
            using var initialDocument = JsonDocument.Parse(initialJson);
            var initialRoot = initialDocument.RootElement;

            Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
            Assert.Equal(12, initialRoot.GetProperty("shows").GetArrayLength());
            Assert.Equal("Progress US Top 1", initialRoot.GetProperty("shows")[0].GetProperty("title").GetString());
            Assert.True(initialRoot.GetProperty("refreshing").GetBoolean());
            Assert.True(initialRoot.GetProperty("hasMore").GetBoolean());
            Assert.Equal(JsonValueKind.Null, initialRoot.GetProperty("total").ValueKind);

            using var progressResponse = await _client.GetAsync("/api/podcasts/search?limit=12")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var progressJson = await progressResponse.Content.ReadAsStringAsync();
            using var progressDocument = JsonDocument.Parse(progressJson);
            var progressRoot = progressDocument.RootElement;

            Assert.Equal(HttpStatusCode.OK, progressResponse.StatusCode);
            Assert.True(progressRoot.GetProperty("refreshing").GetBoolean());
            Assert.Equal("Progress US Top 1", progressRoot.GetProperty("shows")[0].GetProperty("title").GetString());
            Assert.Equal(2, _podcastCatalogHttpHandler.RequestedCount);

            secondCountryGate.TrySetResult(true);
            await WaitForPodcastCatalogRequestsAsync(10, TimeSpan.FromSeconds(5));
            await WaitForPodcastTopPoolCacheAsync(_podcastTopPoolCacheFile, TimeSpan.FromSeconds(5));

            using var completedResponse = await _client.GetAsync("/api/podcasts/search?limit=12");
            var completedJson = await completedResponse.Content.ReadAsStringAsync();
            using var completedDocument = JsonDocument.Parse(completedJson);
            var completedRoot = completedDocument.RootElement;
            var completedTitles = completedRoot.GetProperty("shows")
                .EnumerateArray()
                .Select(show => show.GetProperty("title").GetString())
                .ToArray();

            Assert.Equal(HttpStatusCode.OK, completedResponse.StatusCode);
            Assert.False(completedRoot.GetProperty("refreshing").GetBoolean());
            Assert.Equal(
                new[] { "Progress US Top 1", "Progress GB Top 1", "Progress CA Top 1" },
                completedTitles.Take(3));
            Assert.Equal(200, completedRoot.GetProperty("total").GetInt32());
            Assert.Equal(10, _podcastCatalogHttpHandler.RequestedCount);
        }
        finally
        {
            secondCountryGate.TrySetResult(true);
            if (_podcastCatalogHttpHandler.RequestedCount > 0)
                await WaitForPodcastCatalogRequestsAsync(10, TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task PodcastsSearch_DoesNotPersistEmptyPoolAndRecoversAfterCatalogFailure()
    {
        _podcastCatalogHttpHandler.ResponseFactory = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        using var failedResponse = await _client.GetAsync("/api/podcasts/search?limit=12");
        var failedJson = await failedResponse.Content.ReadAsStringAsync();
        using var failedDocument = JsonDocument.Parse(failedJson);

        Assert.Equal(HttpStatusCode.OK, failedResponse.StatusCode);
        Assert.Empty(failedDocument.RootElement.GetProperty("shows").EnumerateArray());
        Assert.False(File.Exists(_podcastTopPoolCacheFile));
        Assert.Equal(10, _podcastCatalogHttpHandler.RequestedCount);

        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            var country = GetPodcastChartCountry(request);
            return BuildPodcastTopChartResponse(country, "Recovered");
        };

        using var recoveredResponse = await _client.GetAsync("/api/podcasts/search?limit=12");
        var recoveredJson = await recoveredResponse.Content.ReadAsStringAsync();
        using var recoveredDocument = JsonDocument.Parse(recoveredJson);

        Assert.Equal(HttpStatusCode.OK, recoveredResponse.StatusCode);
        Assert.Equal(12, recoveredDocument.RootElement.GetProperty("shows").GetArrayLength());
        Assert.Equal("Recovered US Top 1", recoveredDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
        Assert.True(recoveredDocument.RootElement.GetProperty("refreshing").GetBoolean());
        await WaitForPodcastCatalogRequestsAsync(20, TimeSpan.FromSeconds(5));
        Assert.True(File.Exists(_podcastTopPoolCacheFile));
        Assert.Equal(20, _podcastCatalogHttpHandler.RequestedCount);
    }

    [Fact]
    public async Task PodcastsSearch_ServesPersistedPoolDuringSingleFlightPartialRefresh()
    {
        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            var country = GetPodcastChartCountry(request);
            return BuildPodcastTopChartResponse(country, "Baseline");
        };

        using var initialResponse = await _client.GetAsync("/api/podcasts/search?limit=50");
        Assert.Equal(HttpStatusCode.OK, initialResponse.StatusCode);
        Assert.True(File.Exists(_podcastTopPoolCacheFile));

        var staleSavedAt = DateTimeOffset.UtcNow.AddDays(-2);
        using (var savedDocument = JsonDocument.Parse(File.ReadAllText(_podcastTopPoolCacheFile)))
        {
            var savedShows = savedDocument.RootElement.GetProperty("Shows").Clone();
            var staleCache = JsonSerializer.Serialize(new
            {
                Version = 1,
                SavedAtUtc = staleSavedAt,
                IsPartial = false,
                SuccessfulSources = 10,
                AttemptedSources = 10,
                Shows = savedShows,
            });
            File.WriteAllText(_podcastTopPoolCacheFile, staleCache);
        }

        var refreshGate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _podcastCatalogHttpHandler.AsyncResponseFactory = async (request, cancellationToken) =>
        {
            await refreshGate.Task.WaitAsync(cancellationToken);
            var country = GetPodcastChartCountry(request);
            return country == "US"
                ? BuildPodcastTopChartResponse(country, "Partial")
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        };

        var (restartedServer, restartedPort) = WebServerTestServer.Start(port =>
            new WebServer(
            new AppConfig { Port = port },
            BuildStubCallbacks(),
            podcastFeedHttpClient: new PodcastFeedHttpClient(_podcastUpstreamClient, _podcastHostResolver),
            podcastFeedCacheTimeProvider: _podcastCacheTimeProvider,
            podcastCatalogHttpClient: _podcastCatalogHttpClient,
            podcastTopPoolCacheFilePath: _podcastTopPoolCacheFile));
        using var restartedClient = new HttpClient();
        restartedClient.BaseAddress = new Uri($"http://localhost:{restartedPort}");

        try
        {
            using var firstStaleResponse = await restartedClient.GetAsync("/api/podcasts/search?limit=5")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var firstStaleJson = await firstStaleResponse.Content.ReadAsStringAsync();
            using var firstStaleDocument = JsonDocument.Parse(firstStaleJson);

            Assert.Equal(HttpStatusCode.OK, firstStaleResponse.StatusCode);
            Assert.Equal("Baseline US Top 1", firstStaleDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
            await WaitForPodcastCatalogRequestsAsync(11, TimeSpan.FromSeconds(5));

            using var secondStaleResponse = await restartedClient.GetAsync("/api/podcasts/search?limit=5")
                .WaitAsync(TimeSpan.FromSeconds(5));
            var secondStaleJson = await secondStaleResponse.Content.ReadAsStringAsync();
            using var secondStaleDocument = JsonDocument.Parse(secondStaleJson);

            Assert.Equal(HttpStatusCode.OK, secondStaleResponse.StatusCode);
            Assert.Equal("Baseline US Top 1", secondStaleDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
            Assert.Equal(11, _podcastCatalogHttpHandler.RequestedCount);

            refreshGate.TrySetResult(true);
            await WaitForPodcastCatalogRequestsAsync(20, TimeSpan.FromSeconds(5));

            using var refreshedCache = JsonDocument.Parse(File.ReadAllText(_podcastTopPoolCacheFile));
            Assert.Equal(
                staleSavedAt,
                refreshedCache.RootElement.GetProperty("SavedAtUtc").GetDateTimeOffset());
            Assert.Equal(200, refreshedCache.RootElement.GetProperty("Shows").GetArrayLength());

            using var staleAfterFailureDocument = await WaitForPodcastRefreshStateAsync(
                restartedClient,
                "/api/podcasts/search?limit=5",
                refreshing: false,
                TimeSpan.FromSeconds(5));
            Assert.False(staleAfterFailureDocument.RootElement.GetProperty("refreshing").GetBoolean());
            Assert.Equal(
                "Baseline US Top 1",
                staleAfterFailureDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
            Assert.Equal(20, _podcastCatalogHttpHandler.RequestedCount);
        }
        finally
        {
            refreshGate.TrySetResult(true);
            if (_podcastCatalogHttpHandler.RequestedCount > 10)
                await WaitForPodcastCatalogRequestsAsync(20, TimeSpan.FromSeconds(5));
            restartedServer.Stop();
        }
    }

    [Fact]
    public async Task PodcastsSearch_CountryOnlyUsesStorefrontChart()
    {
        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            if (!request.RequestUri!.Host.Equals("rss.marketingtools.apple.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            return BuildPodcastTopChartResponse(GetPodcastChartCountry(request), "Storefront");
        };

        using var response = await _client.GetAsync("/api/podcasts/search?country=CO&limit=2");
        var json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Storefront CO Top 1", root.GetProperty("shows")[0].GetProperty("title").GetString());
        Assert.Equal("CO", root.GetProperty("shows")[0].GetProperty("country").GetString());
        Assert.Equal(2, root.GetProperty("shows").GetArrayLength());
        Assert.True(root.GetProperty("hasMore").GetBoolean());
        Assert.Equal(25, root.GetProperty("total").GetInt32());
        Assert.Single(_podcastCatalogHttpHandler.RequestedUris);
        Assert.Equal("rss.marketingtools.apple.com", _podcastCatalogHttpHandler.RequestedUris[0].Host);
        Assert.Contains(
            "/api/v2/co/podcasts/top/100/podcasts.json",
            _podcastCatalogHttpHandler.RequestedUris[0].AbsolutePath,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task PodcastsSearch_CountryChartFailureFallsBackToCountrySearch()
    {
        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            if (request.RequestUri!.Host.Equals("rss.marketingtools.apple.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

            if (!request.RequestUri.Host.Equals("itunes.apple.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            var results = Enumerable.Range(1, 200)
                .Select(index => new
                {
                    collectionName = $"Country Search Result {index}",
                    artistName = "Country Search Author",
                    feedUrl = $"https://feeds.test/country-search-{index}.xml",
                    artworkUrl100 = string.Empty,
                    primaryGenreName = "Comedy",
                    country = "COL",
                })
                .ToArray();
            var json = JsonSerializer.Serialize(new { resultCount = results.Length, results });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            };
        };

        using var response = await _client.GetAsync("/api/podcasts/search?country=CO&limit=1");
        var responseJson = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(responseJson);
        var root = document.RootElement;

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Country Search Result 1", root.GetProperty("shows")[0].GetProperty("title").GetString());
        Assert.Equal("CO", root.GetProperty("shows")[0].GetProperty("country").GetString());
        Assert.Equal(2, _podcastCatalogHttpHandler.RequestedUris.Count);
        Assert.Equal("rss.marketingtools.apple.com", _podcastCatalogHttpHandler.RequestedUris[0].Host);
        Assert.Equal("itunes.apple.com", _podcastCatalogHttpHandler.RequestedUris[1].Host);
        Assert.Contains("country=CO", _podcastCatalogHttpHandler.RequestedUris[1].Query, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PodcastsSearch_ExplicitCountryRemainsCountrySpecific()
    {
        _podcastCatalogHttpHandler.ResponseFactory = request =>
        {
            if (!request.RequestUri!.Host.Equals("itunes.apple.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.InternalServerError);

            var json = JsonSerializer.Serialize(new
            {
                resultCount = 2,
                results = new[]
                {
                    new
                    {
                        collectionName = "Country Result 1",
                        artistName = "Country Author",
                        feedUrl = "https://feeds.test/country-1.xml",
                        artworkUrl100 = string.Empty,
                        primaryGenreName = "News",
                        country = "US",
                    },
                    new
                    {
                        collectionName = "Country Result 2",
                        artistName = "Country Author",
                        feedUrl = "https://feeds.test/country-2.xml",
                        artworkUrl100 = string.Empty,
                        primaryGenreName = "News",
                        country = "US",
                    },
                },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json),
            };
        };

        using var firstResponse = await _client.GetAsync(
            "/api/podcasts/search?country=US&q=phase-three-country-specific&limit=1&offset=0");
        var firstJson = await firstResponse.Content.ReadAsStringAsync();
        using var firstDocument = JsonDocument.Parse(firstJson);
        using var secondResponse = await _client.GetAsync(
            "/api/podcasts/search?country=US&q=phase-three-country-specific&limit=1&offset=1");
        var secondJson = await secondResponse.Content.ReadAsStringAsync();
        using var secondDocument = JsonDocument.Parse(secondJson);

        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        Assert.Equal(
            "Country Result 1",
            firstDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
        Assert.Equal(
            "US",
            firstDocument.RootElement.GetProperty("shows")[0].GetProperty("country").GetString());
        Assert.True(firstDocument.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(2, firstDocument.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(
            "Country Result 2",
            secondDocument.RootElement.GetProperty("shows")[0].GetProperty("title").GetString());
        Assert.False(secondDocument.RootElement.GetProperty("hasMore").GetBoolean());
        Assert.Equal(2, secondDocument.RootElement.GetProperty("total").GetInt32());
        Assert.Equal(2, _podcastCatalogHttpHandler.RequestedUris.Count);
        Assert.All(
            _podcastCatalogHttpHandler.RequestedUris,
            uri =>
            {
                Assert.Equal("itunes.apple.com", uri.Host);
                Assert.Contains("country=US", uri.Query, StringComparison.Ordinal);
            });
    }
}
