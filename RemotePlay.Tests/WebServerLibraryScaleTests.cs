using System.Diagnostics;
using System.Net;
using System.Text.Json;
using RemotePlay;
using RemotePlay.Models;
using Xunit;
using Xunit.Abstractions;

namespace RemotePlay.Tests;

public sealed class WebServerLibraryScaleTests(ITestOutputHelper output)
{
    [Fact]
    public async Task LargeDecadeLibraryRescanIndexesAndSearchesAllFiles()
    {
        const int decadeCount = 10;
        const int filesPerDecade = 125;
        const int expectedFileCount = decadeCount * filesPerDecade;
        var uniqueMarker = Guid.NewGuid().ToString("N");
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            "RemotePlayLibraryScaleTests",
            Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var targetDecade = Path.Combine(moviesRoot, "@Master.Movies", "1940s");
        var targetName = $"ScaleTarget-{uniqueMarker}";
        var targetPath = Path.Combine(targetDecade, targetName + ".mp4");
        var indexCacheDirectory = Path.Combine(temporaryDirectory, "cache");
        var indexCachePath = Path.Combine(indexCacheDirectory, "library-index.json");
        Directory.CreateDirectory(targetDecade);
        Directory.CreateDirectory(indexCacheDirectory);

        for (var decadeIndex = 0; decadeIndex < decadeCount; decadeIndex++)
        {
            var decade = 1920 + (decadeIndex * 10);
            var decadeDirectory = Path.Combine(moviesRoot, "@Master.Movies", $"{decade}s");
            Directory.CreateDirectory(decadeDirectory);
            for (var fileIndex = 0; fileIndex < filesPerDecade; fileIndex++)
            {
                var name = decade == 1940 && fileIndex == 0
                    ? targetName
                    : $"ScaleMovie-{decade}-{fileIndex:D4}";
                File.WriteAllBytes(Path.Combine(decadeDirectory, name + ".mp4"), [0x52, 0x50, 0x01]);
            }
        }

        var managedMemoryBefore = GC.GetTotalMemory(forceFullCollection: true);
        using var process = Process.GetCurrentProcess();
        var privateMemoryBefore = process.PrivateMemorySize64;
        HttpClient? client = null;
        WebServer? server = null;
        try
        {
            var started = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    LibraryPageSize = 25,
                    EnableLibraryPaging = true,
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: indexCachePath));
            server = started.Server;
            client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            var status = await WaitForLibraryScanAsync(client, timeout.Token);

            Assert.Equal(expectedFileCount, status.IndexedFiles);
            Assert.Equal(expectedFileCount, status.ScannedFiles);
            Assert.True(status.ScannedFolders >= decadeCount);
            Assert.True(status.ScanDurationMs >= 0);
            Assert.Empty(status.LastError);

            var managedMemoryAfter = GC.GetTotalMemory(forceFullCollection: true);
            process.Refresh();
            var privateMemoryAfter = process.PrivateMemorySize64;
            output.WriteLine(
                $"Scanned {status.IndexedFiles} decade-organized videos in {status.ScanDurationMs} ms; "
                + $"managed heap delta {managedMemoryAfter - managedMemoryBefore:N0} bytes; "
                + $"process private-memory delta {privateMemoryAfter - privateMemoryBefore:N0} bytes.");

            using var searchResponse = await client.GetAsync(
                "/api/search?q=" + Uri.EscapeDataString(uniqueMarker),
                timeout.Token);
            Assert.Equal(HttpStatusCode.OK, searchResponse.StatusCode);
            using var searchJson = JsonDocument.Parse(
                await searchResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(1, searchJson.RootElement.GetProperty("totalFiles").GetInt32());

            using var scopedSearchResponse = await client.GetAsync(
                "/api/search?q=ScaleMovie&dir="
                    + Uri.EscapeDataString(WebPathHelpers.EncodePath(targetDecade)),
                timeout.Token);
            Assert.Equal(HttpStatusCode.OK, scopedSearchResponse.StatusCode);
            using var scopedSearchJson = JsonDocument.Parse(
                await scopedSearchResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(filesPerDecade - 1, scopedSearchJson.RootElement.GetProperty("totalFiles").GetInt32());

            var browsedNames = new HashSet<string>(StringComparer.Ordinal);
            for (var offset = 0; offset < filesPerDecade; offset += 25)
            {
                using var browseResponse = await client.GetAsync(
                    "/api/browse?dir="
                        + Uri.EscapeDataString(WebPathHelpers.EncodePath(targetDecade))
                        + "&offset="
                        + offset,
                    timeout.Token);
                Assert.Equal(HttpStatusCode.OK, browseResponse.StatusCode);
                using var browseJson = JsonDocument.Parse(
                    await browseResponse.Content.ReadAsStringAsync(timeout.Token));
                var browse = browseJson.RootElement;
                Assert.Equal(filesPerDecade, browse.GetProperty("totalFiles").GetInt32());
                Assert.Equal(offset + 25 < filesPerDecade, browse.GetProperty("hasMoreFiles").GetBoolean());
                foreach (var file in browse.GetProperty("files").EnumerateArray())
                {
                    Assert.Equal(3, file.GetProperty("sizeBytes").GetInt64());
                    Assert.True(browsedNames.Add(file.GetProperty("name").GetString()!));
                }
            }

            Assert.Equal(filesPerDecade, browsedNames.Count);
            Assert.Contains(targetName, browsedNames);
        }
        finally
        {
            client?.Dispose();
            server?.Stop();
            await DeleteTemporaryDirectoryAsync(temporaryDirectory);
        }
    }

