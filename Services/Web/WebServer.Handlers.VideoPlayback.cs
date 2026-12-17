using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.Json;
using System.Collections.Concurrent;
using System.Threading;

namespace RemotePlay;

// Video library and playback handlers: search, browse, play, queue, history, favorites, durations, peers.

internal sealed partial class WebServer
{
    private readonly ConcurrentDictionary<string, byte> _videoDurationProbesPending = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _videoDurationProbeSlots = new(4, 4);

    private void HandleSearch(HttpListenerContext ctx)
    {
        var query = (ctx.Request.QueryString["q"] ?? string.Empty).Trim();
        string? searchDirectoryPrefix = null;
        var directoryParam = ctx.Request.QueryString["dir"];
        if (!string.IsNullOrWhiteSpace(directoryParam))
        {
            bool isUnderLibraryRoot;
            try
            {
                var searchDirectory = WebPathHelpers.DecodePath(directoryParam);
                isUnderLibraryRoot = WebPathHelpers.IsUnderRoot(searchDirectory, _config.ResolvedMoviesPath);
                searchDirectoryPrefix = Path.GetFullPath(searchDirectory);
                if (!Path.EndsInDirectorySeparator(searchDirectoryPrefix))
                    searchDirectoryPrefix += Path.DirectorySeparatorChar;
            }
            catch (Exception ex) when (
                ex is FormatException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                TrySendResponse(ctx, 400, "text/plain", "Invalid search directory");
                return;
            }

            if (!isUnderLibraryRoot)
            {
                TrySendResponse(ctx, 403, "text/plain", "Forbidden");
                return;
            }
        }

        if (_lastIndexRefreshUtc is null)
            StartLibraryIndexRefresh(force: false);

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var history = GetHistoryForIp(GetClientIp(ctx));
        var resumeMap = GetMergedProgressMap(history);
        var watchedSet = GetMergedWatchedSet(history);
        var naturalComparer = _naturalComparer;

        var offset = ReadNonNegativeInt(ctx.Request.QueryString["offset"]);
        var limit = _config.EnableLibraryPaging
            ? ReadPositiveInt(ctx.Request.QueryString["limit"], _config.EffectiveLibraryPageSize, 1000)
            : int.MaxValue;

        var searchRootPrefix = searchDirectoryPrefix;
        var searchFiles = searchRootPrefix is null
            ? _libraryIndex
            : _libraryIndex
                .Where(f => f.FilePath.StartsWith(searchRootPrefix, StringComparison.OrdinalIgnoreCase)
                    || (!f.IsFolderLink
                        && f.LinkSourcePath is not null
                        && f.LinkSourcePath.StartsWith(searchRootPrefix, StringComparison.OrdinalIgnoreCase)))
                .ToArray();

        var matchingFiles = terms.Length == 0
            ? []
            : searchFiles
                .Where(f => terms.All(t => f.SearchText.Contains(t, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Name)
                .ToArray();

        var files = matchingFiles
            .Skip(offset)
            .Take(limit)
            .Select(f => BuildCardFile(f.Name, f.FilePath, resumeMap, f.FolderName, IsFavorite(f.FilePath), f.IsLink, f.LinkSourcePath, watchedSet, knownSizeBytes: f.SizeBytes))
            .ToArray<object>();

        // Find unique folders that match the search terms
        var folders = terms.Length == 0
            ? Array.Empty<object>()
            : searchFiles
                .Where(f => terms.All(t => f.FolderName.Contains(t, StringComparison.OrdinalIgnoreCase)))
                .GroupBy(f => f.FolderName, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, naturalComparer)
                .Select(g => new
                {
                    name = g.Key,
                    folder = g.Key,
                    dir = WebPathHelpers.EncodePath(Path.GetDirectoryName(g.First().FilePath) ?? string.Empty)
                })
                .ToArray<object>();

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
        {
            folders,
            files,
            total = folders.Length + files.Length,
            totalFiles = matchingFiles.Length,
            offset,
            limit,
            hasMoreFiles = offset + files.Length < matchingFiles.Length,
            indexedFiles = _libraryIndex.Length,
            indexing = _isIndexing,
            lastRefreshUtc = _lastIndexRefreshUtc
        }));
    }

