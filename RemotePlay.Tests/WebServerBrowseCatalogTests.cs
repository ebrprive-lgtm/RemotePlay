using System.Net;
using System.Text.Json;
using RemotePlay;
using Xunit;

namespace RemotePlay.Tests;

public sealed class WebServerBrowseCatalogTests
{
    [Fact]
    public async Task Build_ResolvesSeriesLinksFromConfiguredLibraryRoot()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "RemotePlayBrowseCatalogRootTests", Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var genresMovies = Path.Combine(moviesRoot, "Genres", "Action", "Movies");
        var expectedSeries = Path.Combine(moviesRoot, "@Master.Series", "2010s", "2014 - Gotham");
        var decoySeries = Path.Combine(moviesRoot, "Genres", "@Master.Series", "2010s", "2014 - Gotham");
        var catalogPath = Path.Combine(temporaryDirectory, "browse-catalog.sqlite3");
        Directory.CreateDirectory(genresMovies);
        Directory.CreateDirectory(expectedSeries);
        Directory.CreateDirectory(decoySeries);
        File.WriteAllBytes(Path.Combine(expectedSeries, "Episode.mkv"), [0x52, 0x50, 0x01]);
        File.WriteAllBytes(Path.Combine(decoySeries, "Wrong Episode.mkv"), [0x52, 0x50, 0x02]);
        File.WriteAllText(Path.Combine(genresMovies, "2014 - Gotham.rplink"), "@Series");

