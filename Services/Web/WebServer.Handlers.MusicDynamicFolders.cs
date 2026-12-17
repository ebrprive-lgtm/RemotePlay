using System.IO;
using System.Net;
using System.Text.Json;

namespace RemotePlay;

internal sealed partial class WebServer
{
    // â”€â”€ rpDynamic folder handlers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>PUT /api/music/dynamic â€” create a new .rpDynamic file. Body JSON: { dir, name, count }</summary>
    private void HandleMusicDynamicCreate(HttpListenerContext ctx)
    {
        if (!string.Equals(ctx.Request.HttpMethod, "PUT", StringComparison.OrdinalIgnoreCase))
        {
            TrySendResponse(ctx, 405, "text/plain", "Method not allowed");
            return;
        }
        using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8, leaveOpen: true);
        var body = reader.ReadToEnd();
        JsonElement root;
        try { using var doc = JsonDocument.Parse(body); root = doc.RootElement.Clone(); }
        catch { TrySendResponse(ctx, 400, "text/plain", "Invalid JSON"); return; }

        var dir = root.TryGetProperty("dir", out var dp) ? dp.GetString() ?? string.Empty : string.Empty;
        var name = root.TryGetProperty("name", out var np) ? (np.GetString() ?? "My Dynamic Folder").Trim() : "My Dynamic Folder";
        var count = root.TryGetProperty("count", out var cp) ? cp.GetInt32() : 20;
        var sort = root.TryGetProperty("sort", out var sp) ? sp.GetString() ?? "random" : "random";
        var mode = root.TryGetProperty("mode", out var mp) ? mp.GetString() ?? "sample" : "sample";
        var recursive = !root.TryGetProperty("recursive", out var rp) || rp.GetBoolean();
        var include = root.TryGetProperty("include", out var ip) && ip.ValueKind == JsonValueKind.Array
            ? [.. ip.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)]
            : (string[])[];
        var exclude = root.TryGetProperty("exclude", out var ep) && ep.ValueKind == JsonValueKind.Array
            ? [.. ep.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)]
            : (string[])[];
        var genre = root.TryGetProperty("genre", out var gp) ? gp.GetString() ?? string.Empty : string.Empty;
        var yearFrom = ParseOptionalIntProperty(root, "yearFrom");
        var yearTo = ParseOptionalIntProperty(root, "yearTo");
        var minDuration = ParseOptionalDurationProperty(root, "minDuration");
        var maxDuration = ParseOptionalDurationProperty(root, "maxDuration");
        var maxTotalDuration = ParseOptionalDurationProperty(root, "maxTotalDuration");
        var autoPlay = root.TryGetProperty("autoPlay", out var app) && app.ValueKind == JsonValueKind.True;

        if (!Directory.Exists(dir))
        {
            TrySendResponse(ctx, 400, "text/plain", "Directory not found");
            return;
        }

        // Sanitise filename
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(name)) name = "My Dynamic Folder";

        var filePath = Path.Combine(dir, name + ".rpDynamic");
        var settings = new
        {
            name,
            count,
            sort,
            mode,
            recursive,
            include,
            exclude,
            genre,
            yearFrom,
            yearTo,
            minDuration,
            maxDuration,
            maxTotalDuration,
            autoPlay
        };
        try
        {
            File.WriteAllText(filePath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex)
        {
            TrySendResponse(ctx, 500, "text/plain", $"Cannot create file: {ex.Message}");
            return;
        }
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true, path = WebPathHelpers.EncodePath(filePath) }));
    }

    /// <summary>GET /api/music/dynamic?path=... â€” read settings from a .rpDynamic file.</summary>
    private void HandleMusicDynamicGet(HttpListenerContext ctx)
    {
        var encodedPath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(encodedPath)) { TrySendResponse(ctx, 400, "text/plain", "Missing path"); return; }
        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath)) { TrySendResponse(ctx, 404, "text/plain", "Not found"); return; }
        try
        {
            var json = File.ReadAllText(filePath);
            TrySendResponse(ctx, 200, "application/json", json);
        }
        catch (Exception ex) { TrySendResponse(ctx, 500, "text/plain", ex.Message); }
    }

    /// <summary>POST /api/music/dynamic?path=... â€” save updated settings to a .rpDynamic file. Body JSON: { name, count }</summary>
    private void HandleMusicDynamicSave(HttpListenerContext ctx)
    {
        if (!string.Equals(ctx.Request.HttpMethod, "POST", StringComparison.OrdinalIgnoreCase))
        {
            TrySendResponse(ctx, 405, "text/plain", "Method not allowed");
            return;
        }
        var encodedPath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(encodedPath)) { TrySendResponse(ctx, 400, "text/plain", "Missing path"); return; }
        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath)) { TrySendResponse(ctx, 404, "text/plain", "Not found"); return; }

        using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8, leaveOpen: true);
        var body = reader.ReadToEnd();
        JsonElement root;
        try { using var doc = JsonDocument.Parse(body); root = doc.RootElement.Clone(); }
        catch { TrySendResponse(ctx, 400, "text/plain", "Invalid JSON"); return; }

        var newName = root.TryGetProperty("name", out var np) ? (np.GetString() ?? string.Empty).Trim() : string.Empty;

        // Load existing settings first so a rename-only POST doesn't lose other fields
        JsonElement existing = default;
        string? lastExpanded = null;
        try
        {
            var existingJson = File.ReadAllText(filePath);
            using var existDoc = JsonDocument.Parse(existingJson);
            existing = existDoc.RootElement.Clone();
            if (existing.TryGetProperty("lastExpanded", out var lep)) lastExpanded = lep.GetString();
        }
        catch { }

        T ExistOr<T>(string key, Func<JsonElement, T> get, T fallback)
        {
            if (existing.ValueKind == JsonValueKind.Object && existing.TryGetProperty(key, out var ep))
                try { return get(ep); } catch { }
            return fallback;
        }

        var count = root.TryGetProperty("count", out var cp) ? cp.GetInt32() : ExistOr("count", e => e.GetInt32(), 20);
        var sort = root.TryGetProperty("sort", out var sp) ? sp.GetString() ?? "random" : ExistOr("sort", e => e.GetString() ?? "random", "random");
        var mode = root.TryGetProperty("mode", out var mp) ? mp.GetString() ?? "sample" : ExistOr("mode", e => e.GetString() ?? "sample", "sample");
        var recursive = root.TryGetProperty("recursive", out var rp) ? rp.GetBoolean() : ExistOr("recursive", e => e.GetBoolean(), true);
        var include = root.TryGetProperty("include", out var ip) && ip.ValueKind == JsonValueKind.Array
            ? [.. ip.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)]
            : ExistOr("include", e => e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0).ToArray()
                : (string[])[], (string[])[]);
        var exclude = root.TryGetProperty("exclude", out var ep2) && ep2.ValueKind == JsonValueKind.Array
            ? [.. ep2.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)]
            : ExistOr("exclude", e => e.ValueKind == JsonValueKind.Array
                ? e.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0).ToArray()
                : (string[])[],  (string[])[]);
        var genre        = root.TryGetProperty("genre",       out var gp)  ? gp.GetString()  ?? string.Empty : ExistOr("genre",       e => e.GetString() ?? string.Empty, string.Empty);
        // For nullable number fields: key present + Number = use it; key present + Null = explicit clear (null); key absent = fall back to existing value.
        var yearFrom         = root.TryGetProperty("yearFrom",         out var yfp) ? ParseOptionalInt(yfp) : ExistOr("yearFrom", ParseOptionalInt, null);
        var yearTo           = root.TryGetProperty("yearTo",           out var ytp) ? ParseOptionalInt(ytp) : ExistOr("yearTo", ParseOptionalInt, null);
        var minDuration      = root.TryGetProperty("minDuration",      out var mnp) ? ParseOptionalDurationSeconds(mnp) : ExistOr("minDuration", ParseOptionalDurationSeconds, null);
        var maxDuration      = root.TryGetProperty("maxDuration",      out var mxp) ? ParseOptionalDurationSeconds(mxp) : ExistOr("maxDuration", ParseOptionalDurationSeconds, null);
        var maxTotalDuration = root.TryGetProperty("maxTotalDuration", out var mtp) ? ParseOptionalDurationSeconds(mtp) : ExistOr("maxTotalDuration", ParseOptionalDurationSeconds, null);
        var autoPlay         = root.TryGetProperty("autoPlay",         out var app) ? app.GetBoolean() : ExistOr("autoPlay",         e => e.GetBoolean(), false);

        // If name changed, rename the file
        var dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        var currentName = Path.GetFileNameWithoutExtension(filePath);
        var targetPath = filePath;
        if (!string.IsNullOrWhiteSpace(newName) && !string.Equals(newName, currentName, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var c in Path.GetInvalidFileNameChars()) newName = newName.Replace(c, '_');
            targetPath = Path.Combine(dir, newName + ".rpDynamic");
            try { File.Move(filePath, targetPath, overwrite: false); }
            catch (Exception ex) { TrySendResponse(ctx, 500, "text/plain", $"Cannot rename: {ex.Message}"); return; }
        }

        var effectiveName = string.IsNullOrWhiteSpace(newName) ? currentName : newName;
        var settings = new
        {
            name = effectiveName, count, sort, mode, recursive, include, exclude,
            genre, yearFrom, yearTo, minDuration, maxDuration, maxTotalDuration, autoPlay,
            lastExpanded
        };
        try
        {
            File.WriteAllText(targetPath, JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch (Exception ex) { TrySendResponse(ctx, 500, "text/plain", ex.Message); return; }
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true, path = WebPathHelpers.EncodePath(targetPath) }));
    }

    /// <summary>DELETE /api/music/dynamic?path=... â€” permanently delete a .rpDynamic file.</summary>
    private void HandleMusicDynamicDelete(HttpListenerContext ctx)
    {
        var encodedPath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(encodedPath)) { TrySendResponse(ctx, 400, "text/plain", "Missing path"); return; }
        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!filePath.EndsWith(".rpDynamic", StringComparison.OrdinalIgnoreCase))
        { TrySendResponse(ctx, 400, "text/plain", "Not a dynamic folder file"); return; }
        if (!File.Exists(filePath)) { TrySendResponse(ctx, 404, "text/plain", "Not found"); return; }
        try { File.Delete(filePath); }
        catch (Exception ex) { TrySendResponse(ctx, 500, "text/plain", ex.Message); return; }
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true }));
    }

    private static readonly string[] _musicAudioExtensions = [".mp3", ".flac", ".ogg", ".aac", ".m4a", ".wav", ".wma", ".opus", ".ape"];

    /// <summary>GET /api/music/dynamic/expand?path=... â€” resolve the track list for a .rpDynamic folder.</summary>
    private void HandleMusicDynamicExpand(HttpListenerContext ctx)
    {
        var encodedPath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(encodedPath)) { TrySendResponse(ctx, 400, "text/plain", "Missing path"); return; }
        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath)) { TrySendResponse(ctx, 404, "text/plain", "Not found"); return; }

        string settingsJson;
        try { settingsJson = File.ReadAllText(filePath); }
        catch (Exception ex) { TrySendResponse(ctx, 500, "text/plain", ex.Message); return; }

        int count = 20;
        string displayName = Path.GetFileNameWithoutExtension(filePath);
        string sort = "random";      // random | newest | oldest | alphabetical
        string mode = "sample";      // sample | all
        bool recursive = true;
        string[] include = [];
        string[] exclude = [];
        string genre = string.Empty;
        int? yearFrom = null;
        int? yearTo = null;
        string artist = string.Empty;
        int? minDuration = null;
        int? maxDuration = null;
        int? maxTotalDuration = null;

        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            var root = doc.RootElement;
            if (root.TryGetProperty("count",       out var cp))  count       = cp.GetInt32();
            if (root.TryGetProperty("name",        out var np))  displayName = np.GetString() ?? displayName;
            if (root.TryGetProperty("sort",        out var sp))  sort        = sp.GetString() ?? sort;
            if (root.TryGetProperty("mode",        out var mp))  mode        = mp.GetString() ?? mode;
            if (root.TryGetProperty("recursive",   out var rp))  recursive   = rp.GetBoolean();
            if (root.TryGetProperty("include",     out var ip)   && ip.ValueKind  == JsonValueKind.Array)
                include = [.. ip.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)];
            if (root.TryGetProperty("exclude",     out var exP)  && exP.ValueKind == JsonValueKind.Array)
                exclude = [.. exP.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)];
            if (root.TryGetProperty("genre",       out var gp))  genre    = gp.GetString()  ?? string.Empty;
            if (root.TryGetProperty("artist",      out var ap))  artist   = ap.GetString()  ?? string.Empty;
            yearFrom = ParseOptionalIntProperty(root, "yearFrom");
            yearTo = ParseOptionalIntProperty(root, "yearTo");
            minDuration = ParseOptionalDurationProperty(root, "minDuration");
            maxDuration = ParseOptionalDurationProperty(root, "maxDuration");
            maxTotalDuration = ParseOptionalDurationProperty(root, "maxTotalDuration");
        }
        catch { }

        var baseDir = Path.GetDirectoryName(filePath) ?? string.Empty;
        var baseDirSlash = baseDir.EndsWith(Path.DirectorySeparatorChar) ? baseDir : baseDir + Path.DirectorySeparatorChar;
        bool needsTagFilter = !string.IsNullOrWhiteSpace(genre) || !string.IsNullOrWhiteSpace(artist)
            || yearFrom.HasValue || yearTo.HasValue || minDuration.HasValue || maxDuration.HasValue;

        Logger.Info("DynamicExpand", $"Expanding '{displayName}' | baseDir='{baseDir}' sort={sort} mode={mode} count={count} recursive={recursive} include=[{string.Join(", ", include)}] exclude=[{string.Join(", ", exclude)}] genre='{genre}' artist='{artist}' yearFrom={yearFrom} yearTo={yearTo} minDuration={minDuration} maxDuration={maxDuration} maxTotalDuration={maxTotalDuration}");

        // â”€â”€ Phase 1: candidate selection from in-memory index (zero filesystem I/O) â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        // Take a snapshot of the index so we work on a consistent array without holding a lock.
        // If the index is empty and no scan is running, kick one off so future calls are fast.
        if (_musicIndex.Length == 0 && !_isMusicIndexing)
            StartMusicIndexRefresh();
        var index = _musicIndex;
        if (index.Length == 0)
            Logger.Warning("DynamicExpand", "Music index is empty â€” results may be incomplete. Index scan is in progress.");

        // Collect M3U-sourced candidates from the in-memory M3U index (zero filesystem I/O).
        var m3uSnapshot = _m3uIndex;
        var trackYearHint = _m3uTrackYearHints;
        var globalTrackAlbumHint = _m3uTrackAlbumHints;
        var trackAlbumHint = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var m3uCandidates = new List<string>();
        int m3uFileCount = 0;

        Logger.Info("DynamicExpand", $"M3U index contains {m3uSnapshot.Count} playlist(s) total. baseDirSlash='{baseDirSlash}'");
        if (m3uSnapshot.Count > 0)
        {
            // Log up to 5 sample keys so we can see what paths are stored
            int sampleCount = 0;
            foreach (var k in m3uSnapshot.Keys)
            {
                Logger.Info("DynamicExpand", $"  M3U index sample: '{k}'");
                if (++sampleCount >= 5) break;
            }
        }

        foreach (var kv in m3uSnapshot)
        {
            var m3uPath = kv.Key;
            var entry = kv.Value;

            // Must be under baseDir
            if (!m3uPath.StartsWith(baseDirSlash, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Info("DynamicExpand", $"  SKIP (not under baseDir): '{m3uPath}'");
                continue;
            }
            if (!recursive)
            {
                // Non-recursive: the M3U itself must be directly in baseDir (no subdirectory)
                var rel = m3uPath[baseDirSlash.Length..];
                if (rel.IndexOfAny([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar]) >= 0) continue;
            }

            // Apply include/exclude filters to the M3U's parent folder path (not the filename).
            // The user's filter terms describe folder names, not playlist filenames.
            var m3uDir  = Path.GetDirectoryName(m3uPath) ?? string.Empty;
            var m3uDirRel = m3uDir.Length > baseDirSlash.Length ? m3uDir[baseDirSlash.Length..] : string.Empty;
            Logger.Info("DynamicExpand", $"  Checking M3U: '{m3uPath}' | m3uDirRel='{m3uDirRel}' | tracks={entry.TrackPaths.Length}");
            if (include.Length > 0 && !include.Any(p => m3uDirRel.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                Logger.Info("DynamicExpand", $"    SKIP (include filter '{string.Join(",", include)}' not matched by m3uDirRel='{m3uDirRel}')");
                continue;
            }
            if (exclude.Length > 0 &&  exclude.Any(p => m3uDirRel.Contains(p, StringComparison.OrdinalIgnoreCase))) continue;

            int added = 0;
            foreach (var track in entry.TrackPaths)
            {
                // Keep M3U-sourced tracks scoped to this dynamic folder's base directory
                // so an artist-scoped dynamic folder cannot pull songs from other artists.
                if (!track.StartsWith(baseDirSlash, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!recursive && track.IndexOf(Path.DirectorySeparatorChar, baseDirSlash.Length) >= 0)
                    continue;
                if (!_musicAudioExtensions.Contains(Path.GetExtension(track), StringComparer.OrdinalIgnoreCase))
                    continue;

                if (include.Length > 0)
                {
                    var trackDir = Path.GetDirectoryName(track) ?? string.Empty;
                    var dirRel = trackDir.Length > baseDirSlash.Length ? trackDir[baseDirSlash.Length..] : string.Empty;
                    if (!include.Any(p => dirRel.Contains(p, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }
                if (exclude.Length > 0)
                {
                    var trackDir = Path.GetDirectoryName(track) ?? string.Empty;
                    var dirRel = trackDir.Length > baseDirSlash.Length ? trackDir[baseDirSlash.Length..] : string.Empty;
                    if (exclude.Any(p => dirRel.Contains(p, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }

                if (!seen.Add(track)) continue;
                m3uCandidates.Add(track);
                trackAlbumHint[track] = entry.AlbumHint;
                added++;
            }
            if (added > 0) m3uFileCount++;
        }

        // Index-based candidates: filter by path only (no I/O)
        // Note: include/exclude filters apply to M3U selection above. Tracks discovered
        // directly from the audio index are scoped by baseDir/recursive only â€” the
        // include filter controls which M3U playlists contribute tracks, not the
        // physical location of the audio files themselves.
        var indexCandidates = new List<string>();
        foreach (var mf in index)
        {
            var f = mf.FullPath;
            // Must be under baseDir (respect recursive flag)
            if (!f.StartsWith(baseDirSlash, StringComparison.OrdinalIgnoreCase)) continue;
            if (!recursive && f.IndexOf(Path.DirectorySeparatorChar, baseDirSlash.Length) >= 0) continue;
            if (!_musicAudioExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)) continue;
            if (!seen.Add(f)) continue; // already from an M3U

            // When an include filter is active, only include direct-index tracks when they
            // live inside a folder whose path matches the filter â€” otherwise the user would
            // get unrelated tracks mixed in alongside their M3U-scoped results.
            if (include.Length > 0)
            {
                var dir = Path.GetDirectoryName(f) ?? string.Empty;
                var dirRel = dir.Length > baseDirSlash.Length ? dir[baseDirSlash.Length..] : string.Empty;
                if (!include.Any(p => dirRel.Contains(p, StringComparison.OrdinalIgnoreCase))) continue;
            }
            if (exclude.Length > 0)
            {
                var dir = Path.GetDirectoryName(f) ?? string.Empty;
                var dirRel = dir.Length > baseDirSlash.Length ? dir[baseDirSlash.Length..] : string.Empty;
                if (exclude.Any(p => dirRel.Contains(p, StringComparison.OrdinalIgnoreCase))) continue;
            }

            indexCandidates.Add(f);
        }

        Logger.Info("DynamicExpand", $"Candidates: {indexCandidates.Count} from index + {m3uCandidates.Count} from {m3uFileCount} M3U(s)");

        // â”€â”€ Phase 2: order, lazy-filter, pick â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
        var rng = new Random();

        IEnumerable<string> OrderCandidates(List<string> src) => sort switch
        {
            "newest"       => src.OrderByDescending(f => new FileInfo(f).LastWriteTimeUtc),
            "oldest"       => src.OrderBy(f => new FileInfo(f).LastWriteTimeUtc),
            "alphabetical" => src.OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase),
            _              => src.OrderBy(_ => rng.Next()),   // random: shuffle in-place via LINQ key
        };

        // For random mode we want a real Fisher-Yates shuffle so we avoid enumerating the full list
        // (LINQ OrderBy on a random key materialises everything). Shuffle each bucket separately.
        static void FisherYates(List<string> list, Random r)
        {
            for (int i = list.Count - 1; i > 0; i--)
            {
                int j = r.Next(i + 1);
                (list[i], list[j]) = (list[j], list[i]);
            }
        }

        IEnumerable<string> orderedCandidates;
        if (sort == "random")
        {
            FisherYates(indexCandidates, rng);
            FisherYates(m3uCandidates, rng);
            // Interleave: yield index and m3u candidates alternately so both sources are represented
            orderedCandidates = indexCandidates.Concat(m3uCandidates);
        }
        else
        {
            orderedCandidates = OrderCandidates(indexCandidates).Concat(OrderCandidates(m3uCandidates));
        }

        // Build a fast path→MusicFile lookup for in-memory genre/year/duration checks AND
        // to allow BuildMusicFileObj to skip a TagLib read for tracks already in the index.
        var indexLookup = new Dictionary<string, MusicFile>(index.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var mf in index)
            indexLookup.TryAdd(mf.FullPath, mf);

        static bool TryResolveDurationSeconds(string path, Dictionary<string, MusicFile> lookup, out int durationSeconds)
        {
            if (lookup.TryGetValue(path, out var indexed) && indexed.Duration >= 0)
            {
                durationSeconds = indexed.Duration;
                return true;
            }

            try
            {
                using var tf = TagLib.File.Create(path);
                durationSeconds = (int)Math.Round(tf.Properties.Duration.TotalSeconds);
                return durationSeconds >= 0;
            }
            catch
            {
                durationSeconds = -1;
                return false;
            }
        }

        var isAllMode = string.Equals(mode, "all", StringComparison.OrdinalIgnoreCase);
        var isMaxTotalDurationMode = string.Equals(mode, "maxTotalDuration", StringComparison.OrdinalIgnoreCase);
        var totalDurationLimitSeconds = isMaxTotalDurationMode ? Math.Max(1, maxTotalDuration ?? 0) : 0;
        int need = (isAllMode || isMaxTotalDurationMode) ? int.MaxValue : Math.Max(1, count);
        var picked = new List<string>(Math.Min(need, 200));
        int pickedDurationTotalSeconds = 0;

        foreach (var f in orderedCandidates)
        {
            if (picked.Count >= need) break;

            int effectiveDurationSeconds = -1;

            // Filter: use cached metadata from the index when available.
            // Sentinel values for Duration:
            //   -1 = not yet enriched (enrichment still running)  → pass: don't exclude during warm-up
            //   -2 = enrichment attempted but TagLib failed       → exclude when any metadata filter is active
            //   >=0 = real value
            if (needsTagFilter)
            {
                string? trackGenre = null;
                uint trackYear = 0;
                int trackDuration = -1;

                bool fromIndex = indexLookup.TryGetValue(f, out var cachedMf);
                if (fromIndex)
                {
                    trackGenre = cachedMf!.Genre;
                    trackYear = cachedMf.Year;
                    trackDuration = cachedMf.Duration;
                }

                var needsArtist = !string.IsNullOrWhiteSpace(artist);
                var needsTagRead = !fromIndex
                    || needsArtist
                    || ((yearFrom.HasValue || yearTo.HasValue) && trackYear == 0)
                    || ((minDuration.HasValue || maxDuration.HasValue || isMaxTotalDurationMode) && trackDuration < 0)
                    || (!string.IsNullOrWhiteSpace(genre) && string.IsNullOrWhiteSpace(trackGenre));

                if (needsTagRead)
                {
                    try
                    {
                        using var tagFile = TagLib.File.Create(f);
                        if (string.IsNullOrWhiteSpace(trackGenre))
                            trackGenre = tagFile.Tag.FirstGenre;
                        if (trackYear == 0)
                            trackYear = tagFile.Tag.Year;
                        if (trackDuration < 0)
                            trackDuration = (int)Math.Round(tagFile.Properties.Duration.TotalSeconds);

                        if (needsArtist)
                        {
                            var performers = tagFile.Tag.AlbumArtists.Length > 0 ? tagFile.Tag.AlbumArtists : tagFile.Tag.Performers;
                            var ta = performers.Length > 0 ? performers[0] : null;
                            if (ta == null || !ta.Contains(artist, StringComparison.OrdinalIgnoreCase)) continue;
                        }
                    }
                    catch
                    {
                        if (needsArtist)
                            continue;
                    }
                }

                effectiveDurationSeconds = trackDuration;

                if (!string.IsNullOrWhiteSpace(genre) && (trackGenre == null || !trackGenre.Contains(genre, StringComparison.OrdinalIgnoreCase)))
                    continue;

                if (yearFrom.HasValue || yearTo.HasValue)
                {
                    if (trackYear == 0 && trackYearHint.TryGetValue(f, out var hintedYear))
                        trackYear = (uint)hintedYear;

                    if (trackYear == 0) continue;
                    if (yearFrom.HasValue && trackYear < (uint)yearFrom.Value) continue;
                    if (yearTo.HasValue && trackYear > (uint)yearTo.Value) continue;
                }

                if (minDuration.HasValue || maxDuration.HasValue)
                {
                    if (trackDuration < 0) continue;
                    if (minDuration.HasValue && trackDuration < minDuration.Value) continue;
                    if (maxDuration.HasValue && trackDuration > maxDuration.Value) continue;
                }
            }

            if (isMaxTotalDurationMode)
            {
                if (totalDurationLimitSeconds <= 0)
                    continue;

                if (effectiveDurationSeconds < 0 && !TryResolveDurationSeconds(f, indexLookup, out effectiveDurationSeconds))
                    continue;

                if (pickedDurationTotalSeconds + effectiveDurationSeconds > totalDurationLimitSeconds)
                    continue;
            }

            picked.Add(f);

            if (isMaxTotalDurationMode)
            {
                pickedDurationTotalSeconds += Math.Max(0, effectiveDurationSeconds);
                if (pickedDurationTotalSeconds >= totalDurationLimitSeconds)
                    break;
            }
        }

        Logger.Info("DynamicExpand", $"Picked {picked.Count} track(s) (mode={mode}, sort={sort}):");
        foreach (var p in picked)
            Logger.Info("DynamicExpand", $"  [{(trackAlbumHint.ContainsKey(p) ? "M3U" : "DIRECT")}] {Path.GetFileName(p)}");

        var tracks = picked.Select(f =>
        {
            var hint = globalTrackAlbumHint.TryGetValue(f, out var gh)
                ? gh
                : (trackAlbumHint.TryGetValue(f, out var h) ? h : null);
            var hintedYear = trackYearHint.TryGetValue(f, out var hy) ? hy : (int?)null;
            var cached = indexLookup.TryGetValue(f, out var cm) ? cm : new MusicFile(Path.GetFileNameWithoutExtension(f), f);
            return (object)BuildMusicFileObj(cached, hint, hintedYear);
        }).ToArray();

        // Write lastExpanded timestamp and lastCount back to the .rpDynamic file (best-effort)
        try
        {
            using var doc2 = JsonDocument.Parse(settingsJson);
            var dict = doc2.RootElement.EnumerateObject()
                .Where(prop => prop.Name != "lastExpanded" && prop.Name != "lastCount")
                .ToDictionary(prop => prop.Name, prop => (object?)prop.Value.Clone());
            dict["lastExpanded"] = DateTime.UtcNow.ToString("o");
            dict["lastCount"] = tracks.Length;
            File.WriteAllText(filePath, JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = true }),
                new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
        catch { /* best-effort */ }

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { name = displayName, tracks, total = tracks.Length }));
    }

}