    [Fact]
    public async Task ScopedSearchUsesCachedFileSizesWhenVideosAreUnavailable()
    {
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(), "RemotePlayLibraryCacheTests", Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var searchDirectory = Path.Combine(moviesRoot, "@Master.Movies", "2000s");
        var linkPath = Path.Combine(searchDirectory, "2026 - Linked.rplink");
        var regularPath = Path.Combine(searchDirectory, "2026 - Regular.mkv");
        var linkedTarget = Path.Combine(moviesRoot, "@Master.Movies", "other", "Linked.mkv");
        var linkedSeriesPath = Path.Combine(searchDirectory, "2026 - Linked Series.rplink");
        var linkedSeriesTarget = Path.Combine(moviesRoot, "@Master.Series", "2000s", "2026 - Linked Series");
        var cachedScanUtc = DateTimeOffset.UtcNow.AddDays(-1);
        var indexCachePath = Path.Combine(temporaryDirectory, "library-index.json");
        Directory.CreateDirectory(searchDirectory);
        File.WriteAllText(indexCachePath, JsonSerializer.Serialize(new LibraryIndexCache
        {
            RootPath = moviesRoot,
            CreatedUtc = cachedScanUtc,
            Files =
            [
                new LibraryFile("2026 - Linked", linkedTarget, WebPathHelpers.EncodePath(linkedTarget),
                    "2000s", "2026 - Linked", 123, IsLink: true, LinkSourcePath: linkPath),
                new LibraryFile("2026 - Regular", regularPath, WebPathHelpers.EncodePath(regularPath),
                    "2000s", "2026 - Regular", 456),
                new LibraryFile("2026 - Outside", linkedTarget + ".other", "", "other",
                    "2026 - Outside", 789),
                new LibraryFile("2026 - Series Episode 1", Path.Combine(linkedSeriesTarget, "Episode 1.mkv"),
                    "", "2026 - Linked Series", "2026 - Linked Series Episode 1", 321,
                    IsLink: true, LinkSourcePath: linkedSeriesPath),
                new LibraryFile("2026 - Series Episode 2", Path.Combine(linkedSeriesTarget, "Episode 2.mkv"),
                    "", "2026 - Linked Series", "2026 - Linked Series Episode 2", 654,
                    IsLink: true, LinkSourcePath: linkedSeriesPath),
            ],
        }));

        WebServer? server = null;
        try
        {
            var started = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    EnableLibraryPaging = true,
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: indexCachePath));
            server = started.Server;
            using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (server.LibraryStatus.CompletedUtc != cachedScanUtc)
                await Task.Delay(20, timeout.Token);

            var url = "/api/search?q=2026&limit=1&dir="
                    + Uri.EscapeDataString(WebPathHelpers.EncodePath(searchDirectory));
            using var firstResponse = await client.GetAsync(url, timeout.Token);
            firstResponse.EnsureSuccessStatusCode();
            using var first = JsonDocument.Parse(await firstResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(2, first.RootElement.GetProperty("totalFiles").GetInt32());
            Assert.True(first.RootElement.GetProperty("hasMoreFiles").GetBoolean());
            var linked = first.RootElement.GetProperty("files")[0];
            Assert.Equal(123, linked.GetProperty("sizeBytes").GetInt64());
            Assert.True(linked.GetProperty("isLink").GetBoolean());
            Assert.Equal(linkPath, WebPathHelpers.DecodePath(linked.GetProperty("linkPath").GetString()!));
            Assert.Equal(linkedTarget, WebPathHelpers.DecodePath(linked.GetProperty("path").GetString()!));

            using var secondResponse = await client.GetAsync(url + "&offset=1", timeout.Token);
            secondResponse.EnsureSuccessStatusCode();
            using var second = JsonDocument.Parse(await secondResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(456, second.RootElement.GetProperty("files")[0].GetProperty("sizeBytes").GetInt64());
            Assert.False(second.RootElement.GetProperty("hasMoreFiles").GetBoolean());
        }
        finally
        {
            server?.Stop();
            await DeleteTemporaryDirectoryAsync(temporaryDirectory);
        }
    }