        HttpClient? client = null;
        WebServer? server = null;
        try
        {
            var started = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    LibraryRescanDelayMinutes = 0,
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: Path.Combine(temporaryDirectory, "library-index.json"),
                browseCatalogFilePath: catalogPath));
            server = started.Server;
            client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var startResponse = await client.PostAsync("/api/browse-catalog/build", content: null, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);

            JsonDocument? status = null;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                status?.Dispose();
                using var statusResponse = await client.GetAsync("/api/browse-catalog/status", timeout.Token);
                Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
                status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync(timeout.Token));
                if (!status.RootElement.GetProperty("isRunning").GetBoolean())
                    break;

                await Task.Delay(20, timeout.Token);
            }

            Assert.NotNull(status);
            using (status)
            {
                Assert.False(status.RootElement.GetProperty("isRunning").GetBoolean());
                Assert.Equal(string.Empty, status.RootElement.GetProperty("lastError").GetString());
            }

            var browsePath = "/api/browse?dir=" + Uri.EscapeDataString(WebPathHelpers.EncodePath(genresMovies));
            using var browseResponse = await client.GetAsync(browsePath, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, browseResponse.StatusCode);
            using var browseJson = JsonDocument.Parse(await browseResponse.Content.ReadAsStringAsync(timeout.Token));
            var seriesFolder = browseJson.RootElement.GetProperty("folders")
                .EnumerateArray()
                .Single(folder => folder.GetProperty("name").GetString() == "2014 - Gotham");
            Assert.Equal(expectedSeries, WebPathHelpers.DecodePath(seriesFolder.GetProperty("dir").GetString()!));
        }
        finally
        {
            client?.Dispose();
            server?.Stop();
            if (Directory.Exists(temporaryDirectory))
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(temporaryDirectory, recursive: true);
                        break;
                    }
                    catch (IOException) when (attempt < 19 && Directory.Exists(temporaryDirectory))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100));
                    }
                }
            }
        }
    }

    [Fact]
    public async Task Browse_UsesLocalCatalogWhenCachedDirectoryIsUnavailable()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "RemotePlayBrowseCatalogApiTests", Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var genresMovies = Path.Combine(moviesRoot, "Genres", "Action", "Movies");
        var actorsDirectory = Path.Combine(moviesRoot, "Actors", "Test Actor");
        var bulkDirectory = Path.Combine(genresMovies, "Bulk");
        var seriesTarget = Path.Combine(moviesRoot, "@Master.Series", "Test Series");
        var targetMovie = Path.Combine(moviesRoot, "@Master.Movies", "1940s", "1940 - Cached Movie.mkv");
        var catalogPath = Path.Combine(temporaryDirectory, "browse-catalog.sqlite3");
        Directory.CreateDirectory(genresMovies);
        Directory.CreateDirectory(bulkDirectory);
        Directory.CreateDirectory(actorsDirectory);
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(targetMovie)!);
        File.WriteAllBytes(targetMovie, [0x52, 0x50, 0x01]);
        File.WriteAllText(Path.Combine(genresMovies, "1940 - Cached Movie.rplink"), "@Movie");
        File.WriteAllText(Path.Combine(genresMovies, "Test Series.rplink"), "@Series");
        File.WriteAllBytes(Path.Combine(actorsDirectory, "Actor Movie.mkv"), [0x52, 0x50, 0x02]);
        File.WriteAllBytes(Path.Combine(seriesTarget, "Series Episode.mkv"), [0x52, 0x50, 0x03]);
        for (var movieIndex = 0; movieIndex < 30; movieIndex++)
        {
            File.WriteAllBytes(
                Path.Combine(bulkDirectory, $"Bulk Movie {movieIndex:D2}.mkv"),
                [0x52, 0x50, 0x04]);
        }

        HttpClient? client = null;
        WebServer? server = null;
        try
        {
            var started = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    LibraryRescanDelayMinutes = 0,
                    LibraryPageSize = 25,
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: Path.Combine(temporaryDirectory, "library-index.json"),
                browseCatalogFilePath: catalogPath));
            server = started.Server;
            client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var settingsResponse = await client.GetAsync("/settings", timeout.Token);
            Assert.Equal(HttpStatusCode.OK, settingsResponse.StatusCode);
            var settingsHtml = await settingsResponse.Content.ReadAsStringAsync(timeout.Token);
            Assert.Contains("Build / refresh Genres and Actors catalog", settingsHtml, StringComparison.Ordinal);
            Assert.Contains("function startBrowseCatalogBuild()", settingsHtml, StringComparison.Ordinal);
            Assert.Contains("id=\"EnableLibraryPaging\"", settingsHtml, StringComparison.Ordinal);
            Assert.Contains("No progress update recently", settingsHtml, StringComparison.Ordinal);
            Assert.Contains("Could not read catalog status: HTTP", settingsHtml, StringComparison.Ordinal);
            using var apiSettingsResponse = await client.GetAsync("/api/settings", timeout.Token);
            Assert.Equal(HttpStatusCode.OK, apiSettingsResponse.StatusCode);
            using var apiSettingsJson = JsonDocument.Parse(await apiSettingsResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.False(apiSettingsJson.RootElement.GetProperty("enableLibraryPaging").GetBoolean());

            using var startResponse = await client.PostAsync("/api/browse-catalog/build", content: null, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, startResponse.StatusCode);

            JsonDocument? status = null;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(30);
            while (DateTimeOffset.UtcNow < deadline)
            {
                status?.Dispose();
                using var statusResponse = await client.GetAsync("/api/browse-catalog/status", timeout.Token);
                Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
                status = JsonDocument.Parse(await statusResponse.Content.ReadAsStringAsync(timeout.Token));
                var root = status.RootElement;
                if (!root.GetProperty("isRunning").GetBoolean())
                    break;

                await Task.Delay(20, timeout.Token);
            }

            Assert.NotNull(status);
            using (status)
            {
                Assert.False(status.RootElement.GetProperty("isRunning").GetBoolean());
                Assert.True(status.RootElement.GetProperty("hasCatalog").GetBoolean());
                Assert.Equal(string.Empty, status.RootElement.GetProperty("lastError").GetString());
                Assert.NotEqual(
                    JsonValueKind.Null,
                    status.RootElement.GetProperty("lastProgressUtc").ValueKind);
            }

            using var actorBrowseResponse = await client.GetAsync(
                "/api/browse?dir=" + Uri.EscapeDataString(WebPathHelpers.EncodePath(actorsDirectory)),
                timeout.Token);
            Assert.Equal(HttpStatusCode.OK, actorBrowseResponse.StatusCode);
            using var actorBrowseJson = JsonDocument.Parse(await actorBrowseResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal("Actor Movie", actorBrowseJson.RootElement.GetProperty("files")[0].GetProperty("name").GetString());

            Directory.Delete(genresMovies, recursive: true);
            Directory.Delete(seriesTarget, recursive: true);
            var browsePath = "/api/browse?dir=" + Uri.EscapeDataString(WebPathHelpers.EncodePath(genresMovies));
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            using var browseResponse = await client.GetAsync(browsePath, timeout.Token);
            stopwatch.Stop();
            Assert.Equal(HttpStatusCode.OK, browseResponse.StatusCode);
            using var browseJson = JsonDocument.Parse(await browseResponse.Content.ReadAsStringAsync(timeout.Token));
            var browse = browseJson.RootElement;
            Assert.Equal(1, browse.GetProperty("totalFiles").GetInt32());
            Assert.Equal("1940 - Cached Movie", browse.GetProperty("files")[0].GetProperty("name").GetString());
            Assert.True(browse.GetProperty("files")[0].GetProperty("isLink").GetBoolean());
            Assert.Contains(
                "Test Series",
                browse.GetProperty("folders")
                    .EnumerateArray()
                    .Select(folder => folder.GetProperty("name").GetString()));
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(1),
                $"Cached browse took {stopwatch.Elapsed} after the NAS directory was removed.");

            var bulkBrowsePath = "/api/browse?dir=" + Uri.EscapeDataString(WebPathHelpers.EncodePath(bulkDirectory));
            using var bulkBrowseResponse = await client.GetAsync(bulkBrowsePath, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, bulkBrowseResponse.StatusCode);
            using var bulkBrowseJson = JsonDocument.Parse(await bulkBrowseResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(30, bulkBrowseJson.RootElement.GetProperty("files").GetArrayLength());
            Assert.Equal(30, bulkBrowseJson.RootElement.GetProperty("totalFiles").GetInt32());
            Assert.False(bulkBrowseJson.RootElement.GetProperty("hasMoreFiles").GetBoolean());

            var linkedSeriesPath = "/api/browse?dir=" + Uri.EscapeDataString(WebPathHelpers.EncodePath(seriesTarget));
            using var linkedSeriesResponse = await client.GetAsync(linkedSeriesPath, timeout.Token);
            Assert.Equal(HttpStatusCode.OK, linkedSeriesResponse.StatusCode);
            using var linkedSeriesJson = JsonDocument.Parse(await linkedSeriesResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(
                "Series Episode",
                linkedSeriesJson.RootElement.GetProperty("files")[0].GetProperty("name").GetString());
        }
        finally
        {
            client?.Dispose();
            server?.Stop();
            if (Directory.Exists(temporaryDirectory))
            {
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        Directory.Delete(temporaryDirectory, recursive: true);
                        break;
                    }
                    catch (IOException) when (attempt < 19 && Directory.Exists(temporaryDirectory))
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100));
                    }
                }
            }
        }
    }
}
