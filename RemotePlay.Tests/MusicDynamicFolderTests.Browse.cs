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
    // ── Browse discovery (/api/music/browse) ─────────────────────────────────

    [Fact]
    public async Task Browse_AtRoot_IncludesDynamicFolderInFoldersList()
    {
        CreateRpDynamicFile("MyPlaylist", """{"name":"MyPlaylist","count":20}""");

        var response = await _client.GetAsync("/api/music/browse");
        var doc = await ParseJsonAsync(response);

        var folders = doc.RootElement.GetProperty("folders").EnumerateArray().ToList();
        Assert.Contains(folders, f =>
            f.TryGetProperty("isDynamic", out var d) && d.GetBoolean() &&
            f.TryGetProperty("name", out var n) && n.GetString() == "MyPlaylist");
    }

    [Fact]
    public async Task Browse_DynamicFolderEntry_HasIsDynamicTrue()
    {
        CreateRpDynamicFile("IsDynamicCheck", """{"name":"IsDynamicCheck","count":10}""");

        var response = await _client.GetAsync("/api/music/browse");
        var doc = await ParseJsonAsync(response);

        var folders = doc.RootElement.GetProperty("folders").EnumerateArray().ToList();
        var entry = folders.FirstOrDefault(f =>
            f.TryGetProperty("name", out var n) && n.GetString() == "IsDynamicCheck");

        Assert.True(entry.TryGetProperty("isDynamic", out var isDynamic) && isDynamic.GetBoolean());
    }

    [Fact]
    public async Task Browse_DynamicFolderEntry_ContainsExpectedFields()
    {
        CreateRpDynamicFile("FieldCheck",
            """{"name":"FieldCheck","count":7,"mode":"all","sort":"newest","include":["jazz"],"genre":"Blues","yearFrom":2000,"yearTo":2020}""");

        var response = await _client.GetAsync("/api/music/browse");
        var doc = await ParseJsonAsync(response);

        var folders = doc.RootElement.GetProperty("folders").EnumerateArray().ToList();
        var entry = folders.First(f =>
            f.TryGetProperty("name", out var n) && n.GetString() == "FieldCheck");

        Assert.Equal("all",    entry.GetProperty("mode").GetString());
        Assert.Equal("newest", entry.GetProperty("sort").GetString());
        Assert.Equal("Blues",  entry.GetProperty("genre").GetString());
        Assert.Equal(2000,     entry.GetProperty("yearFrom").GetInt32());
        Assert.Equal(2020,     entry.GetProperty("yearTo").GetInt32());
        Assert.True(entry.TryGetProperty("folder", out _));
        Assert.True(entry.TryGetProperty("dynamicPath", out _));
    }

    [Fact]
    public async Task Browse_DynamicFolderEntry_TrackCount_ReflectsLastCountAfterExpand()
    {
        // After expand the file gets a lastCount field; browse should use that value.
        CreateRpDynamicFile("CountAfterExpand",
            """{"name":"CountAfterExpand","count":50,"lastCount":3}""");

        var response = await _client.GetAsync("/api/music/browse");
        var doc = await ParseJsonAsync(response);

        var folders = doc.RootElement.GetProperty("folders").EnumerateArray().ToList();
        var entry = folders.First(f =>
            f.TryGetProperty("name", out var n) && n.GetString() == "CountAfterExpand");

        Assert.Equal(3, entry.GetProperty("trackCount").GetInt32());
    }

    [Fact]
    public async Task Browse_InSubfolder_IncludesDynamicFileLocatedThere()
    {
        var subDir = Path.Combine(_tempRoot, "SubAlbum");
        Directory.CreateDirectory(subDir);
        var filePath = Path.Combine(subDir, "SubList.rpDynamic");
        File.WriteAllText(filePath, """{"name":"SubList","count":5}""");

        // Browse the subfolder directly; the folder query param is a plain path (not Base64-encoded).
        // scanDir = subDir, so the handler scans subDir for .rpDynamic files.
        var encodedFolder = Uri.EscapeDataString(subDir);
        var response = await _client.GetAsync($"/api/music/browse?folder={encodedFolder}");
        var doc = await ParseJsonAsync(response);

        var folders = doc.RootElement.GetProperty("folders").EnumerateArray().ToList();
        Assert.Contains(folders, f =>
            f.TryGetProperty("isDynamic", out var d) && d.GetBoolean() &&
            f.TryGetProperty("name", out var n) && n.GetString() == "SubList");
    }
}