    private void HandleLiveTvDiagnostics(HttpListenerContext ctx)
    {
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(GetLiveTvCatalogDiagnosticsSnapshot()));
    }

    private void HandleRecent(HttpListenerContext ctx)
    {
        var linkedPaths = _libraryIndex
            .Where(file => file.IsLink && !string.IsNullOrWhiteSpace(file.LinkSourcePath))
            .GroupBy(file => file.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First().LinkSourcePath!, StringComparer.OrdinalIgnoreCase);

        var files = GetHistoryForIp(GetClientIp(ctx)).GetRecent(_config.PlaybackHistoryLimit)
            .Where(item => IsUnderConfiguredMovieRoot(item.FilePath) || linkedPaths.ContainsKey(item.FilePath))
            .Select(item =>
            {
                linkedPaths.TryGetValue(item.FilePath, out var linkPath);
                return new
                {
                    name = Path.GetFileNameWithoutExtension(item.FilePath),
                    displayName = CleanDisplayTitle(Path.GetFileNameWithoutExtension(item.FilePath)),
                    path = WebPathHelpers.EncodePath(item.FilePath),
                    linkPath = linkPath is null ? null : WebPathHelpers.EncodePath(linkPath),
                    favorite = IsFavorite(item.FilePath),
                    position = Math.Round(item.PositionSeconds, 1),
                    duration = Math.Round(item.DurationSeconds, 1),
                    progress = item.DurationSeconds > 0 ? Math.Round(item.PositionSeconds / item.DurationSeconds, 3) : 0,
                    resume = FormatTime(item.PositionSeconds),
                    folder = Path.GetFileName(Path.GetDirectoryName(item.FilePath)) ?? string.Empty
                };
            })
            .ToArray();

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { files }));
    }

    private void HandleMusicRecent(HttpListenerContext ctx)
    {
        var root = _config.ResolvedMusicPath;
        if (string.IsNullOrWhiteSpace(root))
        {
            TrySendResponse(ctx, 200, "application/json", "{\"files\":[]}");
            return;
        }

        var musicExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { ".mp3", ".flac", ".aac", ".m4a", ".ogg", ".wma", ".wav", ".opus", ".ape", ".alac" };

        var indexLookup = _musicIndex.ToDictionary(f => f.FullPath, StringComparer.OrdinalIgnoreCase);

        var files = GetHistoryForIp(GetClientIp(ctx)).GetRecent(_config.PlaybackHistoryLimit + 14)
            .Where(item => WebPathHelpers.IsUnderRoot(item.FilePath, root)
                        && (musicExts.Contains(Path.GetExtension(item.FilePath))
                            || string.Equals(Path.GetExtension(item.FilePath), ".m3u", StringComparison.OrdinalIgnoreCase)))
            .Take(7)
            .Select(item =>
            {
                var ext = Path.GetExtension(item.FilePath);
                if (string.Equals(ext, ".m3u", StringComparison.OrdinalIgnoreCase))
                    return BuildPlaylistRecentObj(item.FilePath);
                if (!indexLookup.TryGetValue(item.FilePath, out var musicFile))
                    musicFile = new MusicFile(Path.GetFileName(item.FilePath), item.FilePath);
                return BuildMusicRecentObj(musicFile, item.PositionSeconds, item.DurationSeconds);
            })
            .ToArray();

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { files }));
    }

    private static object BuildMusicRecentObj(MusicFile f, double positionSeconds, double durationSeconds)
    {
        var dir     = Path.GetDirectoryName(f.FullPath) ?? string.Empty;
        var ext     = Path.GetExtension(f.FullPath).TrimStart('.').ToLowerInvariant();
        string album    = Path.GetFileName(dir);
        string artist   = Path.GetFileName(Path.GetDirectoryName(dir)) ?? string.Empty;
        string tagTitle = string.Empty;
        int?   durationSec = durationSeconds > 0 ? (int)Math.Round(durationSeconds) : null;
        string genre    = string.Empty;
        int?   year     = null;
        bool   hasCover = false;

        try
        {
            using var tfile = TagLib.File.Create(f.FullPath);
            var tag = tfile.Tag;
            if (!string.IsNullOrWhiteSpace(tag.Title))  tagTitle = tag.Title;
            if (!string.IsNullOrWhiteSpace(tag.Album))  album    = tag.Album;
            var performers = tag.AlbumArtists.Length > 0 ? tag.AlbumArtists : tag.Performers;
            if (performers.Length > 0 && !string.IsNullOrWhiteSpace(performers[0]))
                artist = performers[0];
            if (tag.Year > 0)   year = (int)tag.Year;
            if (tag.Genres.Length > 0 && !string.IsNullOrWhiteSpace(tag.Genres[0]))
                genre = tag.Genres[0];
            hasCover = tfile.Tag.Pictures.Length > 0 || FolderHasCoverImage(dir);
            durationSec = (int)Math.Round(tfile.Properties.Duration.TotalSeconds);
        }
        catch { /* fall back to path-based values */ }

        return new
        {
            name        = f.Name,
            tagTitle,
            path        = WebPathHelpers.EncodePath(f.FullPath),
            folder      = Path.GetFileName(dir),
            ext,
            album,
            artist,
            genre,
            year,
            durationSec,
            hasCover,
            position    = Math.Round(positionSeconds, 1),
            duration    = Math.Round(durationSeconds, 1),
            progress    = durationSeconds > 0 ? Math.Round(positionSeconds / durationSeconds, 3) : 0
        };
    }

    private static object BuildPlaylistRecentObj(string filePath)
    {
        var name = Path.GetFileNameWithoutExtension(filePath);
        var dir  = Path.GetDirectoryName(filePath) ?? string.Empty;
        string artist = string.Empty;
        try
        {
            var lines = File.ReadLines(filePath)
                .Where(l => !string.IsNullOrWhiteSpace(l) && !l.TrimStart().StartsWith('#'))
                .Take(1).ToList();
            if (lines.Count > 0)
            {
                var entry = lines[0].Trim();
                var firstPath = Path.IsPathRooted(entry)
                    ? entry
                    : Path.GetFullPath(Path.Combine(dir, entry));
                if (File.Exists(firstPath))
                {
                    using var tagFile = TagLib.File.Create(firstPath);
                    var performers = tagFile.Tag.AlbumArtists.Length > 0
                        ? tagFile.Tag.AlbumArtists
                        : tagFile.Tag.Performers;
                    artist = performers.Length > 0 ? performers[0] : string.Empty;
                }
            }
        }
        catch { /* leave artist empty */ }

        return new
        {
            name,
            tagTitle    = name,
            path        = WebPathHelpers.EncodePath(filePath),
            folder      = Path.GetFileName(Path.GetDirectoryName(filePath)) ?? string.Empty,
            ext         = "m3u",
            album       = name,
            artist,
            genre       = string.Empty,
            year        = (int?)null,
            durationSec = (int?)null,
            hasCover    = false,
            position    = 0.0,
            duration    = 0.0,
            progress    = 0.0,
            isPlaylist  = true
        };
    }

    private void HandleFavorites(HttpListenerContext ctx)
    {
        var root = _config.ResolvedMoviesPath;
        var history = GetHistoryForIp(GetClientIp(ctx));
        var resumeMap = GetMergedProgressMap(history);
        var watchedSet = GetMergedWatchedSet(history);
        var files = GetFavoritePaths()
            .Where(path => WebPathHelpers.IsUnderRoot(path, root) && File.Exists(path))
            .OrderBy(path => Path.GetFileNameWithoutExtension(path), _naturalComparer)
            .Select(path => BuildCardFile(Path.GetFileNameWithoutExtension(path), path, resumeMap, Path.GetFileName(Path.GetDirectoryName(path)) ?? string.Empty, isFavorite: true, watchedSet: watchedSet))
            .ToArray();

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { files }));
    }

    private void HandleFavorite(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!WebPathHelpers.IsUnderRoot(filePath, _config.ResolvedMoviesPath) || !File.Exists(filePath))
        {
            TrySendResponse(ctx, 403, "text/plain", "Forbidden");
            return;
        }

        var favorite = bool.TryParse(ctx.Request.QueryString["value"], out var parsed)
            ? parsed
            : !IsFavorite(filePath);
        SetFavorite(filePath, favorite);
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true, favorite }));
    }

    private void HandleHistoryWatchedSet(HttpListenerContext ctx)
    {
        if (!TryGetAuthorizedVideoHistoryPath(ctx, out var filePath))
            return;

        var watchedParam = ctx.Request.QueryString["watched"] ?? "true";
        var watched = !string.Equals(watchedParam, "false", StringComparison.OrdinalIgnoreCase);
        GetHistoryForIp(GetClientIp(ctx)).MarkWatched(filePath, watched);
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleRecentClear(HttpListenerContext ctx)
    {
        GetHistoryForIp(GetClientIp(ctx)).ClearAll();
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleMusicRecentClear(HttpListenerContext ctx)
    {
        var root = _config.ResolvedMusicPath;
        if (!string.IsNullOrWhiteSpace(root))
        {
            var musicExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                { ".mp3", ".flac", ".aac", ".m4a", ".ogg", ".wma", ".wav", ".opus", ".ape", ".alac", ".m3u" };
            var history = GetHistoryForIp(GetClientIp(ctx));
            var toClear = history.GetRecent(int.MaxValue)
                .Where(item => WebPathHelpers.IsUnderRoot(item.FilePath, root)
                            && musicExts.Contains(Path.GetExtension(item.FilePath)))
                .Select(item => item.FilePath)
                .ToArray();
            foreach (var path in toClear)
                history.Clear(path);
        }
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleHistoryClear(HttpListenerContext ctx)
    {
        if (!TryGetAuthorizedVideoHistoryPath(ctx, out var filePath))
            return;

        GetHistoryForIp(GetClientIp(ctx)).Clear(filePath);
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleLocalVideoProgress(HttpListenerContext ctx)
    {
        if (!ctx.Request.HttpMethod.Equals("POST", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Headers["Allow"] = "POST";
            TrySendResponse(ctx, 405, "text/plain", "Method Not Allowed");
            return;
        }

        if (!TryGetAuthorizedVideoHistoryPath(ctx, out var filePath))
            return;

        if (!_videoExtensions.Contains(Path.GetExtension(filePath)))
        {
            TrySendResponse(ctx, 415, "text/plain", "Unsupported media type");
            return;
        }

        if (!File.Exists(filePath))
        {
            TrySendResponse(ctx, 404, "text/plain", "Video file not found");
            return;
        }

        var positionText = ctx.Request.QueryString["pos"];
        var durationText = ctx.Request.QueryString["duration"];
        if (!double.TryParse(positionText, NumberStyles.Float, CultureInfo.InvariantCulture, out var position)
            || !double.TryParse(durationText, NumberStyles.Float, CultureInfo.InvariantCulture, out var duration)
            || !double.IsFinite(position)
            || !double.IsFinite(duration)
            || position < 0
            || duration < 0
            || duration >= TimeSpan.MaxValue.TotalSeconds
            || (duration == 0 && position != 0)
            || (duration > 0 && position > duration))
        {
            TrySendResponse(ctx, 400, "text/plain", "Invalid playback position or duration");
            return;
        }

        var completedText = ctx.Request.QueryString["completed"];
        if (!string.IsNullOrWhiteSpace(completedText)
            && !bool.TryParse(completedText, out _))
        {
            TrySendResponse(ctx, 400, "text/plain", "Invalid completion flag");
            return;
        }

        var completed = bool.TryParse(completedText, out var parsedCompleted) && parsedCompleted;
        var completionToleranceSeconds = Math.Min(30, Math.Max(1, duration * 0.05));
        if (completed && (duration <= 0 || position < duration - completionToleranceSeconds))
        {
            TrySendResponse(ctx, 400, "text/plain", "Completed position must be near the end");
            return;
        }

        var history = GetHistoryForIp(GetClientIp(ctx));
        if (position >= 10 && duration > 0)
        {
            history.SavePosition(
                filePath,
                TimeSpan.FromSeconds(position),
                TimeSpan.FromSeconds(duration),
                _config.PlaybackHistoryLimit);
        }
        else
        {
            history.RecordPlayed(filePath);
            history.Trim(_config.PlaybackHistoryLimit);
        }

        if (completed)
            history.MarkWatched(filePath, watched: true);

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true }));
    }

    private bool TryGetAuthorizedVideoHistoryPath(HttpListenerContext ctx, out string filePath)
    {
        filePath = string.Empty;
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath) || encodedPath.Length > MaxEncodedVideoPathLength)
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing or invalid path");
            return false;
        }

        string? linkPath = null;
        var encodedLinkPath = ctx.Request.QueryString["linkPath"];
        if (!string.IsNullOrWhiteSpace(encodedLinkPath))
        {
            if (encodedLinkPath.Length > MaxEncodedVideoPathLength)
            {
                TrySendResponse(ctx, 400, "text/plain", "Invalid link path");
                return false;
            }

            try
            {
                linkPath = WebPathHelpers.DecodePath(encodedLinkPath);
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException or PathTooLongException)
            {
                TrySendResponse(ctx, 400, "text/plain", "Invalid link path");
                return false;
            }
        }

        try
        {
            filePath = WebPathHelpers.DecodePath(encodedPath);
            if (string.IsNullOrWhiteSpace(filePath))
            {
                TrySendResponse(ctx, 400, "text/plain", "Invalid path");
                return false;
            }

            if (!IsAuthorizedVideoStreamPath(filePath, linkPath))
            {
                TrySendResponse(ctx, 403, "text/plain", "Forbidden");
                return false;
            }
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or NotSupportedException or PathTooLongException)
        {
            TrySendResponse(ctx, 400, "text/plain", "Invalid path");
            return false;
        }

        return true;
    }

    /// <summary>Deletes a <c>.rplink</c> file.
    /// path of the <c>.rplink</c> file itself (returned as <c>linkPath</c> from browse/search).</summary>
    private void HandleDeleteLink(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        var rplinkPath = WebPathHelpers.DecodePath(encodedPath);
        if (!RplinkHelper.IsRplinkFile(rplinkPath)
            || !WebPathHelpers.IsUnderRoot(rplinkPath, _config.ResolvedMoviesPath))
        {
            TrySendResponse(ctx, 403, "text/plain", "Forbidden");
            return;
        }

        try
        {
            File.Delete(rplinkPath);
            StartLibraryIndexRefresh(force: true);
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { ok = true }));
        }
        catch (Exception ex)
        {
            Logger.Error("HandleDeleteLink", "Failed to delete .rplink file", ex);
            TrySendResponse(ctx, 500, "text/plain", "Failed to delete link: " + ex.Message);
        }
    }

    private void HandleBrowse(HttpListenerContext ctx)
    {
        var browseStopwatch = Stopwatch.StartNew();
        var browseId = Guid.NewGuid().ToString("N")[..8];
        var root = _config.ResolvedMoviesPath;
        var dirParam = ctx.Request.QueryString["dir"];

        string targetDir;
        if (string.IsNullOrWhiteSpace(dirParam))
        {
            targetDir = root;
        }
        else
        {
            targetDir = WebPathHelpers.DecodePath(dirParam);
            // Security: ensure path stays within the configured root
            if (!WebPathHelpers.IsUnderRoot(targetDir, root))
            {
                TrySendResponse(ctx, 403, "text/plain", "Forbidden");
                return;
            }
        }

        var relativeDir = Path.GetRelativePath(root, targetDir);
        var appVersion = typeof(WebServer).Assembly.GetName().Version?.ToString() ?? "unknown";
        Logger.Info("VideoBrowse", $"[{browseId}] Browse started: appVersion={appVersion}, dir='{relativeDir}'.");
        var offset = ReadNonNegativeInt(ctx.Request.QueryString["offset"]);
        var limit = _config.EnableLibraryPaging
            ? ReadPositiveInt(ctx.Request.QueryString["limit"], _config.EffectiveLibraryPageSize, 1000)
            : int.MaxValue;
        if (_browseCatalog.Value.TryReadDirectory(targetDir, offset, limit, out var cachedBrowse)
            && cachedBrowse is not null)
        {
            SendBrowseCatalogResponse(ctx, browseId, root, targetDir, relativeDir, offset, limit, cachedBrowse);
            return;
        }

        var directoryCheckStopwatch = Stopwatch.StartNew();
        var targetDirectoryExists = Directory.Exists(targetDir);
        directoryCheckStopwatch.Stop();
        if (!targetDirectoryExists)
        {
            Logger.Info(
                "VideoBrowse",
                $"[{browseId}] Directory missing: dir='{relativeDir}', directoryCheckMs={directoryCheckStopwatch.ElapsedMilliseconds}.");
            try { Directory.CreateDirectory(targetDir); } catch { }
            // When browsing root and the primary path doesn't exist, check whether any
            // configured movie root is valid so the client can show the right empty state.
            bool allPathsInvalid = string.IsNullOrWhiteSpace(dirParam) &&
                !_config.AllResolvedMoviesPaths.Any(Directory.Exists);
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { folders = Array.Empty<object>(), files = Array.Empty<object>(), current = targetDir, isRoot = true, breadcrumbs = Array.Empty<object>(), allPathsInvalid }));
            return;
        }

        var naturalComparer = _naturalComparer;

        // Regular sub-folders
        var isLibraryRoot = string.Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDir)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)),
            StringComparison.OrdinalIgnoreCase);
        Logger.Info("VideoBrowse", $"[{browseId}] Enumerating subfolders: dir='{relativeDir}'.");
        var folderEnumerationStopwatch = Stopwatch.StartNew();
        var regularFolders = Directory.EnumerateDirectories(targetDir)
            .Where(d =>
            {
                var folderName = Path.GetFileName(d);
                var isMasterLibrary = isLibraryRoot
                    && (string.Equals(folderName, "@Master.Series", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(folderName, "@Master.Movies", StringComparison.OrdinalIgnoreCase));
                return !_hiddenFolderNames.Contains(folderName)
                    && (!folderName.StartsWith('@') || isMasterLibrary);
            })
            .Select(d => (name: Path.GetFileName(d), dir: WebPathHelpers.EncodePath(d), isLink: false, virtualPath: string.Empty))
            .ToArray();
        folderEnumerationStopwatch.Stop();
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] Subfolders enumerated: count={regularFolders.Length}, elapsedMs={folderEnumerationStopwatch.ElapsedMilliseconds}.");

        Logger.Info("VideoBrowse", $"[{browseId}] Enumerating files: dir='{relativeDir}'.");
        var fileEnumerationStopwatch = Stopwatch.StartNew();
        var directoryFiles = new DirectoryInfo(targetDir).EnumerateFiles().ToArray();
        fileEnumerationStopwatch.Stop();
        var rplinkCount = directoryFiles.Count(file => RplinkHelper.IsRplinkFile(file.FullName));
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] Files enumerated: count={directoryFiles.Length}, rplinks={rplinkCount}, elapsedMs={fileEnumerationStopwatch.ElapsedMilliseconds}.");

        var browseCandidates = new List<(string name, FileInfo fileInfo, bool isLink)>();
        foreach (var file in directoryFiles)
        {
            if (WebPathHelpers.IsVideoFile(file.FullName, _videoExtensions))
            {
                browseCandidates.Add((Path.GetFileNameWithoutExtension(file.Name), file, false));
            }
            else if (RplinkHelper.IsRplinkFile(file.FullName))
            {
                browseCandidates.Add((Path.GetFileNameWithoutExtension(file.Name), file, true));
            }
        }

        var candidateSortStopwatch = Stopwatch.StartNew();
        var orderedCandidates = browseCandidates
            .OrderBy(candidate => candidate.name, naturalComparer)
            .ToArray();
        candidateSortStopwatch.Stop();
        var useLazyMovieLinkPaging =
            rplinkCount > limit
            && string.Equals(Path.GetFileName(targetDir), "Movies", StringComparison.OrdinalIgnoreCase)
            && browseCandidates
                .Where(candidate => candidate.isLink)
                .All(candidate => RplinkHelper.GetDecadeFolderName(candidate.name) is not null);
        var candidateStart = useLazyMovieLinkPaging
            ? Math.Min(offset, orderedCandidates.Length)
            : 0;
        var candidatesToResolve = useLazyMovieLinkPaging
            ? orderedCandidates.Skip(candidateStart).Take(limit).ToArray()
            : orderedCandidates;
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] Resolution page selected: lazyMovieLinkPaging={useLazyMovieLinkPaging}, "
                + $"candidates={orderedCandidates.Length}, offset={candidateStart}, "
                + $"pageCandidates={candidatesToResolve.Length}, limit={limit}, "
                + $"candidateSortMs={candidateSortStopwatch.ElapsedMilliseconds}.");

        var folderLinkFolders = new List<(string name, string dir, bool isLink, string virtualPath)>();
        var matchingFiles = new List<(string name, string filePath, bool isLink, string? linkSourcePath, FileInfo fileInfo)>();
        var targetLookupCache = _libraryTargetLookupCache;
        var fileProcessingStopwatch = Stopwatch.StartNew();
        var resolvedRplinkCount = 0;
        var unresolvedRplinkStatuses = new Dictionary<RplinkHelper.RplinkTargetStatus, int>();
        var rplinkResolutionMs = 0L;
        var slowestRplinkMs = 0L;
        var slowestRplinkName = "-";
        var processedRplinkCount = 0;
        foreach (var candidate in candidatesToResolve)
        {
            var file = candidate.fileInfo;
            var filePath = file.FullName;
            if (!candidate.isLink)
            {
                matchingFiles.Add((
                    candidate.name,
                    filePath,
                    false,
                    null,
                    file));
                continue;
            }

            processedRplinkCount++;
            var logLinkProgress = useLazyMovieLinkPaging
                ? processedRplinkCount <= 5 || processedRplinkCount % 10 == 0
                : rplinkCount <= 20
                || processedRplinkCount == 1
                || processedRplinkCount % 50 == 0;
            if (logLinkProgress)
            {
                Logger.Info(
                    "VideoBrowse",
                    $"[{browseId}] Resolving .rplink {processedRplinkCount} on page "
                        + $"(totalRplinks={rplinkCount}, pageOffset={candidateStart}): '{file.Name}'.");
            }

            var linkStopwatch = Stopwatch.StartNew();
            var inspection = RplinkHelper.InspectTarget(filePath, targetLookupCache, root);
            linkStopwatch.Stop();
            var linkElapsedMs = linkStopwatch.ElapsedMilliseconds;
            rplinkResolutionMs += linkElapsedMs;
            if (linkElapsedMs > slowestRplinkMs)
            {
                slowestRplinkMs = linkElapsedMs;
                slowestRplinkName = file.Name;
            }

            if (inspection.Status != RplinkHelper.RplinkTargetStatus.Resolved
                || inspection.ResolvedTarget is not { } target)
            {
                unresolvedRplinkStatuses.TryGetValue(inspection.Status, out var statusCount);
                unresolvedRplinkStatuses[inspection.Status] = statusCount + 1;
                if (logLinkProgress || linkElapsedMs >= 250)
                {
                    Logger.Info(
                        "VideoBrowse",
                        $"[{browseId}] .rplink inspected: '{file.Name}', status={inspection.Status}, elapsedMs={linkElapsedMs}.");
                }
                continue;
            }

            resolvedRplinkCount++;
            if (logLinkProgress || linkElapsedMs >= 250)
            {
                Logger.Info(
                    "VideoBrowse",
                    $"[{browseId}] .rplink inspected: '{file.Name}', status=Resolved, elapsedMs={linkElapsedMs}.");
            }

            var linkName = candidate.name;
            if (Directory.Exists(target))
            {
                folderLinkFolders.Add((
                    linkName,
                    WebPathHelpers.EncodePath(target),
                    true,
                    Path.Combine(targetDir, linkName)));
                continue;
            }

            matchingFiles.Add((
                linkName,
                target,
                true,
                filePath,
                new FileInfo(target)));
        }
        fileProcessingStopwatch.Stop();
        var unresolvedStatusSummary = unresolvedRplinkStatuses.Count == 0
            ? "none"
            : string.Join(",", unresolvedRplinkStatuses.Select(status => $"{status.Key}:{status.Value}"));
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] File/link processing complete: lazyMovieLinkPaging={useLazyMovieLinkPaging}, "
                + $"processedRplinks={processedRplinkCount}/{rplinkCount}, resolvedRplinks={resolvedRplinkCount}, "
                + $"unresolvedStatuses=[{unresolvedStatusSummary}], linkResolutionMs={rplinkResolutionMs}, "
                + $"slowestRplink='{slowestRplinkName}'/{slowestRplinkMs}ms, "
                + $"elapsedMs={fileProcessingStopwatch.ElapsedMilliseconds}.");

        var sortStopwatch = Stopwatch.StartNew();
        var folders = regularFolders.Concat(folderLinkFolders)
            .OrderBy(f => f.name, naturalComparer)
            .Select(f => new { f.name, f.dir, f.isLink, f.virtualPath })
            .ToArray();

        var historyStopwatch = Stopwatch.StartNew();
        var history = GetHistoryForIp(GetClientIp(ctx));
        var resumeMap = GetMergedProgressMap(history);
        var watchedSet = GetMergedWatchedSet(history);
        historyStopwatch.Stop();

        var orderedFiles = matchingFiles
            .OrderBy(f => f.name, naturalComparer)
            .ToArray();
        sortStopwatch.Stop();

        var cardBuildStopwatch = Stopwatch.StartNew();
        var filesForPage = useLazyMovieLinkPaging
            ? orderedFiles
            : orderedFiles.Skip(offset).Take(limit).ToArray();
        var files = filesForPage
            .Select(f => BuildCardFile(
                f.name,
                f.filePath,
                resumeMap,
                isFavorite: IsFavorite(f.filePath),
                isLink: f.isLink,
                linkSourcePath: f.linkSourcePath,
                watchedSet: watchedSet,
                knownSizeBytes: TryGetFileSize(f.fileInfo)))
            .ToArray();
        cardBuildStopwatch.Stop();
        var nextOffset = useLazyMovieLinkPaging
            ? candidateStart + candidatesToResolve.Length
            : offset + files.Length;
        var totalFiles = useLazyMovieLinkPaging ? orderedCandidates.Length : orderedFiles.Length;
        var hasMoreFiles = useLazyMovieLinkPaging
            ? nextOffset < orderedCandidates.Length
            : offset + files.Length < orderedFiles.Length;

        // Parent dir (null if we're already at root)
        string? parentEncoded = null;
        var parent = Path.GetDirectoryName(targetDir);
        if (parent is not null && WebPathHelpers.IsUnderRoot(parent, root))
            parentEncoded = WebPathHelpers.EncodePath(parent);

        var serializationStopwatch = Stopwatch.StartNew();
        var result = JsonSerializer.Serialize(new
        {
            folders,
            files,
            current = Path.GetFileName(targetDir),
            currentFull = targetDir,
            parent = parentEncoded,
            breadcrumbs = BuildBreadcrumbs(root, targetDir),
            isRoot = string.Equals(targetDir, root, StringComparison.OrdinalIgnoreCase),
            totalFiles,
            totalFilesIsEstimate = useLazyMovieLinkPaging,
            offset,
            limit,
            nextOffset,
            hasMoreFiles
        });
        serializationStopwatch.Stop();

        var responseStopwatch = Stopwatch.StartNew();
        TrySendResponse(ctx, 200, "application/json", result);
        responseStopwatch.Stop();
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] Browse completed: dir='{relativeDir}', folders={folders.Length}, "
                + $"candidateFiles={orderedCandidates.Length}, resolvedFiles={orderedFiles.Length}, "
                + $"pageFiles={files.Length}, totalFiles={totalFiles}, totalFilesIsEstimate={useLazyMovieLinkPaging}, "
                + $"rplinks={rplinkCount}, "
                + $"directoryCheckMs={directoryCheckStopwatch.ElapsedMilliseconds}, "
                + $"folderEnumerationMs={folderEnumerationStopwatch.ElapsedMilliseconds}, "
                + $"fileEnumerationMs={fileEnumerationStopwatch.ElapsedMilliseconds}, "
                + $"historyMs={historyStopwatch.ElapsedMilliseconds}, sortMs={sortStopwatch.ElapsedMilliseconds}, "
                + $"cardBuildMs={cardBuildStopwatch.ElapsedMilliseconds}, "
                + $"serializationMs={serializationStopwatch.ElapsedMilliseconds}, "
                + $"responseMs={responseStopwatch.ElapsedMilliseconds}, "
                + $"responseBytes={System.Text.Encoding.UTF8.GetByteCount(result)}, totalMs={browseStopwatch.ElapsedMilliseconds}.");
    }

    private void SendBrowseCatalogResponse(
        HttpListenerContext ctx,
        string browseId,
        string root,
        string targetDir,
        string relativeDir,
        int offset,
        int limit,
        BrowseCatalogSnapshot snapshot)
    {
        var history = GetHistoryForIp(GetClientIp(ctx));
        var resumeMap = GetMergedProgressMap(history);
        var watchedSet = GetMergedWatchedSet(history);
        var folders = snapshot.Folders
            .Select(folder => new
            {
                name = folder.Name,
                dir = WebPathHelpers.EncodePath(folder.Path),
                isLink = folder.IsLink,
                virtualPath = folder.VirtualPath,
            })
            .ToArray();
        var files = snapshot.Files
            .Select(file => BuildCardFile(
                file.Name,
                file.Path,
                resumeMap,
                isFavorite: IsFavorite(file.Path),
                isLink: file.IsLink,
                linkSourcePath: file.LinkSourcePath,
                watchedSet: watchedSet,
                knownSizeBytes: file.SizeBytes))
            .ToArray();
        var nextOffset = offset + files.Length;
        var hasMoreFiles = nextOffset < snapshot.TotalFiles;
        var parent = Path.GetDirectoryName(targetDir);
        var parentEncoded = parent is not null && WebPathHelpers.IsUnderRoot(parent, root)
            ? WebPathHelpers.EncodePath(parent)
            : null;

        var result = JsonSerializer.Serialize(new
        {
            folders,
            files,
            current = Path.GetFileName(targetDir),
            currentFull = targetDir,
            parent = parentEncoded,
            breadcrumbs = BuildBreadcrumbs(root, targetDir),
            isRoot = string.Equals(targetDir, root, StringComparison.OrdinalIgnoreCase),
            totalFiles = snapshot.TotalFiles,
            totalFilesIsEstimate = false,
            offset,
            limit,
            nextOffset,
            hasMoreFiles,
        });
        TrySendResponse(ctx, 200, "application/json", result);
        Logger.Info(
            "VideoBrowse",
            $"[{browseId}] Browse completed from local catalog: dir='{relativeDir}', "
                + $"folders={folders.Length}, pageFiles={files.Length}, totalFiles={snapshot.TotalFiles}, "
                + $"offset={offset}, limit={limit}, hasMoreFiles={hasMoreFiles}, "
                + $"responseBytes={System.Text.Encoding.UTF8.GetByteCount(result)}.");
    }

    private static int ReadNonNegativeInt(string? value) => MediaControlValueParser.ReadNonNegativeInt(value);

    private static int ReadPositiveInt(string? value, int defaultValue, int maxValue) => MediaControlValueParser.ReadPositiveInt(value, defaultValue, maxValue);

    private void StopAllServerPlayers(bool stopVideoPlayer = true, bool invalidatePendingLiveTvRequest = true)
    {
        lock (_liveTvPlaybackRequestGate)
        {
            if (invalidatePendingLiveTvRequest)
            {
                _liveTvPlaybackRequestGeneration++;
                _liveTvPlaybackRequestCancellation?.Cancel();
                _liveTvPlaybackRequestCancellation = null;
            }

            if (stopVideoPlayer)
                _callbacks.Stop();

            _callbacks.StopMusic();
            _callbacks.RadioStop();
        }
    }

    private void HandlePlay(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        var startPositionSeconds = 0d;
        var positionParam = ctx.Request.QueryString["pos"];
        if (!string.IsNullOrWhiteSpace(positionParam)
            && (!MediaControlValueParser.TryParseDouble(positionParam, out startPositionSeconds)
                || !double.IsFinite(startPositionSeconds)
                || startPositionSeconds < 0))
        {
            TrySendResponse(ctx, 400, "text/plain", "Bad start position");
            return;
        }

        if (startPositionSeconds > 0 && _callbacks.PlayAtPosition is null)
        {
            TrySendResponse(ctx, 501, "text/plain", "Position handoff is not supported");
            return;
        }

        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath))
        {
            TrySendResponse(ctx, 404, "text/plain", "File not found");
            return;
        }

        if (!WebPathHelpers.IsVideoFile(filePath, _videoExtensions))
        {
            TrySendResponse(ctx, 400, "text/plain", "Unsupported media type");
            return;
        }

        var clientIp = GetClientIp(ctx);
        RecordVideoProgressForInitiator(_callbacks.GetStatus(), clientIp);
        StopAllServerPlayers(stopVideoPlayer: false);
        if (startPositionSeconds > 0)
            _callbacks.PlayAtPosition!(filePath, startPositionSeconds);
        else
            _callbacks.Play(filePath);
        SetVideoPlayInitiator(clientIp, filePath);
        Logger.Info("Playback", startPositionSeconds > 0
            ? $"Video playback requested: '{Path.GetFileName(filePath)}' on Server at {startPositionSeconds:0.##}s"
            : $"Video playback requested: '{Path.GetFileName(filePath)}' on Server");
        TrySendResponse(ctx, 200, "text/plain", "OK");
        ScheduleSsePush(delayMs: 300);
    }

    private async Task HandleLiveTvCatalogAsync(HttpListenerContext ctx)
    {
        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_listenerCts.Token);
            requestCts.CancelAfter(TimeSpan.FromSeconds(45));
            var (channels, savedAtUtc) = await GetLiveTvCatalogAsync(forceRefresh: false, requestCts.Token).ConfigureAwait(false);
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
            {
                ok = true,
                savedAt = savedAtUtc,
                channels
            }));
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to load Live TV catalog", ex);
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
            {
                ok = false,
                savedAt = DateTimeOffset.UtcNow,
                channels = Array.Empty<LiveTvCatalogEntry>(),
                error = "Unable to load Live TV catalog."
            }));
        }
    }

    private async Task HandleLiveTvReindexAsync(HttpListenerContext ctx)
    {
        try
        {
            using var requestCts = CancellationTokenSource.CreateLinkedTokenSource(_listenerCts.Token);
            requestCts.CancelAfter(TimeSpan.FromSeconds(45));
            var (channels, savedAtUtc) = await GetLiveTvCatalogAsync(forceRefresh: true, requestCts.Token).ConfigureAwait(false);
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
            {
                ok = true,
                savedAt = savedAtUtc,
                channels,
            }));
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to reindex Live TV catalog", ex);
            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
            {
                ok = false,
                savedAt = DateTimeOffset.UtcNow,
                channels = Array.Empty<LiveTvCatalogEntry>(),
                error = "Unable to refresh Live TV catalog."
            }));
        }
    }

    private static string GetLiveTvRequestCorrelationId(HttpListenerContext ctx)
    {
        var candidate = (ctx.Request.Headers["X-RemotePlay-Request-Id"] ?? string.Empty).Trim();
        return candidate.Length is > 0 and <= 64
               && candidate.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_')
            ? candidate
            : Guid.NewGuid().ToString("N");
    }

    private async Task HandleLiveTvPlayAsync(HttpListenerContext ctx)
    {
        var requestId = GetLiveTvRequestCorrelationId(ctx);
        var rawUrl = (ctx.Request.QueryString["url"] ?? string.Empty).Trim();
        var name = (ctx.Request.QueryString["name"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing url");
            return;
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            TrySendResponse(ctx, 400, "text/plain", "Invalid url");
            return;
        }

        if (IsPrivateOrLoopbackHost(uri.Host))
        {
            TrySendResponse(ctx, 400, "text/plain", "Private/local stream targets are not allowed");
            return;
        }

        LiveTvPlaybackRequestCancellation requestCancellation;
        long requestGeneration;
        lock (_liveTvPlaybackRequestGate)
        {
            _liveTvPlaybackRequestCancellation?.Cancel();
            requestCancellation = new LiveTvPlaybackRequestCancellation(_listenerCts.Token);
            _liveTvPlaybackRequestCancellation = requestCancellation;
            requestGeneration = ++_liveTvPlaybackRequestGeneration;
        }

        var probeTimer = System.Diagnostics.Stopwatch.StartNew();
        Logger.Detail("Playback", $"Live TV request {requestId}: probing host '{uri.Host}'.");
        try
        {
            using var probeTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var probeCancellation = CancellationTokenSource.CreateLinkedTokenSource(
                requestCancellation.Token,
                probeTimeout.Token);

            try
            {
                using var response = await _podcastFeedHttpClient.GetAsync(
                        uri,
                        System.Net.Http.HttpCompletionOption.ResponseHeadersRead,
                        probeCancellation.Token,
                        configureRequest: request =>
                        {
                            request.Headers.UserAgent.Clear();
                            request.Headers.UserAgent.ParseAdd("RemotePlay/LiveTV");
                            request.Headers.Accept.ParseAdd(
                                "application/vnd.apple.mpegurl,application/x-mpegURL,application/octet-stream,*/*");
                        })
                    .ConfigureAwait(false);

                probeTimer.Stop();
                var responseHost = response.RequestMessage?.RequestUri?.Host ?? uri.Host;
                var upstreamStatusCode = (int)response.StatusCode;
                if (!response.IsSuccessStatusCode)
                {
                    Logger.Warning(
                        "Playback",
                        $"Live TV request {requestId}: probe returned HTTP {upstreamStatusCode} from '{responseHost}' after {probeTimer.ElapsedMilliseconds}ms.");
                }
                else
                {
                    Logger.Detail(
                        "Playback",
                        $"Live TV request {requestId}: probe succeeded at '{responseHost}' with HTTP {upstreamStatusCode} after {probeTimer.ElapsedMilliseconds}ms.");
                }

                if (upstreamStatusCode is >= 400 and < 500
                    && response.StatusCode is not HttpStatusCode.RequestTimeout and not HttpStatusCode.TooManyRequests)
                {
                    var message = response.StatusCode == HttpStatusCode.Forbidden
                        ? "Forbidden (403) from stream provider"
                        : $"Stream provider returned HTTP {upstreamStatusCode} {response.ReasonPhrase}.";
                    TrySendResponse(ctx, upstreamStatusCode, "text/plain", message);
                    return;
                }
            }
            catch (PodcastDestinationRejectedException)
            {
                probeTimer.Stop();
                Logger.Warning(
                    "Playback",
                    $"Live TV request {requestId}: rejected an unsafe or invalid redirect destination from '{uri.Host}' after {probeTimer.ElapsedMilliseconds}ms.");
                TrySendResponse(ctx, 400, "text/plain", "Stream destination is not allowed");
                return;
            }
            catch (PodcastHostResolutionException)
            {
                probeTimer.Stop();
                Logger.Warning(
                    "Playback",
                    $"Live TV request {requestId}: could not resolve a public stream host for '{uri.Host}' after {probeTimer.ElapsedMilliseconds}ms.");
                TrySendResponse(ctx, 502, "text/plain", "Stream provider host could not be resolved");
                return;
            }
            catch (OperationCanceledException) when (requestCancellation.IsCancellationRequested)
            {
                probeTimer.Stop();
                var serverShutdown = _listenerCts.IsCancellationRequested;
                Logger.Info(
                    "Playback",
                    $"Live TV request {requestId}: probe canceled before player handoff {(serverShutdown ? "during server shutdown" : "after stop or replacement")} after {probeTimer.ElapsedMilliseconds}ms.");
                if (!serverShutdown)
                    TrySendResponse(ctx, 409, "text/plain", "Live TV playback request was canceled");
                return;
            }
            catch (OperationCanceledException)
            {
                probeTimer.Stop();
                Logger.Warning(
                    "Playback",
                    $"Live TV request {requestId}: probe timed out for host '{uri.Host}' after {probeTimer.ElapsedMilliseconds}ms; handing off to VLC.");
            }
            catch (System.Net.Http.HttpRequestException ex)
            {
                probeTimer.Stop();
                var reason = ex.InnerException is System.Net.Sockets.SocketException socketException
                    ? $"socket error {socketException.SocketErrorCode}"
                    : ex.GetType().Name;
                Logger.Warning(
                    "Playback",
                    $"Live TV request {requestId}: probe failed for host '{uri.Host}' after {probeTimer.ElapsedMilliseconds}ms ({reason}); handing off to VLC.");
            }

            var playbackSuperseded = false;
            lock (_liveTvPlaybackRequestGate)
            {
                if (requestGeneration != _liveTvPlaybackRequestGeneration
                    || requestCancellation.IsCancellationRequested)
                {
                    playbackSuperseded = true;
                }
                else
                {
                    StopAllServerPlayers(
                        stopVideoPlayer: false,
                        invalidatePendingLiveTvRequest: false);
                    _callbacks.PlayNamed(uri.ToString(), string.IsNullOrWhiteSpace(name) ? uri.Host : name);
                }
            }

            if (playbackSuperseded)
            {
                Logger.Info("Playback", $"Live TV request {requestId}: superseded before player handoff.");
                if (!_listenerCts.IsCancellationRequested)
                    TrySendResponse(ctx, 409, "text/plain", "Live TV playback request was superseded.");
                return;
            }

            Logger.Info(
                "Playback",
                $"Live TV request {requestId}: player handoff requested for host '{uri.Host}' after {probeTimer.ElapsedMilliseconds}ms.");
            TrySendResponse(ctx, 200, "text/plain", "OK");
            ScheduleSsePush(delayMs: 300);
        }
        finally
        {
            lock (_liveTvPlaybackRequestGate)
            {
                if (ReferenceEquals(_liveTvPlaybackRequestCancellation, requestCancellation))
                    _liveTvPlaybackRequestCancellation = null;
            }
            requestCancellation.Dispose();
        }
    }

    // Sets the browser-local-playing flag so the WPF window can update its idle overlay.
    private void HandleLocalPlayingAsync(HttpListenerContext ctx)
    {
        using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8);
        var body = reader.ReadToEnd().Trim();
        _browserLocalPlaying = body.Equals("true", StringComparison.OrdinalIgnoreCase);
        TrySendResponse(ctx, 200, "text/plain", "ok");
    }

    // Accepts a log message posted from the browser-side JavaScript (e.g. local playback events).
    private void HandleClientLog(HttpListenerContext ctx)
    {
        using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8);
        var body = reader.ReadToEnd().Trim();
        if (!string.IsNullOrWhiteSpace(body))
        {
            // Diagnostic trace prefixes are Detail-level; everything else is Info
            if (body.StartsWith("[LOCAL-", StringComparison.Ordinal) ||
                body.StartsWith("[LIVE-TV-TIMING]", StringComparison.Ordinal) ||
                body.StartsWith("[RADIO-LOCAL]", StringComparison.Ordinal) ||
                body.StartsWith("[RADIO-SERVER]", StringComparison.Ordinal) ||
                body.StartsWith("[PROXY]", StringComparison.Ordinal))
                Logger.Detail("Playback", body);
            else
                Logger.Info("Playback", body);
        }
        TrySendResponse(ctx, 200, "text/plain", "OK");
    }

    private void HandleQueueAdd(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath))
        {
            TrySendResponse(ctx, 404, "text/plain", "File not found");
            return;
        }

        _callbacks.Enqueue(filePath);
        TrySendResponse(ctx, 200, "text/plain", "OK");
        ScheduleSsePush();
    }

    private void HandleQueueRemove(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        _callbacks.RemoveFromQueue(WebPathHelpers.DecodePath(encodedPath));
        TrySendResponse(ctx, 200, "text/plain", "OK");
        ScheduleSsePush();
    }

    private void HandleQueueMove(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        var directionParam = ctx.Request.QueryString["direction"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }

        var direction = string.Equals(directionParam, "up", StringComparison.OrdinalIgnoreCase) ? -1 : 1;
        _callbacks.MoveQueueItem(WebPathHelpers.DecodePath(encodedPath), direction);
        TrySendResponse(ctx, 200, "text/plain", "OK");
        ScheduleSsePush();
    }


    /// <summary>
    /// POST /api/durations â€” accepts a JSON array of Base64-encoded file paths,
    /// returns a JSON object mapping each encoded path to its cached duration in seconds.
    /// Only paths already present in the in-memory cache are returned (never probes disk).
    /// </summary>
    private void HandleDurations(HttpListenerContext ctx)
    {
        using var reader = new System.IO.StreamReader(ctx.Request.InputStream, System.Text.Encoding.UTF8);
        var body = reader.ReadToEnd();
        string[] encodedPaths;
        try
        {
            encodedPaths = JsonSerializer.Deserialize<string[]>(body) ?? [];
        }
        catch
        {
            TrySendResponse(ctx, 400, "text/plain", "Expected JSON array of encoded paths");
            return;
        }

        var result = new Dictionary<string, double>();
        foreach (var encoded in encodedPaths)
        {
            if (string.IsNullOrWhiteSpace(encoded)) continue;
            var filePath = WebPathHelpers.DecodePath(encoded);
            if (_videoDurationCache.TryGetValue(filePath, out var d) && d > 0)
                result[encoded] = d;
        }
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(result));
    }

    private object BuildCardFile(string name, string filePath, IReadOnlyDictionary<string, RecentPlaybackItem> resumeMap, string folder = "", bool isFavorite = false, bool isLink = false, string? linkSourcePath = null, IReadOnlySet<string>? watchedSet = null, long? knownSizeBytes = null)
    {
        resumeMap.TryGetValue(filePath, out var resume);
        var progress = resume is null || resume.DurationSeconds <= 0 ? 0 : Math.Round(resume.PositionSeconds / resume.DurationSeconds, 3);
        var watched = (watchedSet?.Contains(filePath) ?? false) || progress >= 0.95;
        var sizeBytes = knownSizeBytes ?? 0;
        if (knownSizeBytes is null)
        {
            try { sizeBytes = new FileInfo(filePath).Length; } catch { }
        }

        // Prefer duration from resume map (already known from playback).
        // Fall back to the background-populated cache.
        // If neither has a value yet, queue a background probe so future requests will have it.
        double durationSec = 0;
        if (resume is not null && resume.DurationSeconds > 0)
        {
            durationSec = Math.Round(resume.DurationSeconds, 1);
            _videoDurationCache[filePath] = durationSec; // keep cache warm
        }
        else if (_videoDurationCache.TryGetValue(filePath, out var cached) && cached > 0)
        {
            durationSec = cached;
        }
        else
        {
            QueueVideoDurationProbe(filePath);
        }

        return new
        {
            name,
            displayName = CleanDisplayTitle(name),
            path = WebPathHelpers.EncodePath(filePath),
            folder,
            favorite = isFavorite,
            position = resume is null ? 0 : Math.Round(resume.PositionSeconds, 1),
            duration = durationSec,
            progress,
            resume = resume is null ? string.Empty : FormatTime(resume.PositionSeconds),
            watched,
            isLink,
            linkPath = isLink && linkSourcePath is not null ? WebPathHelpers.EncodePath(linkSourcePath) : null,
            ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant(),
            sizeBytes
        };
    }

    private void QueueVideoDurationProbe(string filePath)
    {
        if (!_videoDurationProbesPending.TryAdd(filePath, 0))
            return;

        _ = Task.Run(async () =>
        {
            try
            {
                await _videoDurationProbeSlots.WaitAsync().ConfigureAwait(false);
                try
                {
                    var duration = ReadFileDurationSeconds(filePath);
                    if (duration > 0)
                        _videoDurationCache[filePath] = duration;
                }
                finally
                {
                    _videoDurationProbeSlots.Release();
                }
            }
            finally
            {
                _videoDurationProbesPending.TryRemove(filePath, out _);
            }
        });
    }

    private static long TryGetFileSize(FileInfo fileInfo)
    {
        try { return fileInfo.Length; }
        catch { return 0; }
    }

    private static double ReadFileDurationSeconds(string filePath)
    {
        try
        {
            using var tfile = TagLib.File.Create(filePath);
            var secs = tfile.Properties.Duration.TotalSeconds;
            return secs > 0 ? Math.Round(secs, 1) : 0;
        }
        catch { return 0; }
    }

    private static string CleanDisplayTitle(string name) => DisplayFormatHelpers.CleanDisplayTitle(name);

    private static string FormatTime(double seconds) => DisplayFormatHelpers.FormatTime(seconds);

    private static readonly NaturalStringComparer _naturalComparer = new();

    private void HandlePeers(HttpListenerContext ctx)
    {
        if (_broadcaster is null)
        {
            TrySendResponse(ctx, 200, "application/json", "[]");
            return;
        }

        var peers = _broadcaster.GetPeers().Select(p => new
        {
            name = p.Name,
            scheme = p.Scheme,
            host = p.Host,
            port = p.Port,
            url = p.Url,
            isSelf = p.IsSelf
        });

        ctx.Response.AddHeader("Cache-Control", "no-store");
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(peers));
    }

    // ── DLNA handlers ──────────────────────────────────────────────────────────

    /// <summary>GET /api/dlna/renderers — returns the currently cached renderer list.</summary>
    private void HandleDlnaRenderers(HttpListenerContext ctx)
    {
        if (_dlna is null)
        {
            TrySendResponse(ctx, 200, "application/json", "[]");
            return;
        }

        var renderers = _dlna.GetRenderers().Select(r => new
        {
            name       = r.Name,
            host       = r.Host,
            controlUrl = r.ControlUrl,
            usn        = r.Usn,
        });

        ctx.Response.AddHeader("Cache-Control", "no-store");
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(renderers));
    }

    /// <summary>
    /// POST /api/dlna/play — queues a media URL on a DLNA renderer.
    /// Body JSON: { "controlUrl": "http://…/ctrl", "mediaUrl": "http://…/file.mp4" }
    /// </summary>
    private void HandleDlnaPlay(HttpListenerContext ctx)
    {
        if (_dlna is null)
        {
            TrySendResponse(ctx, 503, "application/json", "{\"ok\":false,\"error\":\"DLNA discovery not running\"}");
            return;
        }

        string controlUrl, mediaUrl;
        try
        {
            using var reader = new System.IO.StreamReader(ctx.Request.InputStream);
            var body = reader.ReadToEnd();
            using var doc = JsonDocument.Parse(body);
            controlUrl = doc.RootElement.GetProperty("controlUrl").GetString() ?? string.Empty;
            mediaUrl   = doc.RootElement.GetProperty("mediaUrl").GetString()   ?? string.Empty;
        }
        catch (Exception ex)
        {
            TrySendResponse(ctx, 400, "application/json",
                JsonSerializer.Serialize(new { ok = false, error = $"Invalid request body: {ex.Message}" }));
            return;
        }

        if (string.IsNullOrWhiteSpace(controlUrl) || string.IsNullOrWhiteSpace(mediaUrl))
        {
            TrySendResponse(ctx, 400, "application/json",
                JsonSerializer.Serialize(new { ok = false, error = "controlUrl and mediaUrl are required" }));
            return;
        }

        // Fire-and-forget with result returned synchronously for simplicity.
        var task   = _dlna.PlayOnRendererAsync(controlUrl, mediaUrl);
        task.Wait(TimeSpan.FromSeconds(8));

        if (!task.IsCompletedSuccessfully)
        {
            TrySendResponse(ctx, 500, "application/json",
                JsonSerializer.Serialize(new { ok = false, error = "Timed out waiting for renderer response" }));
            return;
        }

        var (ok, error) = task.Result;
        TrySendResponse(ctx, ok ? 200 : 502, "application/json",
            JsonSerializer.Serialize(new { ok, error }));
    }

    /// <summary>
    /// Returns the next (or previous) video file in the same folder as the currently-playing
    /// file, sorted by natural order.  Used by the browser "Up Next" card.
    /// Query params: <c>path</c> (URL-encoded path of the current file), <c>direction</c>
    /// ("next" default or "previous").
    /// Response: <c>{ found, path, title }</c>.
    /// </summary>
    private void HandleNextInFolder(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        var directionParam = ctx.Request.QueryString["direction"] ?? string.Empty;
        var direction = string.Equals(directionParam, "previous", StringComparison.OrdinalIgnoreCase) ? -1 : 1;

        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty, error = "Missing path" }));
            return;
        }

        var currentFile = WebPathHelpers.DecodePath(encodedPath);
        if (string.IsNullOrWhiteSpace(currentFile) || !File.Exists(currentFile))
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty }));
            return;
        }

        var directory = Path.GetDirectoryName(currentFile);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty }));
            return;
        }

        var files = Directory.EnumerateFiles(directory)
            .Where(f => WebPathHelpers.IsVideoFile(f, _videoExtensions))
            .OrderBy(f => Path.GetFileNameWithoutExtension(f), _naturalComparer)
            .ToArray();

        if (files.Length == 0)
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty }));
            return;
        }

        var currentIndex = Array.FindIndex(files,
            f => string.Equals(f, currentFile, StringComparison.OrdinalIgnoreCase));

        if (currentIndex < 0)
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty }));
            return;
        }

        var nextIndex = currentIndex + Math.Sign(direction);
        if (nextIndex < 0 || nextIndex >= files.Length)
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { found = false, path = string.Empty, title = string.Empty }));
            return;
        }

        var nextFile = files[nextIndex];
        TrySendResponse(ctx, 200, "application/json",
            JsonSerializer.Serialize(new
            {
                found = true,
                path = WebPathHelpers.EncodePath(nextFile),
                title = Path.GetFileNameWithoutExtension(nextFile)
            }));
    }

    /// <summary>Extracts the client's IP address as a plain string, stripping the IPv4-mapped
    /// IPv6 prefix (<c>::ffff:</c>) so IPv4 clients always resolve to their dotted-decimal address.</summary>
    private static string GetClientIp(HttpListenerContext ctx)
    {
        var addr = ctx.Request.RemoteEndPoint?.Address?.ToString() ?? string.Empty;
        if (addr.StartsWith("::ffff:", StringComparison.OrdinalIgnoreCase))
            addr = addr["::ffff:".Length..];
        return addr;
    }

    // â”€â”€ Radio handlers â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

}