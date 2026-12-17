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
    // ── Get (/api/music/dynamic  GET) ────────────────────────────────────────

    [Fact]
    public async Task Get_ExistingFile_Returns200()
    {
        var filePath = CreateRpDynamicFile("GetMe", """{"name":"GetMe","count":10}""");

        var response = await _client.GetAsync($"/api/music/dynamic?path={Q(filePath)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Get_ExistingFile_ReturnsFileContents()
    {
        var filePath = CreateRpDynamicFile("GetContents", """{"name":"GetContents","count":99}""");

        var response = await _client.GetAsync($"/api/music/dynamic?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.Equal(99, doc.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Get_MissingPathParam_Returns400()
    {
        var response = await _client.GetAsync("/api/music/dynamic");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Get_NonExistentFile_Returns404()
    {
        var fakePath = Path.Combine(_tempRoot, "ghost.rpDynamic");

        var response = await _client.GetAsync($"/api/music/dynamic?path={Q(fakePath)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ── Save (/api/music/dynamic  POST) ──────────────────────────────────────

    [Fact]
    public async Task Save_ValidRequest_Returns200()
    {
        var filePath = CreateRpDynamicFile("SaveMe", """{"name":"SaveMe","count":10,"sort":"random","mode":"sample","recursive":true}""");
        var body = JsonSerializer.Serialize(new { name = "SaveMe", count = 30 });

        var response = await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Save_ValidRequest_UpdatesCountInFile()
    {
        var filePath = CreateRpDynamicFile("UpdateCount", """{"name":"UpdateCount","count":10,"sort":"random","mode":"sample","recursive":true}""");
        var body = JsonSerializer.Serialize(new { count = 50 });

        await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);

        var json = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(50, doc.RootElement.GetProperty("count").GetInt32());
    }

    [Fact]
    public async Task Save_ValidRequest_ResponseHasOkTrue()
    {
        var filePath = CreateRpDynamicFile("SaveOk", """{"name":"SaveOk","count":5,"sort":"random","mode":"sample","recursive":true}""");
        var body = JsonSerializer.Serialize(new { count = 5 });

        var response = await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);
        var doc = await ParseJsonAsync(response);

        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Save_WrongMethod_Put_RoutesToCreate_NotSave()
    {
        // The router dispatches PUT → HandleMusicDynamicCreate regardless of any query params.
        // Create requires a valid "dir" in the JSON body; sending without it gives 400.
        // This confirms that PUT does NOT reach the save handler.
        var response = await PutAsync("/api/music/dynamic", """{"count":1}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Save_MissingPathParam_Returns400()
    {
        var response = await PostAsync("/api/music/dynamic", """{"count":1}""");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Save_NonExistentFile_Returns404()
    {
        var fakePath = Path.Combine(_tempRoot, "missing.rpDynamic");
        var body = JsonSerializer.Serialize(new { count = 1 });

        var response = await PostAsync($"/api/music/dynamic?path={Q(fakePath)}", body);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Save_InvalidJson_Returns400()
    {
        var filePath = CreateRpDynamicFile("BadJson", """{"name":"x","count":1}""");

        var response = await PostAsync($"/api/music/dynamic?path={Q(filePath)}", "{ bad json }");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Save_NameChange_RenamesFileOnDisk()
    {
        var oldName = "OldName";
        var newName = "NewName";
        var filePath = CreateRpDynamicFile(oldName,
            """{"name":"OldName","count":5,"sort":"random","mode":"sample","recursive":true}""");
        var body = JsonSerializer.Serialize(new { name = newName });

        var response = await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);
        var doc = await ParseJsonAsync(response);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(File.Exists(filePath));
        Assert.True(File.Exists(Path.Combine(_tempRoot, newName + ".rpDynamic")));
    }

    [Fact]
    public async Task Save_NameChange_ResponsePathPointsToRenamedFile()
    {
        var filePath = CreateRpDynamicFile("Rename1",
            """{"name":"Rename1","count":5,"sort":"random","mode":"sample","recursive":true}""");
        var body = JsonSerializer.Serialize(new { name = "Rename2" });

        var response = await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);
        var doc = await ParseJsonAsync(response);

        // The new encoded path should decode to contain "Rename2"
        var newPath = doc.RootElement.GetProperty("path").GetString()!;
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(
            newPath.Replace(' ', '+').Replace('-', '+').Replace('_', '/')
            .PadRight(newPath.Length + (4 - newPath.Length % 4) % 4, '=')));
        Assert.Contains("Rename2", decoded);
    }

    [Fact]
    public async Task Save_PartialUpdate_PreservesUnmentionedFields()
    {
        var filePath = CreateRpDynamicFile("PreserveFields",
            """{"name":"PreserveFields","count":10,"sort":"newest","mode":"all","recursive":false,"genre":"Rock"}""");
        // Only send count — all other fields should be preserved from the existing file
        var body = JsonSerializer.Serialize(new { count = 99 });

        await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);

        var json = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("newest", root.GetProperty("sort").GetString());
        Assert.Equal("all", root.GetProperty("mode").GetString());
        Assert.False(root.GetProperty("recursive").GetBoolean());
        Assert.Equal("Rock", root.GetProperty("genre").GetString());
    }

    [Fact]
    public async Task Save_PreservesLastExpanded_WhenNotInRequestBody()
    {
        var lastExpanded = "2025-01-15T10:00:00.0000000Z";
        var filePath = CreateRpDynamicFile("PreserveLast",
            $$"""{"name":"PreserveLast","count":5,"lastExpanded":"{{lastExpanded}}"}""");
        var body = JsonSerializer.Serialize(new { count = 7 });

        await PostAsync($"/api/music/dynamic?path={Q(filePath)}", body);

        var json = File.ReadAllText(filePath);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(lastExpanded, doc.RootElement.GetProperty("lastExpanded").GetString());
    }

    // ── Delete (/api/music/dynamic  DELETE) ──────────────────────────────────

    [Fact]
    public async Task Delete_ExistingFile_Returns200()
    {
        var filePath = CreateRpDynamicFile("DeleteMe", """{"name":"DeleteMe","count":1}""");

        var response = await _client.DeleteAsync($"/api/music/dynamic?path={Q(filePath)}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Delete_ExistingFile_RemovesFileFromDisk()
    {
        var filePath = CreateRpDynamicFile("GoneFile", """{"name":"x","count":1}""");

        await _client.DeleteAsync($"/api/music/dynamic?path={Q(filePath)}");

        Assert.False(File.Exists(filePath));
    }

    [Fact]
    public async Task Delete_ExistingFile_ResponseHasOkTrue()
    {
        var filePath = CreateRpDynamicFile("OkDelete", """{"name":"x","count":1}""");

        var response = await _client.DeleteAsync($"/api/music/dynamic?path={Q(filePath)}");
        var doc = await ParseJsonAsync(response);

        Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
    }

    [Fact]
    public async Task Delete_MissingPathParam_Returns400()
    {
        var response = await _client.DeleteAsync("/api/music/dynamic");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Delete_PathNotRpDynamicExtension_Returns400()
    {
        var nonDynamicFile = Path.Combine(_tempRoot, "regular.json");
        File.WriteAllText(nonDynamicFile, "{}");

        var response = await _client.DeleteAsync($"/api/music/dynamic?path={Q(nonDynamicFile)}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Delete_NonExistentFile_Returns404()
    {
        var fakePath = Path.Combine(_tempRoot, "never.rpDynamic");

        var response = await _client.DeleteAsync($"/api/music/dynamic?path={Q(fakePath)}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
