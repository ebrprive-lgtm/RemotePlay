using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RemotePlay.Models;
using RemotePlay.Services;
using Xunit;

namespace RemotePlay.Tests;

public sealed partial class MusicDynamicFolderTests
{
    // ── Expand (/api/music/dynamic/expand) ───────────────────────────────────

    [Fact]
    public async Task Expand_MissingPath_Returns400()
    {
        var response = await _client.GetAsync("/api/music/dynamic/expand");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Expand_NonExistentFile_Returns404()
    {
        var fakePath = Path.Combine(_tempRoot, "ghost.rpDynamic");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(fakePath)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Expand_EmptyMusicIndex_ReturnsEmptyTrackList()
    {
        var filePath = CreateRpDynamicFile("EmptyList", """{"name":"EmptyList","count":20,"sort":"random","mode":"sample","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, doc.RootElement.GetProperty("tracks").GetArrayLength());
    }

    [Fact]
    public async Task Expand_ResponseContainsNameField()
    {
        var filePath = CreateRpDynamicFile("NameInResp",
            """{"name":"My Cool List","count":10,"sort":"random","mode":"sample","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.Equal("My Cool List", doc.RootElement.GetProperty("name").GetString());
    }

    [Fact]
    public async Task Expand_ResponseContainsTotalField()
    {
        var filePath = CreateRpDynamicFile("TotalField",
            """{"name":"TotalField","count":10,"sort":"random","mode":"sample","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.True(doc.RootElement.TryGetProperty("total", out _));
    }

    [Fact]
    public async Task Expand_SampleMode_RespectsCountLimit()
    {
        // Seed 5 tracks and request only 3 via sample mode with count=3
        var trackDir = SeedMusicIndex("CountLimit", 5);
        var filePath = CreateRpDynamicFile("LimitList",
            """{"name":"LimitList","count":3,"sort":"random","mode":"sample","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, doc.RootElement.GetProperty("tracks").GetArrayLength());
    }

    [Fact]
    public async Task Expand_AllMode_ReturnsAllCandidates()
    {
        var trackDir = SeedMusicIndex("AllMode", 4);
        var filePath = CreateRpDynamicFile("AllList",
            """{"name":"AllList","count":1,"sort":"random","mode":"all","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        // mode=all ignores count; all 4 tracks should be returned
        Assert.Equal(4, doc.RootElement.GetProperty("tracks").GetArrayLength());
    }

    [Fact]
    public async Task Expand_RecursiveTrue_IncludesTracksInSubdirectories()
    {
        // Inject a track that lives in a subdirectory under _tempRoot.
        var subDir = Path.Combine(_tempRoot, "Recursive", "sub");
        Directory.CreateDirectory(subDir);
        var trackPath = Path.Combine(subDir, "deeptrack.mp3");
        File.WriteAllText(trackPath, string.Empty);
        InjectMusicIndex([MakeMusicFile("deeptrack", trackPath)]);

        var filePath = CreateRpDynamicFile("RecursiveList",
            """{"name":"RecursiveList","count":20,"sort":"random","mode":"all","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("deeptrack", trackNames);
    }

    [Fact]
    public async Task Expand_RecursiveFalse_ExcludesTracksInSubdirectories()
    {
        // Inject one direct track (sits directly in _tempRoot) and one deep track.
        var directPath = Path.Combine(_tempRoot, "directtrack.mp3");
        File.WriteAllText(directPath, string.Empty);
        var subDir = Path.Combine(_tempRoot, "NonRecursiveSub");
        Directory.CreateDirectory(subDir);
        var deepPath = Path.Combine(subDir, "deeptrack2.mp3");
        File.WriteAllText(deepPath, string.Empty);

        InjectMusicIndex([
            MakeMusicFile("directtrack", directPath),
            MakeMusicFile("deeptrack2",  deepPath),
        ]);

        var filePath = CreateRpDynamicFile("NonRecursiveList",
            """{"name":"NonRecursiveList","count":20,"sort":"random","mode":"all","recursive":false}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("directtrack", trackNames);
        Assert.DoesNotContain("deeptrack2", trackNames);
    }

    [Fact]
    public async Task Expand_IncludeFilter_OnlyReturnsTracks_FromMatchingFolders()
    {
        var jazzDir = Path.Combine(_tempRoot, "jazz");
        var rockDir = Path.Combine(_tempRoot, "rock");
        Directory.CreateDirectory(jazzDir);
        Directory.CreateDirectory(rockDir);

        var jazzPath = Path.Combine(jazzDir, "jazzsong.mp3");
        var rockPath = Path.Combine(rockDir, "rocksong.mp3");
        File.WriteAllText(jazzPath, string.Empty);
        File.WriteAllText(rockPath, string.Empty);

        InjectMusicIndex([
            MakeMusicFile("jazzsong", jazzPath),
            MakeMusicFile("rocksong", rockPath),
        ]);

        var filePath = CreateRpDynamicFile("JazzOnly",
            """{"name":"JazzOnly","count":20,"sort":"random","mode":"all","recursive":true,"include":["jazz"]}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("jazzsong", trackNames);
        Assert.DoesNotContain("rocksong", trackNames);
    }

    [Fact]
    public async Task Expand_ExcludeFilter_SkipsTracks_FromMatchingFolders()
    {
        var classicDir = Path.Combine(_tempRoot, "classical");
        var popDir     = Path.Combine(_tempRoot, "pop");
        Directory.CreateDirectory(classicDir);
        Directory.CreateDirectory(popDir);

        var classPath = Path.Combine(classicDir, "classsong.mp3");
        var popPath   = Path.Combine(popDir,     "popsong.mp3");
        File.WriteAllText(classPath, string.Empty);
        File.WriteAllText(popPath,   string.Empty);

        InjectMusicIndex([
            MakeMusicFile("classsong", classPath),
            MakeMusicFile("popsong",   popPath),
        ]);

        var filePath = CreateRpDynamicFile("NoClassical",
            """{"name":"NoClassical","count":20,"sort":"random","mode":"all","recursive":true,"exclude":["classical"]}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("popsong", trackNames);
        Assert.DoesNotContain("classsong", trackNames);
    }

    [Fact]
    public async Task Expand_WritesLastExpandedTimestampToFile()
    {
        var filePath = CreateRpDynamicFile("LastExpandedWrite",
            """{"name":"LastExpandedWrite","count":10,"sort":"random","mode":"sample","recursive":true}""");

        await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");

        var json = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("lastExpanded", out var leProp));
        Assert.False(string.IsNullOrWhiteSpace(leProp.GetString()));
    }

    [Fact]
    public async Task Expand_WritesLastCountToFile()
    {
        var trackDir = SeedMusicIndex("LastCountWrite", 2);
        var filePath = CreateRpDynamicFile("LastCountList",
            """{"name":"LastCountList","count":20,"sort":"random","mode":"all","recursive":true}""");

        await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");

        var json = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(json);
        Assert.True(doc.RootElement.TryGetProperty("lastCount", out var lcProp));
        Assert.Equal(2, lcProp.GetInt32());
    }

    [Fact]
    public async Task Expand_TrackEntry_ContainsNameAndPathFields()
    {
        SeedMusicIndex("TrackFields", 1);
        var filePath = CreateRpDynamicFile("TrackFieldList",
            """{"name":"TrackFieldList","count":10,"sort":"random","mode":"all","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var track = doc.RootElement.GetProperty("tracks").EnumerateArray().First();
        Assert.True(track.TryGetProperty("name", out _));
        Assert.True(track.TryGetProperty("path", out _));
    }

    [Fact]
    public async Task Expand_AlphabeticalSort_TracksReturnedInOrder()
    {
        var dir = Path.Combine(_tempRoot, "AlphaTracks");
        Directory.CreateDirectory(dir);
        var zPath = Path.Combine(dir, "zzz.mp3");
        var aPath = Path.Combine(dir, "aaa.mp3");
        var mPath = Path.Combine(dir, "mmm.mp3");
        File.WriteAllText(zPath, string.Empty);
        File.WriteAllText(aPath, string.Empty);
        File.WriteAllText(mPath, string.Empty);

        // Inject in reverse order to confirm sorting is by the handler, not insertion order.
        InjectMusicIndex([
            MakeMusicFile("zzz", zPath),
            MakeMusicFile("mmm", mPath),
            MakeMusicFile("aaa", aPath),
        ]);

        var filePath = CreateRpDynamicFile("AlphaList",
            """{"name":"AlphaList","count":20,"sort":"alphabetical","mode":"all","recursive":true}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var names = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        var ourNames = names.Where(n => n is "aaa" or "mmm" or "zzz").ToList();
        Assert.Equal(["aaa", "mmm", "zzz"], ourNames);
    }

    [Fact]
    public async Task Expand_IncludeAndExcludeFilters_BothApplied()
    {
        // Two folders both matching include="blues"; one also matches exclude="live".
        var includedDir  = Path.Combine(_tempRoot, "blues");
        var alsoExcluded = Path.Combine(_tempRoot, "blues_live");
        Directory.CreateDirectory(includedDir);
        Directory.CreateDirectory(alsoExcluded);

        var studioPath = Path.Combine(includedDir,  "bluestudio.mp3");
        var livePath   = Path.Combine(alsoExcluded, "blueslive.mp3");
        File.WriteAllText(studioPath, string.Empty);
        File.WriteAllText(livePath,   string.Empty);

        InjectMusicIndex([
            MakeMusicFile("bluestudio", studioPath),
            MakeMusicFile("blueslive",  livePath),
        ]);

        var filePath = CreateRpDynamicFile("BluesNoLive",
            """{"name":"BluesNoLive","count":20,"sort":"random","mode":"all","recursive":true,"include":["blues"],"exclude":["live"]}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("bluestudio", trackNames);
        Assert.DoesNotContain("blueslive", trackNames);
    }

    [Fact]
    public async Task Expand_YearFromFilter_ExcludesTracksOutsideRange()
    {
        var dir = Path.Combine(_tempRoot, "YearFrom");
        Directory.CreateDirectory(dir);
        var oldPath = Path.Combine(dir, "old.mp3");
        var newPath = Path.Combine(dir, "new.mp3");
        File.WriteAllText(oldPath, string.Empty);
        File.WriteAllText(newPath, string.Empty);

        InjectMusicIndex([
            MakeMusicFile("old", oldPath, year: 1990u, duration: 200),
            MakeMusicFile("new", newPath, year: 2010u, duration: 200),
        ]);

        var filePath = CreateRpDynamicFile("YearFromFilter",
            """{"name":"YearFromFilter","count":20,"sort":"random","mode":"all","recursive":true,"yearFrom":2000}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("new", trackNames);
        Assert.DoesNotContain("old", trackNames);
    }

    [Fact]
    public async Task Expand_YearToFilter_ExcludesTracksOutsideRange()
    {
        var dir = Path.Combine(_tempRoot, "YearTo");
        Directory.CreateDirectory(dir);
        var oldPath = Path.Combine(dir, "old.mp3");
        var newPath = Path.Combine(dir, "new.mp3");
        File.WriteAllText(oldPath, string.Empty);
        File.WriteAllText(newPath, string.Empty);

        InjectMusicIndex([
            MakeMusicFile("old", oldPath, year: 1990u, duration: 200),
            MakeMusicFile("new", newPath, year: 2010u, duration: 200),
        ]);

        var filePath = CreateRpDynamicFile("YearToFilter",
            """{"name":"YearToFilter","count":20,"sort":"random","mode":"all","recursive":true,"yearTo":1999}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("old", trackNames);
        Assert.DoesNotContain("new", trackNames);
    }

    [Fact]
    public async Task Expand_YearFilter_ExcludesUnenrichedTracks()
    {
        var dir = Path.Combine(_tempRoot, "YearUnenriched");
        Directory.CreateDirectory(dir);
        var unenrichedPath = Path.Combine(dir, "unenriched.mp3");
        var enrichedPath   = Path.Combine(dir, "enriched.mp3");
        File.WriteAllText(unenrichedPath, string.Empty);
        File.WriteAllText(enrichedPath,   string.Empty);

        InjectMusicIndex([
            MakeMusicFile("unenriched", unenrichedPath, year: 0u,    duration: -1),
            MakeMusicFile("enriched",   enrichedPath,   year: 2005u,  duration: 200),
        ]);

        var filePath = CreateRpDynamicFile("YearUnenrichedFilter",
            """{"name":"YearUnenrichedFilter","count":20,"sort":"random","mode":"all","recursive":true,"yearFrom":2000,"yearTo":2010}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("enriched", trackNames);
        Assert.DoesNotContain("unenriched", trackNames);
    }

    [Fact]
    public async Task Expand_MinDurationFilter_ExcludesShortTracks()
    {
        var dir = Path.Combine(_tempRoot, "MinDur");
        Directory.CreateDirectory(dir);
        var shortPath = Path.Combine(dir, "short.mp3");
        var longPath  = Path.Combine(dir, "long.mp3");
        File.WriteAllText(shortPath, string.Empty);
        File.WriteAllText(longPath,  string.Empty);

        InjectMusicIndex([
            MakeMusicFile("short", shortPath, duration: 60),
            MakeMusicFile("long",  longPath,  duration: 300),
        ]);

        var filePath = CreateRpDynamicFile("MinDurFilter",
            """{"name":"MinDurFilter","count":20,"sort":"random","mode":"all","recursive":true,"minDuration":120}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("long", trackNames);
        Assert.DoesNotContain("short", trackNames);
    }

    [Fact]
    public async Task Expand_MaxDurationFilter_ExcludesLongTracks()
    {
        var dir = Path.Combine(_tempRoot, "MaxDur");
        Directory.CreateDirectory(dir);
        var shortPath = Path.Combine(dir, "short.mp3");
        var longPath  = Path.Combine(dir, "long.mp3");
        File.WriteAllText(shortPath, string.Empty);
        File.WriteAllText(longPath,  string.Empty);

        InjectMusicIndex([
            MakeMusicFile("short", shortPath, duration: 60),
            MakeMusicFile("long",  longPath,  duration: 300),
        ]);

        var filePath = CreateRpDynamicFile("MaxDurFilter",
            """{"name":"MaxDurFilter","count":20,"sort":"random","mode":"all","recursive":true,"maxDuration":120}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("short", trackNames);
        Assert.DoesNotContain("long", trackNames);
    }

    [Fact]
    public async Task Expand_DurationFilter_ExcludesUnenrichedTracks()
    {
        var dir = Path.Combine(_tempRoot, "DurUnenriched");
        Directory.CreateDirectory(dir);
        var unenrichedPath = Path.Combine(dir, "unenriched.mp3");
        var enrichedPath   = Path.Combine(dir, "enriched.mp3");
        File.WriteAllText(unenrichedPath, string.Empty);
        File.WriteAllText(enrichedPath,   string.Empty);

        InjectMusicIndex([
            MakeMusicFile("unenriched", unenrichedPath, duration: -1),
            MakeMusicFile("enriched",   enrichedPath,   duration: 200),
        ]);

        var filePath = CreateRpDynamicFile("DurUnenrichedFilter",
            """{"name":"DurUnenrichedFilter","count":20,"sort":"random","mode":"all","recursive":true,"minDuration":100}""");

        var response = await _client.GetAsync($"/api/music/dynamic/expand?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        var trackNames = doc.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString())
            .ToList();
        Assert.Contains("enriched", trackNames);
        Assert.DoesNotContain("unenriched", trackNames);
    }
}
