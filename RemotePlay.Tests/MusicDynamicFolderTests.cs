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

/// <summary>
/// Integration tests for the .rpDynamic dynamic-folder feature:
/// create, get, save, delete, browse discovery, and expand (track resolution).
/// A real <see cref="WebServer"/> is started on a random local port and a temporary
/// directory serves as the music root so tests do not touch the developer's library.
/// </summary>
public sealed partial class MusicDynamicFolderTests : IDisposable
{
    private readonly WebServer _server;
    private readonly HttpClient _client;
    private readonly string _tempRoot;

    public MusicDynamicFolderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"rp_dyntest_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);

        var started = WebServerTestServer.Start(port => new WebServer(
            new AppConfig { Port = port, AdditionalMusicPaths = [_tempRoot] },
            BuildStubCallbacks()));
        _server = started.Server;
        _client = new HttpClient { BaseAddress = new Uri($"http://localhost:{started.Port}") };
    }

    public void Dispose()
    {
        _server.Stop();
        _client.Dispose();
        try { Directory.Delete(_tempRoot, recursive: true); } catch { }
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    /// <summary>Encodes a filesystem path as URL-safe Base64 to pass as a query-string value.</summary>
    private static string Q(string path)
    {
        var base64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
        return Uri.EscapeDataString(base64);
    }

    /// <summary>Creates a .rpDynamic file in <see cref="_tempRoot"/> and returns its path.</summary>
    private string CreateRpDynamicFile(string name, string json)
    {
        var filePath = Path.Combine(_tempRoot, name + ".rpDynamic");
        File.WriteAllText(filePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return filePath;
    }

    /// <summary>
    /// Creates <paramref name="count"/> placeholder .mp3 files in a sub-directory of
    /// <see cref="_tempRoot"/> and directly injects corresponding <c>MusicFile</c> records
    /// into the server's private <c>_musicIndex</c> field via reflection — no filesystem
    /// scanner involvement, no async timing dependency.
    /// Returns the directory that was created and indexed.
    /// </summary>
    private string SeedMusicIndex(string dirName, int count)
    {
        var dir = Path.Combine(_tempRoot, dirName);
        Directory.CreateDirectory(dir);

        var tracks = new List<object>();
        for (var i = 0; i < count; i++)
        {
            var trackPath = Path.Combine(dir, $"track{i:D2}.mp3");
            File.WriteAllText(trackPath, string.Empty);
            tracks.Add(MakeMusicFile($"track{i:D2}", trackPath));
        }

        InjectMusicIndex(tracks.Cast<dynamic>().Select(t => (object)t).ToArray());
        return dir;
    }

    /// <summary>Injects an array of <c>MusicFile</c> instances directly into <c>_musicIndex</c>.</summary>
    private void InjectMusicIndex(object[] musicFiles)
    {
        var field = typeof(WebServer).GetField("_musicIndex",
            BindingFlags.NonPublic | BindingFlags.Instance);
        // MusicFile is an internal record; build a typed array via reflection.
        var elementType = field!.FieldType.GetElementType()!;
        var typed = Array.CreateInstance(elementType, musicFiles.Length);
        for (var i = 0; i < musicFiles.Length; i++)
            typed.SetValue(musicFiles[i], i);
        field.SetValue(_server, typed);
    }

    /// <summary>Constructs a <c>MusicFile</c> record (internal type) via reflection.</summary>
    private static object MakeMusicFile(string name, string fullPath, string? genre = null, uint year = 0, int duration = -1)
    {
        var type = typeof(WebServer).Assembly
            .GetType("RemotePlay.MusicFile", throwOnError: true)!;
        return Activator.CreateInstance(type, name, fullPath, genre, year, duration)!;
    }

    // Keep the async variant for tests that genuinely need file content on disk AND in index.
    private async Task<string> SeedTracksAsync(string dirName, int count)
    {
        var dir = SeedMusicIndex(dirName, count);
        // Warm the browse endpoint so the server also sees the directory in the filesystem.
        await _client.GetAsync($"/api/music/browse?folder={Uri.EscapeDataString(dir)}");
        return dir;
    }

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, string url, string jsonBody)
    {
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return await client.PutAsync(url, content);
    }

    private Task<HttpResponseMessage> PutAsync(string url, string jsonBody) =>
        PutAsync(_client, url, jsonBody);

    private Task<HttpResponseMessage> PostAsync(string url, string jsonBody) =>
        PostAsync(_client, url, jsonBody);

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string url, string jsonBody)
    {
        using var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        return await client.PostAsync(url, content);
    }

    private static async Task<JsonDocument> ParseJsonAsync(HttpResponseMessage response)
    {
        var json = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(json);
    }

    private static WebServerCallbacks BuildStubCallbacks() => new()
    {
        Play                  = _ => { },
        Stop                  = () => { },
        Pause                 = () => { },
        GetStatus             = () => new PlaybackStatus(),
        Seek                  = _ => { },
        Skip                  = _ => { },
        SetVolume             = _ => { },
        ToggleMute            = () => { },
        SetBrightness         = _ => { },
        SetContrast           = _ => { },
        SetGamma              = _ => { },
        SetSharpness          = _ => { },
        SetSaturation         = _ => { },
        SetZoom               = _ => { },
        SetVideoFraming       = _ => { },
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
        RadioPlay             = (_, _) => { },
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
}