    [Fact]
    public async Task ScopedSearchInMasterMoviesExcludesSeriesFromFolderLinks()
    {
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(), "RemotePlayLibrarySearchScopeTests", Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var movieDecade = Path.Combine(moviesRoot, "@Master.Movies", "2000s");
        var movieArchive = Path.Combine(moviesRoot, "@Master.Movies", "Archive");
        var seriesFolder = Path.Combine(moviesRoot, "@Master.Series", "2000s", "2026 - Test Series");
        Directory.CreateDirectory(movieDecade);
        Directory.CreateDirectory(movieArchive);
        Directory.CreateDirectory(seriesFolder);

        File.WriteAllBytes(Path.Combine(movieDecade, "2026 - Regular Movie.mkv"), [0x52, 0x50, 0x01]);
        var linkedMovieTarget = Path.Combine(movieArchive, "2026 - Linked Movie.mkv");
        File.WriteAllBytes(linkedMovieTarget, [0x52, 0x50, 0x02]);
        RplinkHelper.Create(Path.Combine(movieDecade, "2026 - Linked Movie.rplink"), linkedMovieTarget);
        File.WriteAllBytes(Path.Combine(seriesFolder, "Episode 2026.mkv"), [0x52, 0x50, 0x03]);
        RplinkHelper.Create(
            Path.Combine(movieDecade, "2026 - Test Series.rplink"),
            seriesFolder);

        WebServer? server = null;
        try
        {
            var started = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: Path.Combine(temporaryDirectory, "library-index.json")));
            server = started.Server;
            using var client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await WaitForLibraryScanAsync(client, timeout.Token);

            using var globalResponse = await client.GetAsync("/api/search?q=2026", timeout.Token);
            globalResponse.EnsureSuccessStatusCode();
            using var globalSearch = JsonDocument.Parse(
                await globalResponse.Content.ReadAsStringAsync(timeout.Token));
            Assert.Equal(3, globalSearch.RootElement.GetProperty("totalFiles").GetInt32());
            var searchFolder = Assert.Single(
                globalSearch.RootElement.GetProperty("folders").EnumerateArray().ToArray());
            Assert.Equal(
                seriesFolder,
                WebPathHelpers.DecodePath(searchFolder.GetProperty("dir").GetString()!));

