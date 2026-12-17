using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;

namespace RemotePlay;

// Page, UI, status, health, settings, and setup handlers.

internal sealed partial class WebServer
{

    private void HandleThumb(HttpListenerContext ctx)
    {
        if (!_config.EnableThumbnailGeneration)
        {
            TrySendResponse(ctx, 204, "text/plain", string.Empty);
            return;
        }

        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        byte[]? jpeg;
        try
        {
            var filePath = WebPathHelpers.DecodePath(encodedPath);
            var cacheFile = GetThumbnailCacheFile(filePath);
            if (File.Exists(cacheFile))
                jpeg = File.ReadAllBytes(cacheFile);
            else
                jpeg = _thumbCache.GetOrAdd(encodedPath, key => GenerateAndPersistThumbnail(key, cacheFile));
        }
        catch
        {
            jpeg = null;
        }

        if (jpeg is null)
        {
            TrySendResponse(ctx, 404, "text/plain", "No thumbnail");
            return;
        }

        ctx.Response.AddHeader("Cache-Control", "public, max-age=3600");
        TrySendBytes(ctx, 200, "image/jpeg", jpeg);
    }

    private static byte[]? GenerateAndPersistThumbnail(string encodedPath, string cacheFile)
    {
        try
        {
            var filePath = WebPathHelpers.DecodePath(encodedPath);
            var jpeg = ThumbnailHelper.GetJpegThumbnail(filePath);
            if (jpeg is null)
                return null;

            Directory.CreateDirectory(ThumbnailCacheDirectory);
            File.WriteAllBytes(cacheFile, jpeg);
            return jpeg;
        }
        catch
        {
            return null;
        }
    }

