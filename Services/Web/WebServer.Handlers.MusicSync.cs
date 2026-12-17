using System.IO;
using System.Net;
using System.Text.Json;

namespace RemotePlay;

internal sealed partial class WebServer
{
    // -----------------------------------------------------------------------
    // All-peers sync  (/api/sync/all)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Pushes covers, lyrics and offsets to every discovered non-self peer.
    /// Responds with Server-Sent Events so the client can show live progress.
    /// Body (JSON): { "offsets": { ... } }   (offsets map from localStorage)
    /// </summary>
    private async Task HandleSyncAllAsync(HttpListenerContext ctx)
    {
        // Read optional offsets payload first, before we touch the response.
        Dictionary<string, JsonElement>? offsetsMap = null;
        try
        {
            using var sr = new System.IO.StreamReader(ctx.Request.InputStream);
            var body = await sr.ReadToEndAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("offsets", out var o) && o.ValueKind == JsonValueKind.Object)
                {
                    offsetsMap = [];
                    foreach (var prop in o.EnumerateObject())
                        offsetsMap[prop.Name] = prop.Value.Clone();
                }
            }
        }
        catch { /* offsets are best-effort */ }

        var peers = _broadcaster?.GetPeers()
            .Where(p => !p.IsSelf && !string.IsNullOrWhiteSpace(p.Host) && p.Port > 0)
            .ToArray() ?? [];

        // SSE headers — SendChunked is required so HttpListener flushes each event immediately
        // instead of buffering the entire response until the connection closes.
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.SendChunked = true;
        ctx.Response.AddHeader("Cache-Control", "no-store");
        ctx.Response.AddHeader("X-Accel-Buffering", "no");

        // bufferSize: 1 defeats the StreamWriter's own 4 KB write buffer so each event goes out immediately.
        await using var writer = new System.IO.StreamWriter(ctx.Response.OutputStream, System.Text.Encoding.UTF8, bufferSize: 1, leaveOpen: true);
        writer.AutoFlush = true;

        async Task SendEvent(string data)
        {
            try
            {
                await writer.WriteAsync($"data: {data}\n\n").ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
            }
            catch { /* client may have disconnected */ }
        }

        if (peers.Length == 0)
        {
            await SendEvent(JsonSerializer.Serialize(new { type = "done", message = "No peers discovered on the network yet." })).ConfigureAwait(false);
            return;
        }

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (sync-all)");

        int totalSent = 0, totalSkipped = 0, totalFailed = 0;

        foreach (var peer in peers)
        {
            var peerUrl = peer.Url.TrimEnd('/');
            await SendEvent(JsonSerializer.Serialize(new { type = "peer", peer = peer.Name, message = $"Syncing to {peer.Name} …" })).ConfigureAwait(false);

            // --- Covers ---
            await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "covers", message = "Pushing covers …" })).ConfigureAwait(false);
            try
            {
                var (artSent, artSkipped, artFailed) = await SyncAlbumArtToPeerAsync(http, peerUrl).ConfigureAwait(false);
                totalSent    += artSent;
                totalSkipped += artSkipped;
                totalFailed  += artFailed;
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "covers", sent = artSent, skipped = artSkipped, failed = artFailed })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "covers", message = ex.Message })).ConfigureAwait(false);
            }

            // --- Lyrics ---
            await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "lyrics", message = "Pushing lyrics …" })).ConfigureAwait(false);
            try
            {
                var (lSent, lSkipped, lFailed) = await SyncLyricsToPeerAsync(http, peerUrl).ConfigureAwait(false);
                totalSent    += lSent;
                totalSkipped += lSkipped;
                totalFailed  += lFailed;
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "lyrics", sent = lSent, skipped = lSkipped, failed = lFailed })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "lyrics", message = ex.Message })).ConfigureAwait(false);
            }

            // --- Offsets ---
            if (offsetsMap is { Count: > 0 })
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "offsets", message = "Pushing offsets …" })).ConfigureAwait(false);
                try
                {
                    var pushed = await SyncOffsetsToPeerAsync(http, peerUrl, offsetsMap).ConfigureAwait(false);
                    await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "offsets", sent = pushed, skipped = 0, failed = 0 })).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "offsets", message = ex.Message })).ConfigureAwait(false);
                }
            }
            else
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "offsets", sent = 0, skipped = 0, failed = 0, note = "no local offsets" })).ConfigureAwait(false);
            }
        }

        await SendEvent(JsonSerializer.Serialize(new { type = "done", peers = peers.Length, sent = totalSent, skipped = totalSkipped, failed = totalFailed })).ConfigureAwait(false);
        Logger.Info("Sync", $"All-peers sync complete: peers={peers.Length} sent={totalSent} skipped={totalSkipped} failed={totalFailed}");
    }

    private async Task HandleSyncFullAsync(HttpListenerContext ctx)
    {
        // Read optional offsets payload first, before we touch the response.
        Dictionary<string, JsonElement>? offsetsMap = null;
        try
        {
            using var sr = new System.IO.StreamReader(ctx.Request.InputStream);
            var body = await sr.ReadToEndAsync().ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(body))
            {
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("offsets", out var o) && o.ValueKind == JsonValueKind.Object)
                {
                    offsetsMap = [];
                    foreach (var prop in o.EnumerateObject())
                        offsetsMap[prop.Name] = prop.Value.Clone();
                }
            }
        }
        catch { /* offsets are best-effort */ }

        var peers = _broadcaster?.GetPeers()
            .Where(p => !p.IsSelf && !string.IsNullOrWhiteSpace(p.Host) && p.Port > 0)
            .ToArray() ?? [];

        // SSE headers — SendChunked is required so HttpListener flushes each event immediately
        // instead of buffering the entire response until the connection closes.
        ctx.Response.StatusCode = 200;
        ctx.Response.ContentType = "text/event-stream; charset=utf-8";
        ctx.Response.SendChunked = true;
        ctx.Response.AddHeader("Cache-Control", "no-store");
        ctx.Response.AddHeader("X-Accel-Buffering", "no");

        // bufferSize: 1 defeats the StreamWriter's own 4 KB write buffer so each event goes out immediately.
        await using var writer = new System.IO.StreamWriter(ctx.Response.OutputStream, System.Text.Encoding.UTF8, bufferSize: 1, leaveOpen: true);
        writer.AutoFlush = true;

        async Task SendEvent(string data)
        {
            try
            {
                await writer.WriteAsync($"data: {data}\n\n").ConfigureAwait(false);
                await writer.FlushAsync().ConfigureAwait(false);
                await ctx.Response.OutputStream.FlushAsync().ConfigureAwait(false);
            }
            catch { /* client may have disconnected */ }
        }

        if (peers.Length == 0)
        {
            await SendEvent(JsonSerializer.Serialize(new { type = "done", message = "No peers discovered on the network yet." })).ConfigureAwait(false);
            return;
        }

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (sync-full)");

        int totalSent = 0, totalSkipped = 0, totalFailed = 0;

        foreach (var peer in peers)
        {
            var peerUrl = peer.Url.TrimEnd('/');
            await SendEvent(JsonSerializer.Serialize(new { type = "peer", peer = peer.Name, message = $"Full sync to {peer.Name} …" })).ConfigureAwait(false);

            // --- Clear peer caches first (full sync semantics) ---
            await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "clear", message = "Clearing sync data on peer …" })).ConfigureAwait(false);
            try
            {
                using var clearCoversReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Delete, $"{peerUrl}/api/music/album-art/import?clear=1");
                using var clearCoversResp = await http.SendAsync(clearCoversReq).ConfigureAwait(false);
                if (!clearCoversResp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Failed to clear covers (HTTP {(int)clearCoversResp.StatusCode})");

                using var clearLyricsReq = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Delete, $"{peerUrl}/api/music/lyrics/import?clear=1");
                using var clearLyricsResp = await http.SendAsync(clearLyricsReq).ConfigureAwait(false);
                if (!clearLyricsResp.IsSuccessStatusCode)
                    throw new InvalidOperationException($"Failed to clear lyrics (HTTP {(int)clearLyricsResp.StatusCode})");

                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "clear", sent = 0, skipped = 0, failed = 0 })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "clear", message = ex.Message })).ConfigureAwait(false);
            }

            // --- Covers ---
            await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "covers", message = "Pushing covers …" })).ConfigureAwait(false);
            try
            {
                var (artSent, artSkipped, artFailed) = await SyncAlbumArtToPeerAsync(http, peerUrl).ConfigureAwait(false);
                totalSent    += artSent;
                totalSkipped += artSkipped;
                totalFailed  += artFailed;
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "covers", sent = artSent, skipped = artSkipped, failed = artFailed })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "covers", message = ex.Message })).ConfigureAwait(false);
            }

            // --- Lyrics ---
            await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "lyrics", message = "Pushing lyrics …" })).ConfigureAwait(false);
            try
            {
                var (lyricSent, lyricSkipped, lyricFailed) = await SyncLyricsToPeerAsync(http, peerUrl).ConfigureAwait(false);
                totalSent    += lyricSent;
                totalSkipped += lyricSkipped;
                totalFailed  += lyricFailed;
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "lyrics", sent = lyricSent, skipped = lyricSkipped, failed = lyricFailed })).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "lyrics", message = ex.Message })).ConfigureAwait(false);
            }

            // --- Offsets ---
            if (offsetsMap is { Count: > 0 })
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step", peer = peer.Name, step = "offsets", message = "Pushing offsets …" })).ConfigureAwait(false);
                try
                {
                    var pushed = await SyncOffsetsToPeerAsync(http, peerUrl, offsetsMap).ConfigureAwait(false);
                    await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "offsets", sent = pushed, skipped = 0, failed = 0 })).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    await SendEvent(JsonSerializer.Serialize(new { type = "step_error", peer = peer.Name, step = "offsets", message = ex.Message })).ConfigureAwait(false);
                }
            }
            else
            {
                await SendEvent(JsonSerializer.Serialize(new { type = "step_done", peer = peer.Name, step = "offsets", sent = 0, skipped = 0, failed = 0, note = "no local offsets" })).ConfigureAwait(false);
            }
        }

        await SendEvent(JsonSerializer.Serialize(new { type = "done", peers = peers.Length, sent = totalSent, skipped = totalSkipped, failed = totalFailed })).ConfigureAwait(false);
        Logger.Info("Sync", $"Full-peers sync complete: peers={peers.Length} sent={totalSent} skipped={totalSkipped} failed={totalFailed}");
    }

    private static async Task<(int sent, int skipped, int failed)> SyncAlbumArtToPeerAsync(System.Net.Http.HttpClient http, string peerUrl)
    {
        if (!Directory.Exists(AlbumArtCacheDir)) return (0, 0, 0);

        var files = Directory.EnumerateFiles(AlbumArtCacheDir, "*.jpg")
            .Where(f => new FileInfo(f).Length > 0)
            .ToArray();

        // Fetch remote index for diff-based skipping.
        Dictionary<string, long>? remoteIndex = null;
        try
        {
            var idxRes = await http.GetAsync($"{peerUrl}/api/music/album-art/import?index=1").ConfigureAwait(false);
            if (idxRes.IsSuccessStatusCode)
            {
                var idxJson = await idxRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var idxDoc = JsonDocument.Parse(idxJson);
                remoteIndex = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in idxDoc.RootElement.EnumerateObject())
                    remoteIndex[prop.Name] = prop.Value.GetInt64();
            }
        }
        catch { /* proceed without index */ }

        int sent = 0, skipped = 0, failed = 0;
        var importBase = $"{peerUrl}/api/music/album-art/import";
        const int DelayMs = 50, MaxRetries = 3;

        foreach (var file in files)
        {
            var key = Path.GetFileNameWithoutExtension(file);
            try
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
                { skipped++; continue; }

                if (remoteIndex is not null
                    && remoteIndex.TryGetValue(key, out var remoteSize)
                    && remoteSize == bytes.LongLength)
                { skipped++; continue; }

                var url = $"{importBase}?key={Uri.EscapeDataString(key)}";
                System.Net.Http.HttpResponseMessage resp = null!;
                int retryMs = 2000, attempt = 0;
                while (true)
                {
                    using var content = new System.Net.Http.ByteArrayContent(bytes);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    resp = await http.PostAsync(url, content).ConfigureAwait(false);
                    if ((int)resp.StatusCode != 429 || attempt >= MaxRetries) break;
                    if (resp.Headers.RetryAfter?.Delta is { } d) retryMs = (int)d.TotalMilliseconds + 200;
                    await Task.Delay(retryMs).ConfigureAwait(false);
                    retryMs = Math.Min(retryMs * 2, 30_000);
                    attempt++;
                }
                if (resp.IsSuccessStatusCode) sent++; else failed++;
            }
            catch { failed++; }
            await Task.Delay(DelayMs).ConfigureAwait(false);
        }
        return (sent, skipped, failed);
    }

    private static async Task<(int sent, int skipped, int failed)> SyncLyricsToPeerAsync(System.Net.Http.HttpClient http, string peerUrl)
    {
        var cacheDir = AppPaths.LyricsCacheDirectory;
        if (!Directory.Exists(cacheDir)) return (0, 0, 0);

        var files = Directory.EnumerateFiles(cacheDir, "*.json")
            .Where(f => new FileInfo(f).Length > 0)
            .ToArray();

        // Fetch remote index.
        Dictionary<string, long>? remoteIndex = null;
        try
        {
            var idxRes = await http.GetAsync($"{peerUrl}/api/music/lyrics/import?index=1").ConfigureAwait(false);
            if (idxRes.IsSuccessStatusCode)
            {
                var idxJson = await idxRes.Content.ReadAsStringAsync().ConfigureAwait(false);
                using var idxDoc = JsonDocument.Parse(idxJson);
                remoteIndex = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                foreach (var prop in idxDoc.RootElement.EnumerateObject())
                    remoteIndex[prop.Name] = prop.Value.GetInt64();
            }
        }
        catch { /* proceed without index */ }

        int sent = 0, skipped = 0, failed = 0;
        var importBase = $"{peerUrl}/api/music/lyrics/import";
        const int DelayMs = 30, MaxRetries = 3;

        foreach (var file in files)
        {
            var key = Path.GetFileNameWithoutExtension(file);
            try
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                if (remoteIndex is not null
                    && remoteIndex.TryGetValue(key, out var remoteSize)
                    && remoteSize == bytes.LongLength)
                { skipped++; continue; }

                var url = $"{importBase}?key={Uri.EscapeDataString(key)}";
                System.Net.Http.HttpResponseMessage resp = null!;
                int retryMs = 2000, attempt = 0;
                while (true)
                {
                    using var content = new System.Net.Http.ByteArrayContent(bytes);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
                    resp = await http.PostAsync(url, content).ConfigureAwait(false);
                    if ((int)resp.StatusCode != 429 || attempt >= MaxRetries) break;
                    if (resp.Headers.RetryAfter?.Delta is { } d) retryMs = (int)d.TotalMilliseconds + 200;
                    await Task.Delay(retryMs).ConfigureAwait(false);
                    retryMs = Math.Min(retryMs * 2, 30_000);
                    attempt++;
                }
                if (resp.IsSuccessStatusCode) sent++; else failed++;
            }
            catch { failed++; }
            await Task.Delay(DelayMs).ConfigureAwait(false);
        }
        return (sent, skipped, failed);
    }

    private static async Task<int> SyncOffsetsToPeerAsync(System.Net.Http.HttpClient http, string peerUrl, Dictionary<string, JsonElement> offsetsMap)
    {
        var json = JsonSerializer.Serialize(offsetsMap);
        using var content = new System.Net.Http.StringContent(json, System.Text.Encoding.UTF8, "application/json");
        var resp = await http.PostAsync($"{peerUrl}/api/music/lyrics/offsets", content).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return offsetsMap.Count;
    }

}