            var scopedUrl = "/api/search?q=2026&dir="
                + Uri.EscapeDataString(WebPathHelpers.EncodePath(movieDecade));
            using var scopedResponse = await client.GetAsync(scopedUrl, timeout.Token);
            scopedResponse.EnsureSuccessStatusCode();
            using var scopedSearch = JsonDocument.Parse(
                await scopedResponse.Content.ReadAsStringAsync(timeout.Token));
            var files = scopedSearch.RootElement.GetProperty("files").EnumerateArray().ToArray();
            Assert.Equal(2, scopedSearch.RootElement.GetProperty("totalFiles").GetInt32());
            Assert.Equal(
                ["2026 - Linked Movie", "2026 - Regular Movie"],
                files.Select(file => file.GetProperty("name").GetString()!).ToArray());
        }
        finally
        {
            server?.Stop();
            await DeleteTemporaryDirectoryAsync(temporaryDirectory);
        }
    }

    [Fact]
    public async Task ExistingEmptyIndexCacheSkipsStartupRescan()
    {
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            "RemotePlayLibraryCacheTests",
            Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var indexCachePath = Path.Combine(temporaryDirectory, "library-index.json");
        var cachedScanUtc = DateTimeOffset.UtcNow.AddDays(-10);
        Directory.CreateDirectory(moviesRoot);
        File.WriteAllBytes(Path.Combine(moviesRoot, "Must Not BeIndexed.mkv"), [0x52, 0x50, 0x01]);
        File.WriteAllText(indexCachePath, JsonSerializer.Serialize(new LibraryIndexCache
        {
            RootPath = moviesRoot,
            CreatedUtc = cachedScanUtc,
            Files = [],
        }));

        WebServer? server = null;
        try
        {
            server = WebServerTestServer.Start(port => new WebServer(
                new AppConfig
                {
                    Port = port,
                    AdditionalMoviesPaths = [moviesRoot],
                    MaxRequestsPerIpPerWindow = 0,
                },
                WebServerApiTests.BuildStubCallbacks(),
                podcastTopPoolCacheFilePath: Path.Combine(temporaryDirectory, "podcast-top-pool.json"),
                libraryIndexCacheFilePath: indexCachePath)).Server;

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (server.LibraryStatus.CompletedUtc != cachedScanUtc)
                await Task.Delay(20, timeout.Token);

            Assert.False(server.LibraryStatus.IsScanning);
            Assert.Equal(0, server.LibraryStatus.IndexedFiles);
        }
        finally
        {
            server?.Stop();
            await DeleteTemporaryDirectoryAsync(temporaryDirectory);
        }
    }

    [Fact]
    public void CachedResolutionHandles800NestedMovieLinksPromptly()
    {
        const int movieCount = 800;
        var temporaryDirectory = Path.Combine(
            Path.GetTempPath(),
            "RemotePlayLibraryScaleTests",
            Guid.NewGuid().ToString("N"));
        var moviesRoot = Path.Combine(temporaryDirectory, "movies");
        var masterMovies = Path.Combine(moviesRoot, "@Master.Movies");
        var linkFolder = Path.Combine(moviesRoot, "Genres", "Action", "Movies");
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(linkFolder);

        for (var movieIndex = 0; movieIndex < movieCount; movieIndex++)
        {
            var movieName = $"NestedMovie-{movieIndex:D4}";
            var collectionDirectory = Path.Combine(masterMovies, $"Collection-{movieIndex / 50:D2}");
            Directory.CreateDirectory(collectionDirectory);
            File.WriteAllBytes(Path.Combine(collectionDirectory, movieName + ".mp4"), [0x52, 0x50, 0x01]);
            File.WriteAllText(Path.Combine(linkFolder, movieName + ".rplink"), "@Movie");
        }

        try
        {
            var targetLookupCache = new RplinkHelper.TargetLookupCache();
            var stopwatch = Stopwatch.StartNew();
            for (var movieIndex = 0; movieIndex < movieCount; movieIndex++)
            {
                var movieName = $"NestedMovie-{movieIndex:D4}";
                var linkPath = Path.Combine(linkFolder, movieName + ".rplink");
                var inspection = RplinkHelper.InspectTarget(linkPath, targetLookupCache);
                Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
                Assert.Equal(
                    Path.Combine(masterMovies, $"Collection-{movieIndex / 50:D2}", movieName + ".mp4"),
                    inspection.ResolvedTarget);
            }

            stopwatch.Stop();
            output.WriteLine($"Resolved {movieCount} nested movie links in {stopwatch.Elapsed}.");
            Assert.True(
                stopwatch.Elapsed < TimeSpan.FromSeconds(30),
                $"Resolving {movieCount} nested movie links took {stopwatch.Elapsed}.");
        }
        finally
        {
            if (Directory.Exists(temporaryDirectory))
                Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    private static async Task DeleteTemporaryDirectoryAsync(string path)
    {
        const int maxRetries = 20;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(path))
                    Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < maxRetries)
            {
                await Task.Delay(100);
            }
        }
    }

    private static async Task<LibraryScanSnapshot> WaitForLibraryScanAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            using var response = await client.GetAsync("/api/library-status", cancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(
                await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var isScanning = root.GetProperty("IsScanning").GetBoolean();
            var startedUtc = root.GetProperty("StartedUtc").ValueKind != JsonValueKind.Null;
            var completedUtc = root.GetProperty("CompletedUtc").ValueKind != JsonValueKind.Null;
            var lastError = root.GetProperty("LastError").GetString() ?? string.Empty;

            if (!isScanning && startedUtc && completedUtc)
            {
                return new LibraryScanSnapshot(
                    root.GetProperty("IndexedFiles").GetInt32(),
                    root.GetProperty("ScannedFiles").GetInt32(),
                    root.GetProperty("ScannedFolders").GetInt32(),
                    root.GetProperty("ScanDurationMs").GetInt64(),
                    lastError);
            }

            if (!isScanning && !string.IsNullOrWhiteSpace(lastError))
                throw new InvalidOperationException($"Library scan failed: {lastError}");

            await Task.Delay(25, cancellationToken);
        }
    }

    private sealed record LibraryScanSnapshot(
        int IndexedFiles,
        int ScannedFiles,
        int ScannedFolders,
        long ScanDurationMs,
        string LastError);
}