    private static string GetThumbnailCacheFile(string filePath)
    {
        var key = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(filePath)));
        return Path.Combine(ThumbnailCacheDirectory, key + ".jpg");
    }

    private static void HandleStaticIcon(HttpListenerContext ctx, string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "Pwa", fileName);
        if (!File.Exists(path))
        {
            TrySendResponse(ctx, 404, "text/plain", "Icon not found");
            return;
        }

        ctx.Response.AddHeader("Cache-Control", "public, max-age=86400");
        TrySendBytes(ctx, 200, "image/png", File.ReadAllBytes(path));
    }

    private void HandleStatus(HttpListenerContext ctx)
    {
        var s = _callbacks.GetStatus();
        RecordVideoProgressForInitiator(s, GetClientIp(ctx));
        var json = JsonSerializer.Serialize(new
        {
            isPlaying = s.IsPlaying,
            isPaused = s.IsPaused,
            position = Math.Round(s.PositionSeconds, 1),
            duration = Math.Round(s.DurationSeconds, 1),
            title = s.Title ?? string.Empty,
            volume = Math.Round(s.Volume, 2),
            brightness = Math.Round(s.Brightness, 2),
            contrast = Math.Round(s.Contrast, 2),
            gamma = Math.Round(s.Gamma, 2),
            sharpness = Math.Round(s.Sharpness, 2),
            saturation = Math.Round(s.Saturation, 2),
            zoom = Math.Round(s.Zoom, 2),
            videoFraming = s.VideoFraming,
            audioBoost = Math.Round(s.AudioBoost, 2),
            playbackSpeed = Math.Round(s.PlaybackSpeed, 2),
            isMuted = s.IsMuted,
            lastError = s.LastError ?? string.Empty,
            canResume = s.CanResume,
            resumePosition = Math.Round(s.ResumePositionSeconds, 1),
            smartResumeApplied = s.SmartResumeApplied,
            subtitlesEnabled = s.SubtitlesEnabled,
            hasSubtitles = s.HasSubtitles,
            audioTracks = s.AudioTracks.Select(t => new { id = t.Id, name = t.Name }).ToArray(),
            subtitleTracks = s.SubtitleTracks.Select(t => new { id = t.Id, name = t.Name }).ToArray(),
            currentAudioTrackId = s.CurrentAudioTrackId,
            currentSubtitleTrackId = s.CurrentSubtitleTrackId,
            previousTitle = s.PreviousTitle ?? string.Empty,
            nextTitle = s.NextTitle ?? string.Empty,
            filePath = s.FilePath is not null ? WebPathHelpers.EncodePath(s.FilePath) : string.Empty,
            queue = s.Queue.Select(q => new
            {
                path = q.Path,
                title = q.Title
            }).ToArray(),
            queueCount = s.QueueCount,
            chapters = s.Chapters.Select(c => new { id = c.Id, name = c.Name, startSeconds = Math.Round(c.StartSeconds, 1), durationSeconds = Math.Round(c.DurationSeconds, 1) }).ToArray(),
            currentChapter = s.CurrentChapter,
            eqPreset = s.EqPreset,
            reverbPreset = s.ReverbPreset,
            playbackEndBehavior = _config.PlaybackEndBehavior.ToString(),
            preferredAudioLanguage = _config.PreferredAudioLanguage,
            preferredSubtitleLanguage = _config.PreferredSubtitleLanguage,
            preferForcedSubtitles = _config.PreferForcedSubtitles,
            expertMode = _expertMode,
            debugMode  = _debugMode
        });
        TrySendResponse(ctx, 200, "application/json", json);
    }

    private void HandleExpertMode(HttpListenerContext ctx)
    {
        if (string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
                var body = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("expertMode", out var ep) &&
                    (ep.ValueKind == JsonValueKind.True || ep.ValueKind == JsonValueKind.False))
                {
                    var on = ep.GetBoolean();
                    _expertMode = on;
                    _callbacks.SaveExpertMode(on);
                }
            }
            catch { }
        }
        var json = JsonSerializer.Serialize(new { expertMode = _expertMode });
        TrySendResponse(ctx, 200, "application/json", json);
    }

    private void HandleSharpness(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 1, out var sharpness))
        {
            _callbacks.SetSharpness(sharpness);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad sharpness");
        }
    }

    private void HandleDebugMode(HttpListenerContext ctx)
    {
        if (string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
                var body = reader.ReadToEnd();
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("debugMode", out var dp) &&
                    (dp.ValueKind == JsonValueKind.True || dp.ValueKind == JsonValueKind.False))
                {
                    var on = dp.GetBoolean();
                    _debugMode = on;
                    _callbacks.SaveDebugMode(on);
                }
            }
            catch { }
        }
        var debugJson = JsonSerializer.Serialize(new { debugMode = _debugMode });
        TrySendResponse(ctx, 200, "application/json", debugJson);
    }

    private static readonly JsonSerializerOptions _camelCaseJson =
        new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private void HandleDisplayDiagnostics(HttpListenerContext ctx)
    {
        var diagnostics = _callbacks.GetDisplayDiagnostics();
        var json = JsonSerializer.Serialize(diagnostics, _camelCaseJson);
        TrySendResponse(ctx, 200, "application/json; charset=utf-8", json);
    }

    private void HandleSeek(HttpListenerContext ctx)
    {
        var posParam = ctx.Request.QueryString["pos"];
        if (MediaControlValueParser.TryParseDouble(posParam, out var secs))
        {
            _callbacks.Seek(secs);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad pos");
        }
    }

    private void HandleSkip(HttpListenerContext ctx)
    {
        var secondsParam = ctx.Request.QueryString["seconds"];
        if (MediaControlValueParser.TryParseDouble(secondsParam, out var seconds))
        {
            _callbacks.Skip(seconds);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad seconds");
        }
    }

    private void HandleVolume(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 1, out var volume))
        {
            _callbacks.SetVolume(volume);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad volume");
        }
    }

    private void HandleBrightness(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 1, out var brightness))
        {
            _callbacks.SetBrightness(brightness);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad brightness");
        }
    }

    private void HandleContrast(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0.5, 1.5, out var contrast))
        {
            _callbacks.SetContrast(contrast);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad contrast");
        }
    }

    private void HandleGamma(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0.5, 1.5, out var gamma))
        {
            _callbacks.SetGamma(gamma);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad gamma");
        }
    }

    private void HandleSaturation(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 2, out var saturation))
        {
            _callbacks.SetSaturation(saturation);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad saturation");
        }
    }

    private void HandleZoom(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0.5, 2, out var zoom))
        {
            _callbacks.SetZoom(zoom);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad zoom");
        }
    }

    private void HandleVideoFraming(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (RemotePlay.Helpers.VideoFramingMapper.TryNormalize(valueParam, out var videoFraming))
        {
            _callbacks.SetVideoFraming(videoFraming);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad video framing");
        }
    }

    private void HandleAudioBoost(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 1, 2, out var audioBoost))
        {
            _callbacks.SetAudioBoost(audioBoost);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad audio boost");
        }
    }

    private void HandlePlaybackSpeed(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0.5, 2, out var playbackSpeed))
        {
            _callbacks.SetPlaybackSpeed(playbackSpeed);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad speed");
        }
    }

    private void HandleAudioTrack(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var trackId))
        {
            _callbacks.SetAudioTrack(trackId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad audio track");
        }
    }

    private void HandleSubtitleTrack(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var trackId))
        {
            _callbacks.SetSubtitleTrack(trackId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad subtitle track");
        }
    }

    private void HandleChapter(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var chapterId))
        {
            _callbacks.SeekToChapter(chapterId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad chapter id");
        }
    }

    private void HandleEqPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.SetEqPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad eq-preset id");
        }
    }

    private void HandleMusicEqPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.SetMusicEqPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad eq-preset id");
        }
    }

    private void HandleRadioEqPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.RadioSetEqPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad eq-preset id");
        }
    }

    private void HandleReverbPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.SetReverbPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb-preset id");
        }
    }

    private void HandleMusicReverbPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.SetMusicReverbPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb-preset id");
        }
    }

    private void HandleMusicReverbStrength(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 2, out var strength))
        {
            _callbacks.SetMusicReverbStrength(strength);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb strength");
        }
    }

    private void HandleMusicReverbDryLevel(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 1, out var dryLevel))
        {
            _callbacks.SetMusicReverbDryLevel(dryLevel);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb dry level");
        }
    }

    private void HandleMusicReverbPreDelay(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        if (MediaControlValueParser.TryParseClampedDouble(valueParam, 0, 120, out var preDelayMs))
        {
            _callbacks.SetMusicReverbPreDelayMs(preDelayMs);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb pre-delay");
        }
    }

    private void HandleMusicReverbBypass(HttpListenerContext ctx)
    {
        var valueParam = ctx.Request.QueryString["value"];
        bool bypass = string.Equals(valueParam, "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(valueParam, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(valueParam, "on", StringComparison.OrdinalIgnoreCase);
        _callbacks.SetMusicReverbBypass(bypass);
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleMusicVocalRemoval(HttpListenerContext ctx)
    {
        var value = (ctx.Request.QueryString["value"] ?? string.Empty).Trim();

        int mode;
        if (MediaControlValueParser.TryParseInteger(value, out var parsed))
        {
            mode = Math.Clamp(parsed, 0, 3);
        }
        else if (string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value, "on", StringComparison.OrdinalIgnoreCase))
        {
            mode = 2; // Strong
        }
        else if (string.Equals(value, "mild", StringComparison.OrdinalIgnoreCase))
        {
            mode = 1;
        }
        else if (string.Equals(value, "strong", StringComparison.OrdinalIgnoreCase))
        {
            mode = 2;
        }
        else if (string.Equals(value, "karaoke", StringComparison.OrdinalIgnoreCase))
        {
            mode = 3;
        }
        else
        {
            mode = 0;
        }

        _callbacks.SetMusicVocalRemovalMode(mode);
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleRadioReverbPreset(HttpListenerContext ctx)
    {
        var idParam = ctx.Request.QueryString["id"];
        if (MediaControlValueParser.TryParseInteger(idParam, out var presetId))
        {
            _callbacks.RadioSetReverbPreset(presetId);
            TrySendResponse(ctx, 200, "text/plain", "OK");
        }
        else
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad reverb-preset id");
        }
    }

    private void HandleAdjacent(HttpListenerContext ctx)
    {
        var directionParam = ctx.Request.QueryString["direction"];
        var direction = string.Equals(directionParam, "previous", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
        _callbacks.PlayAdjacent(direction);
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleVersion(HttpListenerContext ctx)
    {
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
        {
            version = _appUpdater?.CurrentVersion ?? string.Empty,
            availableVersion = _appUpdater?.AvailableVersion ?? string.Empty,
            isUpdating = _appUpdater?.IsUpdating ?? false,
            lastUpdateError = _appUpdater?.LastUpdateError ?? string.Empty
        }));
    }

    private void HandleSettingsPage(HttpListenerContext ctx)
    {
        var (artFiles, artBytes) = BuildAlbumArtCacheHealth();
        var artSizeLabel = artBytes >= 1024 * 1024
            ? $"{artBytes / (1024.0 * 1024):F1} MB"
            : $"{artBytes / 1024.0:F0} KB";

        var configJson = System.Text.Json.JsonSerializer.Serialize(BuildSettingsDto(_config), SettingsJsonOptions);

        var movieCount  = _libraryIndex.Length;
        var musicCount  = _musicIndex.Length;

        var ipAddresses = GetLocalIpAddresses()
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Select(a => a.ToString())
            .ToArray();
        var primaryIp = ipAddresses.FirstOrDefault() ?? "localhost";
        var serverUrl = $"{_activeScheme}://{primaryIp}:{_config.Port}/";
        var allIpUrls = ipAddresses.Length > 1
            ? string.Join(", ", ipAddresses.Select(ip => $"{_activeScheme}://{ip}:{_config.Port}/"))
            : serverUrl;

        var lastIndexed = _lastIndexRefreshUtc.HasValue
            ? _lastIndexRefreshUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "Not yet";
        var lastMusicIndexed = _lastMusicIndexRefreshUtc.HasValue
            ? _lastMusicIndexRefreshUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            : "Not yet";

        ctx.Response.AddHeader("Cache-Control", "no-store");
        var html = SettingsPageHtml(artFiles, artSizeLabel, configJson,
            _config.InstanceName, _activeScheme.ToUpperInvariant(), _config.Port, serverUrl, allIpUrls,
            movieCount, musicCount, lastIndexed, lastMusicIndexed, _appVersion,
            _isIndexing, _isMusicIndexing);
        TrySendResponse(ctx, 200, "text/html; charset=utf-8", html);
    }

    private static void HandleLogDownload(HttpListenerContext ctx)
    {
        if (!File.Exists(Logger.FilePath))
        {
            TrySendResponse(ctx, 404, "text/plain", "Log file not found.");
            return;
        }

        ctx.Response.AddHeader("Content-Disposition", "attachment; filename=remoteplay.log");
        TrySendBytes(ctx, 200, "text/plain; charset=utf-8", File.ReadAllBytes(Logger.FilePath));
    }

    /// <summary>Reads the last <paramref name="maxLines"/> lines from the log file and parses them into structured entries.</summary>
    internal static List<LogEntry> ReadLogEntries(string filePath, int maxLines, string? levelFilter, string? sourceFilter)
    {
        if (!File.Exists(filePath))
            return [];

        string[] rawLines;
        lock (typeof(Logger)) // best-effort; Logger uses its own lock but we just need a snapshot
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            rawLines = sr.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        // Parse lines — format: "yyyy-MM-dd HH:mm:ss [LEVEL] [Source] Message"
        var entries = new List<LogEntry>(Math.Min(rawLines.Length, maxLines));
        foreach (var raw in rawLines)
        {
            var line = raw.TrimEnd('\r');
            if (string.IsNullOrWhiteSpace(line)) continue;
            var entry = ParseLogLine(line);
            if (levelFilter is not null && !string.Equals(entry.Level, levelFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            if (sourceFilter is not null && !entry.Source.Contains(sourceFilter, StringComparison.OrdinalIgnoreCase))
                continue;
            entries.Add(entry);
        }

        // Return only the last maxLines after filtering
        if (entries.Count > maxLines)
            entries.RemoveRange(0, entries.Count - maxLines);

        return entries;
    }

    private static readonly System.Text.RegularExpressions.Regex _logLineRegex =
        new(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}) \[(\w+)\] \[([^\]]+)\] (.*)$",
            System.Text.RegularExpressions.RegexOptions.Compiled);

    private static LogEntry ParseLogLine(string line)
    {
        var m = _logLineRegex.Match(line);
        if (!m.Success)
            return new LogEntry { Timestamp = "", Level = "INFO", Source = "General", Message = line, Raw = line };
        return new LogEntry
        {
            Timestamp = m.Groups[1].Value,
            Level     = m.Groups[2].Value,
            Source    = m.Groups[3].Value,
            Message   = m.Groups[4].Value,
            Raw       = line
        };
    }

    internal sealed record LogEntry
    {
        [System.Text.Json.Serialization.JsonPropertyName("timestamp")]
        public string Timestamp { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("level")]
        public string Level     { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("source")]
        public string Source    { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("message")]
        public string Message   { get; init; } = "";
        [System.Text.Json.Serialization.JsonPropertyName("raw")]
        public string Raw       { get; init; } = "";
    }

    private static void HandleCertificateDownload(HttpListenerContext ctx)
    {
        using var certificate = TryGetHttpsCertificate();
        if (certificate is null)
        {
            TrySendResponse(ctx, 404, "text/plain", "HTTPS certificate not found. Enable HTTPS once to create it.");
            return;
        }

        ctx.Response.AddHeader("Content-Disposition", "attachment; filename=RemotePlay-Local-HTTPS.cer");
        TrySendBytes(ctx, 200, "application/x-x509-ca-cert", certificate.Export(X509ContentType.Cert));
    }

    private static void HandleCertificateHelp(HttpListenerContext ctx)
    {
        var html = """
<!DOCTYPE html>
<html lang="en">
<head>
    <meta charset="UTF-8">
    <meta name="viewport" content="width=device-width, initial-scale=1.0">
    <title>RemotePlay HTTPS Certificate Trust</title>
    <style>
        * { margin: 0; padding: 0; box-sizing: border-box; }
        body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif; background: #f5f5f5; padding: 20px; }
        .container { max-width: 900px; margin: 0 auto; background: white; border-radius: 8px; box-shadow: 0 2px 8px rgba(0,0,0,0.1); padding: 40px; }
        h1 { color: #333; margin-bottom: 10px; }
        .subtitle { color: #666; margin-bottom: 30px; font-size: 16px; }
        .warning { background: #fff3cd; border-left: 4px solid #ffc107; padding: 15px; margin: 20px 0; border-radius: 4px; }
        .success { background: #d4edda; border-left: 4px solid #28a745; padding: 15px; margin: 20px 0; border-radius: 4px; }
        .download-section { background: #e7f3ff; border-left: 4px solid #2196F3; padding: 20px; margin: 20px 0; border-radius: 4px; }
        .download-btn { display: inline-block; background: #2196F3; color: white; padding: 10px 20px; border-radius: 4px; text-decoration: none; margin: 10px 0; }
        .download-btn:hover { background: #1976D2; }
        .os-section { margin: 30px 0; padding: 20px; background: #f9f9f9; border-radius: 4px; }
        .os-section h3 { color: #333; margin-bottom: 15px; display: flex; align-items: center; }
        .os-icon { width: 24px; height: 24px; margin-right: 10px; }
        .steps { list-style: none; margin: 15px 0; }
        .steps li { padding: 8px 0; padding-left: 25px; position: relative; }
        .steps li:before { content: "▶"; position: absolute; left: 0; font-size: 12px; }
        .code { background: #f0f0f0; padding: 10px; border-radius: 4px; font-family: monospace; margin: 10px 0; }
        .faq { margin-top: 40px; }
        .faq-item { margin: 20px 0; }
        .faq-question { font-weight: bold; color: #333; cursor: pointer; padding: 10px; background: #f0f0f0; border-radius: 4px; }
        .faq-answer { padding: 15px; margin-top: 8px; display: none; background: #fafafa; border-left: 3px solid #2196F3; }
        footer { margin-top: 40px; padding-top: 20px; border-top: 1px solid #eee; font-size: 14px; color: #666; }
    </style>
</head>
<body>
    <div class="container">
        <h1>🔐 RemotePlay HTTPS Certificate Trust</h1>
        <p class="subtitle">Your browser doesn't recognize the RemotePlay HTTPS certificate because it's self-signed. Learn how to trust it.</p>

        <div class="warning" style="background: #e3f2fd; border-left: 4px solid #1976D2;">
            <strong>✓ You reached this page through the browser security warning!</strong><br>
            This is normal and expected. Your connection is encrypted and secure. Now follow the steps below to install the certificate so you don't see this warning again.
        </div>

        <div class="download-section">
            <h2>Step 1: Download the Certificate</h2>
            <p>Click the button below to download the RemotePlay certificate file:</p>
            <a href="/certificate.cer" class="download-btn">📥 Download Certificate (RemotePlay-Local-HTTPS.cer)</a>
        </div>

        <div class="warning">
            <strong>⚠ Security Notice:</strong> This is a self-signed certificate generated by your RemotePlay server. It is only valid for your local network and expires in 5 years. Trusting it only affects connections to your RemotePlay server.
        </div>

        <h2 style="margin-top: 30px; margin-bottom: 20px;">Step 2: Import the Certificate to Your Device</h2>

        <div class="os-section">
            <h3>💻 Windows</h3>
            <ol class="steps">
                <li>Download the certificate above</li>
                <li>Right-click the downloaded <code>.cer</code> file → <strong>Install Certificate</strong></li>
                <li>Select <strong>"Local Machine"</strong> → <strong>Next</strong></li>
                <li>Choose <strong>"Place all certificates in the following store"</strong></li>
                <li>Click <strong>Browse</strong> and select <strong>"Trusted Root Certification Authorities"</strong></li>
                <li>Click <strong>OK</strong> → <strong>Finish</strong></li>
                <li>Restart your browser</li>
            </ol>
            <p><strong>Tip:</strong> You may need administrator privileges to install certificates. If prompted, click "Yes".</p>
        </div>

        <div class="os-section">
            <h3>🍎 macOS</h3>
            <ol class="steps">
                <li>Download the certificate above</li>
                <li>Double-click the <code>.cer</code> file to open Keychain Access</li>
                <li>When prompted "What keychain do you want to add to?", select <strong>System</strong></li>
                <li>Locate the certificate named <strong>"RemotePlay Local HTTPS"</strong></li>
                <li>Double-click it to open its details</li>
                <li>Expand the <strong>Trust</strong> section</li>
                <li>Change <strong>"When using this certificate"</strong> to <strong>"Always Trust"</strong></li>
                <li>Close the window and enter your password when prompted</li>
                <li>Restart your browser</li>
            </ol>
        </div>

        <div class="os-section">
            <h3>🐧 Linux</h3>
            <p><strong>Method 1: System-wide (Recommended)</strong></p>
            <ol class="steps">
                <li>Download the certificate above</li>
                <li>Open Terminal and run these commands (requires sudo):</li>
            </ol>
            <div class="code">
sudo mkdir -p /usr/share/ca-certificates/extra<br>
sudo cp ~/Downloads/RemotePlay-Local-HTTPS.cer /usr/share/ca-certificates/extra/<br>
sudo update-ca-certificates
            </div>
            <p style="margin-top: 15px;"><strong>Method 2: Browser-specific (Firefox)</strong></p>
            <ol class="steps">
                <li>Open Firefox → Settings → Privacy &amp; Security</li>
                <li>Scroll to "Security" → "Certificates" → Click <strong>"View Certificates"</strong></li>
                <li>Go to the <strong>"Authorities"</strong> tab</li>
                <li>Click <strong>"Import"</strong> and select the downloaded certificate</li>
                <li>Check <strong>"Trust this CA to identify websites"</strong> → <strong>OK</strong></li>
            </ol>
        </div>

        <div class="os-section">
            <h3>📱 iOS / Android (Mobile Browsers)</h3>
            <p>Mobile devices have limited ability to install CA certificates. Consider these options:</p>
            <ul class="steps">
                <li><strong>iOS:</strong> Install via MDM profile or access RemotePlay over HTTP only (less secure)</li>
                <li><strong>Android:</strong> Install certificate via Settings → Security → Advanced → Encryption &amp; credentials → Install from file</li>
                <li><strong>Alternative:</strong> Access RemotePlay via the local IP with HTTP (if HTTP is enabled)</li>
            </ul>
        </div>

        <div class="success">
            <strong>✓ After importing the certificate:</strong> Reload this page. If the security warning is gone and the padlock is green, you can now access RemotePlay over HTTPS without warnings!
        </div>

        <div class="faq">
            <h2>❓ Frequently Asked Questions</h2>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">What is a self-signed certificate?</div>
                <div class="faq-answer">
                    A self-signed certificate is created by the server itself rather than by a trusted Certificate Authority (CA).
                    It provides encryption but doesn't prove the server's identity to external parties. For your private RemotePlay network,
                    this is perfectly safe as long as you trust the device running RemotePlay.
                </div>
            </div>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">Is it safe to trust this certificate?</div>
                <div class="faq-answer">
                    Yes, it's safe if you trust the device running RemotePlay. This certificate only affects connections to your RemotePlay server
                    and doesn't impact your other browsing or credentials. However, only trust it on devices you own or control.
                </div>
            </div>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">Can I just click "Advanced" → "Proceed" every time?</div>
                <div class="faq-answer">
                    Technically yes, but importing the certificate is better because:<br>
                    ✓ No warnings on every access<br>
                    ✓ More secure (harder to fall victim to MITM attacks)<br>
                    ✓ Cleaner user experience
                </div>
            </div>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">When does the certificate expire?</div>
                <div class="faq-answer">
                    The RemotePlay certificate is valid for 5 years from creation. When it expires, RemotePlay will automatically generate a new one.
                </div>
            </div>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">What if certificate import fails?</div>
                <div class="faq-answer">
                    Certificate import often requires administrator/root privileges. Try:<br>
                    • Run your browser as administrator<br>
                    • Use the command-line method (especially on Linux)<br>
                    • Check your OS firewall/antivirus isn't blocking certificate installation<br>
                    • Consult your IT administrator if on a managed device
                </div>
            </div>

            <div class="faq-item">
                <div class="faq-question" onclick="toggleAnswer(this)">Why does RemotePlay use HTTPS?</div>
                <div class="faq-answer">
                    HTTPS encrypts your connection to RemotePlay, protecting sensitive data like library metadata and playback status from being intercepted on your local network.
                    It's especially important if you access RemotePlay over public Wi-Fi or untrusted networks.
                </div>
            </div>
        </div>

        <footer>
            <p>Need more help? Check your browser's documentation on certificate installation, or contact RemotePlay support.</p>
            <p>Certificate Info: <strong>CN=RemotePlay Local HTTPS</strong> | Valid for localhost, 127.0.0.1, and local network addresses</p>
        </footer>
    </div>

    <script>
        function toggleAnswer(element) {
            const answer = element.nextElementSibling;
            answer.style.display = answer.style.display === "none" ? "block" : "none";
        }
    </script>
</body>
</html>
""";
        TrySendResponse(ctx, 200, "text/html", html);
    }

}
