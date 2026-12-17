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
    // -- /api/dlna/renderers ---------------------------------------------------

    [Fact]
    public async Task DlnaRenderers_WhenNoDlnaDiscovery_ReturnsOkWithEmptyArray()
    {
        var response = await _client.GetAsync("/api/dlna/renderers");
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(JsonValueKind.Array, doc.RootElement.ValueKind);
        Assert.Equal(0, doc.RootElement.GetArrayLength());
    }

    [Fact]
    public async Task DlnaRenderers_ResponseContentTypeIsJson()
    {
        var response = await _client.GetAsync("/api/dlna/renderers");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
    }

    // -- /api/dlna/play --------------------------------------------------------

    [Fact]
    public async Task DlnaPlay_WhenNoDlnaDiscovery_Returns503()
    {
        using var content = new StringContent(
            """{"controlUrl":"http://192.168.1.1/ctl","mediaUrl":"http://localhost/video.mp4"}""",
            System.Text.Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/dlna/play", content);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.True(doc.RootElement.TryGetProperty("ok", out var okProp));
        Assert.False(okProp.GetBoolean());
    }

    [Fact]
    public async Task DlnaPlay_WhenBodyIsInvalidJson_Returns400OrServiceUnavailable()
    {
        // When DlnaDiscovery is not injected the server returns 503 before parsing the body.
        // When it is injected and the body is malformed, it returns 400.
        using var content = new StringContent("not json", System.Text.Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/dlna/play", content);

        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest ||
            response.StatusCode == HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task DlnaPlay_WhenControlUrlMissingFromBody_Returns503OrBadRequest()
    {
        using var content = new StringContent(
            """{"mediaUrl":"http://localhost/video.mp4"}""",
            System.Text.Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/dlna/play", content);

        // 503 = no DLNA running; 400 = missing required field.
        Assert.True(
            response.StatusCode == HttpStatusCode.BadRequest ||
            response.StatusCode == HttpStatusCode.ServiceUnavailable);
    }

    // -- /api/dlna unknown sub-path --------------------------------------------

    [Fact]
    public async Task DlnaUnknownSubPath_Returns404()
    {
        var response = await _client.GetAsync("/api/dlna/does-not-exist");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task RadioPlay_Get_ReturnsMethodNotAllowed()
    {
        var response = await _client.GetAsync("/api/radio/play?url=https%3A%2F%2Fexample.com%2Fstream&name=Test");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task RadioPlay_PostLocalhost_ReturnsBadRequest()
    {
        using var content = new StringContent(string.Empty);
        var response = await _client.PostAsync("/api/radio/play?url=http%3A%2F%2Flocalhost%2Fstream&name=Test", content);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RadioStop_Get_ReturnsMethodNotAllowed()
    {
        var response = await _client.GetAsync("/api/radio/stop");

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    [Fact]
    public async Task SettingsTestNetworkShare_RejectsNonUncPathWithoutExposingPassword()
    {
        const string password = "must-not-be-returned";
        using var content = new StringContent(
            """{"path":"not-a-unc-path","username":"test-user","password":"must-not-be-returned"}""",
            System.Text.Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/settings/test-network-share", content);
        var json = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Contains("UNC", doc.RootElement.GetProperty("error").GetString());
        Assert.DoesNotContain(password, json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SettingsPost_RetainsNetworkShareCredentialsForSubsequentGet()
    {
        using var content = new StringContent(
            """{"networkShareCredentials":[{"path":"\\\\fse\\Music","username":"test-user","password":"test-password"}]}""",
            System.Text.Encoding.UTF8, "application/json");

        var saveResponse = await _client.PostAsync("/api/settings", content);
        Assert.Equal(HttpStatusCode.OK, saveResponse.StatusCode);

        var getResponse = await _client.GetAsync("/api/settings");
        var json = await getResponse.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(json);
        var credential = Assert.Single(doc.RootElement.GetProperty("networkShareCredentials").EnumerateArray());

        Assert.Equal(HttpStatusCode.OK, getResponse.StatusCode);
        Assert.Equal(@"\\fse\Music", credential.GetProperty("path").GetString());
        Assert.Equal("test-user", credential.GetProperty("username").GetString());
        Assert.Equal("test-password", credential.GetProperty("password").GetString());
    }
}
