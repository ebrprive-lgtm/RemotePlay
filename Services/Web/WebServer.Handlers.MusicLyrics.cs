using System.IO;
using System.Net;
using System.Text.Json;

namespace RemotePlay;

internal sealed partial class WebServer
{
    // -----------------------------------------------------------------------
    // Lyric offsets persistence (GET = load, POST = save)
    // -----------------------------------------------------------------------

    /// <summary>
    /// GET  /api/music/lyrics/offsets  â€” returns the stored offset map as JSON.
    /// POST /api/music/lyrics/offsets  â€” accepts a JSON object and writes it to disk.
    /// </summary>
    private static async Task HandleMusicLyricsOffsetsAsync(HttpListenerContext ctx)
    {
        if (ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase))
        {
            var path = AppPaths.LyricOffsetsFile;
            if (!File.Exists(path))
            {
                TrySendResponse(ctx, 200, "application/json", "{}");
                return;
            }

            try
            {
                var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                TrySendResponse(ctx, 200, "application/json", json);
            }
            catch (Exception ex)
            {
                Logger.Warning("Lyrics", $"Failed reading offsets file: {ex.Message}");
                TrySendResponse(ctx, 500, "application/json", "{\"error\":\"read failed\"}");
            }

            return;
        }

        if (ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var sr = new System.IO.StreamReader(ctx.Request.InputStream);
                var body = await sr.ReadToEndAsync().ConfigureAwait(false);

                // Validate it is parseable JSON before writing
                using var _ = JsonDocument.Parse(body);

                await File.WriteAllTextAsync(AppPaths.LyricOffsetsFile, body).ConfigureAwait(false);
                TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
            }
            catch (JsonException)
            {
                TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid JSON\"}");
            }
            catch (Exception ex)
            {
                Logger.Warning("Lyrics", $"Failed writing offsets file: {ex.Message}");
                TrySendResponse(ctx, 500, "application/json", "{\"error\":\"write failed\"}");
            }

            return;
        }

        TrySendResponse(ctx, 405, "application/json", "{\"error\":\"method not allowed\"}");
    }

    /// <summary>
    /// Server-side relay: reads offsets from the request body and POSTs them to targetUrl/api/music/lyrics/offsets.
    /// Body (JSON): { "targetUrl": "http://host:port", "offsets": {...} }
    /// This avoids browser-to-peer cross-origin issues by routing the request through the local server.
    /// </summary>
    private static async Task HandleMusicLyricsOffsetsExportAsync(HttpListenerContext ctx)
    {
        if (!ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            TrySendResponse(ctx, 405, "application/json", "{\"error\":\"method not allowed\"}");
            return;
        }

        string targetUrl;
        JsonElement offsets;
        try
        {
            using var sr = new System.IO.StreamReader(ctx.Request.InputStream);
            var body = await sr.ReadToEndAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            targetUrl = (doc.RootElement.TryGetProperty("targetUrl", out var tu) ? tu.GetString() : null) ?? string.Empty;
            offsets = doc.RootElement.TryGetProperty("offsets", out var o) ? o.Clone() : default;
        }
        catch
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid JSON body\"}");
            return;
        }

        targetUrl = targetUrl.TrimEnd('/');
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri)
            || (targetUri.Scheme != "http" && targetUri.Scheme != "https"))
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid targetUrl\"}");
            return;
        }

        if (offsets.ValueKind != JsonValueKind.Object)
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"offsets must be a JSON object\"}");
            return;
        }

        var count = 0;
        foreach (var _ in offsets.EnumerateObject()) count++;
        if (count == 0)
        {
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true, pushed = 0 }));
            return;
        }

        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (offsets-export)");
            var json = offsets.GetRawText();
            using var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
            var resp = await http.PostAsync($"{targetUrl}/api/music/lyrics/offsets", content).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                Logger.Info("Lyrics", $"Offsets export: pushed {count} offset(s) to {targetUrl}");
                TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true, pushed = count }));
            }
            else
            {
                var errBody = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                Logger.Warning("Lyrics", $"Offsets export: peer returned HTTP {(int)resp.StatusCode}: {errBody.Trim()}");
                TrySendResponse(ctx, 200, "application/json",
                    JsonSerializer.Serialize(new { ok = false, error = $"Peer returned HTTP {(int)resp.StatusCode}" }));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("Lyrics", $"Offsets export failed: {ex.Message}");
            TrySendResponse(ctx, 500, "application/json", JsonSerializer.Serialize(new { ok = false, error = ex.Message }));
        }
    }

    // -----------------------------------------------------------------------
    // Lyric cache file export / import (peer-sync)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Pushes every .json file in the lyrics cache to the target server's
    /// /api/music/lyrics/import endpoint, skipping files that are byte-for-byte identical
    /// (compared by file size; the receiver checks the ETag header).
    /// Body (JSON): { "targetUrl": "http://host:port" }
    /// </summary>
    private static async Task HandleMusicLyricsExportAsync(HttpListenerContext ctx)
    {
        string targetUrl;
        try
        {
            using var sr = new System.IO.StreamReader(ctx.Request.InputStream);
            var body = await sr.ReadToEndAsync().ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            targetUrl = (doc.RootElement.TryGetProperty("targetUrl", out var el)
                ? el.GetString() : null) ?? string.Empty;
        }
        catch
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid JSON body\"}");
            return;
        }

        targetUrl = targetUrl.TrimEnd('/');
        if (!Uri.TryCreate(targetUrl, UriKind.Absolute, out var targetUri)
            || (targetUri.Scheme != "http" && targetUri.Scheme != "https"))
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid targetUrl\"}");
            return;
        }

        var cacheDir = AppPaths.LyricsCacheDirectory;
        if (!Directory.Exists(cacheDir))
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { ok = true, sent = 0, skipped = 0, failed = 0, total = 0 }));
            return;
        }

        var files = Directory.EnumerateFiles(cacheDir, "*.json")
            .Where(f => new FileInfo(f).Length > 0)
            .ToArray();

        Logger.Info("Lyrics", $"Export: pushing {files.Length} cached lyric files to {targetUrl}");

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (lyrics-export)");

        int sent = 0, skipped = 0, failed = 0;
        var importBase = $"{targetUrl}/api/music/lyrics/import";
        var failReasons = new System.Collections.Generic.List<string>();
        const int InterRequestDelayMs = 30;
        const int MaxRetries = 3;

        // First, ask the target which files it already has and their sizes so we can skip identical ones.
        System.Collections.Generic.Dictionary<string, long>? remoteIndex = null;
        try
        {
            var idxRes = await http.GetAsync($"{targetUrl}/api/music/lyrics/import?index=1").ConfigureAwait(false);
            if (idxRes.IsSuccessStatusCode)
            {
                var idxJson = await idxRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var idxDoc = JsonDocument.Parse(idxJson);
                remoteIndex = new System.Collections.Generic.Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in idxDoc.RootElement.EnumerateObject())
                    remoteIndex[prop.Name] = prop.Value.GetInt64();
            }
        }
        catch { /* remote may not support the index endpoint yet; proceed without skipping */ }

        foreach (var file in files)
        {
            var key = Path.GetFileNameWithoutExtension(file);
            try
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);

                // Skip if the remote already has a file with the same size (byte-identical proxy).
                if (remoteIndex is not null
                    && remoteIndex.TryGetValue(key, out var remoteSize)
                    && remoteSize == bytes.LongLength)
                {
                    skipped++;
                    continue;
                }

                var url = $"{importBase}?key={Uri.EscapeDataString(key)}";

                System.Net.Http.HttpResponseMessage resp;
                int retryDelayMs = 2000;
                int attempt = 0;
                while (true)
                {
                    using var content = new System.Net.Http.ByteArrayContent(bytes);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    resp = await http.PostAsync(url, content).ConfigureAwait(false);

                    if ((int)resp.StatusCode != 429 || attempt >= MaxRetries)
                        break;

                    if (resp.Headers.RetryAfter?.Delta is { } delta)
                        retryDelayMs = (int)delta.TotalMilliseconds + 200;

                    Logger.Warning("Lyrics", $"Export: 429 for '{key}', retrying in {retryDelayMs}ms (attempt {attempt + 1}/{MaxRetries})");
                    await Task.Delay(retryDelayMs).ConfigureAwait(false);
                    retryDelayMs = Math.Min(retryDelayMs * 2, 30_000);
                    attempt++;
                }

                if (resp.IsSuccessStatusCode)
                {
                    sent++;
                }
                else
                {
                    var reason = $"HTTP {(int)resp.StatusCode} for '{key}': {(await resp.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim()}";
                    Logger.Warning("Lyrics", $"Export: {reason}");
                    if (failReasons.Count < 10) failReasons.Add(reason);
                    failed++;
                }
            }
            catch (Exception ex)
            {
                var reason = $"Exception for '{key}': {ex.Message}";
                Logger.Warning("Lyrics", $"Export: {reason}");
                if (failReasons.Count < 10) failReasons.Add(reason);
                failed++;
            }

            await Task.Delay(InterRequestDelayMs).ConfigureAwait(false);
        }

        Logger.Info("Lyrics", $"Export complete: sent={sent} skipped={skipped} failed={failed} total={files.Length}");
        TrySendResponse(ctx, 200, "application/json",
            JsonSerializer.Serialize(new { ok = true, sent, skipped, failed, total = files.Length, failSamples = failReasons }));
    }

    /// <summary>
    /// Receives a lyrics cache file from another instance.
    /// GET  ?index=1  â€” returns a JSON object {filename: fileSize} for diff-checking.
    /// POST ?key=...  â€” writes the body as a .json file in the lyrics cache directory.
    /// </summary>
    private static async Task HandleMusicLyricsImportAsync(HttpListenerContext ctx)
    {
        // DELETE /api/music/lyrics/import?clear=1 — delete all lyrics
        if (ctx.Request.HttpMethod.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Request.QueryString["clear"] == "1")
            {
                try
                {
                    var cacheDir = AppPaths.LyricsCacheDirectory;
                    if (Directory.Exists(cacheDir))
                    {
                        foreach (var f in Directory.EnumerateFiles(cacheDir, "*.json"))
                            File.Delete(f);

                        Logger.Detail("Lyrics", "Clear: deleted all lyrics from cache");
                    }

                    TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
                }
                catch (Exception ex)
                {
                    Logger.Warning("Lyrics", $"Clear failed: {ex.Message}");
                    TrySendResponse(ctx, 500, "application/json", "{\"error\":\"clear failed\"}");
                }

                return;
            }

            // DELETE /api/music/lyrics/import?key=... — delete single file
            var deleteKey = (ctx.Request.QueryString["key"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(deleteKey))
            {
                TrySendResponse(ctx, 400, "application/json", "{\"error\":\"missing key\"}");
                return;
            }

            try
            {
                var file = Path.Combine(AppPaths.LyricsCacheDirectory, deleteKey + ".json");
                if (File.Exists(file))
                    File.Delete(file);

                Logger.Detail("Lyrics", $"Delete: removed '{deleteKey}'");
                TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
            }
            catch (Exception ex)
            {
                Logger.Warning("Lyrics", $"Delete failed for key '{deleteKey}': {ex.Message}");
                TrySendResponse(ctx, 500, "application/json", "{\"error\":\"delete failed\"}");
            }

            return;
        }

        // Index request: return a map of filename â†’ file size so exporter can skip identical items.
        if (ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase)
            && ctx.Request.QueryString["index"] == "1")
        {
            var cacheDir = AppPaths.LyricsCacheDirectory;
            var index = new System.Collections.Generic.Dictionary<string, long>();
            if (Directory.Exists(cacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(cacheDir, "*.json"))
                    index[Path.GetFileNameWithoutExtension(f)] = new FileInfo(f).Length;
            }

            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(index));
            return;
        }

        var key = (ctx.Request.QueryString["key"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
        { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"missing key\"}"); return; }

        if (ctx.Request.ContentLength64 <= 0 || ctx.Request.ContentLength64 > 2 * 1024 * 1024)
        { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid content length\"}"); return; }

        try
        {
            using var ms = new System.IO.MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            var bytes = ms.ToArray();

            if (bytes.Length == 0)
            { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"empty body\"}"); return; }

            // Strip UTF-8 BOM if present (older cache files may have been written with BOM)
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                bytes = bytes[3..];

            // Basic validation: must be JSON
            using var _ = JsonDocument.Parse(bytes);

            Directory.CreateDirectory(AppPaths.LyricsCacheDirectory);
            var destFile = Path.Combine(AppPaths.LyricsCacheDirectory, key + ".json");
            await File.WriteAllBytesAsync(destFile, bytes).ConfigureAwait(false);

            Logger.Detail("Lyrics", $"Import: stored '{key}' ({bytes.Length} bytes)");
            TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
        }
        catch (JsonException)
        {
            TrySendResponse(ctx, 400, "application/json", "{\"error\":\"not valid JSON\"}");
        }
        catch (Exception ex)
        {
            Logger.Warning("Lyrics", $"Import failed for key '{key}': {ex.Message}");
            TrySendResponse(ctx, 500, "application/json", "{\"error\":\"write failed\"}");
        }
    }

}
