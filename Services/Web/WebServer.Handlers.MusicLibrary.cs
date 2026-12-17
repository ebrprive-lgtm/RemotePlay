using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text.Json;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Data.Sqlite;

namespace RemotePlay;

// Music library browsing, search, metadata, album art, and playlist handlers.

internal sealed partial class WebServer
{
    private static int? ParseOptionalInt(JsonElement value)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Number => value.GetInt32(),
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
            JsonValueKind.Null => null,
            _ => null
        };
    }

    private static bool TryParseDurationTextToSeconds(string? value, out int seconds)
    {
        seconds = 0;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var parts = value.Split(':', StringSplitOptions.TrimEntries);
        if (parts.Length is < 2 or > 3)
            return false;

        foreach (var part in parts)
        {
            if (!int.TryParse(part, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                return false;
        }

        if (parts.Length == 2)
        {
            var minutes = int.Parse(parts[0], CultureInfo.InvariantCulture);
            var secs = int.Parse(parts[1], CultureInfo.InvariantCulture);
            if (minutes < 0 || secs is < 0 or >= 60)
                return false;

            seconds = (minutes * 60) + secs;
            return true;
        }

        var hours = int.Parse(parts[0], CultureInfo.InvariantCulture);
        var mins = int.Parse(parts[1], CultureInfo.InvariantCulture);
        var sec = int.Parse(parts[2], CultureInfo.InvariantCulture);
        if (hours < 0 || mins is < 0 or >= 60 || sec is < 0 or >= 60)
            return false;

        seconds = (hours * 3600) + (mins * 60) + sec;
        return true;
    }

    private static int? ParseOptionalDurationSeconds(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Number)
            return value.GetInt32();

        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString();
            if (string.IsNullOrWhiteSpace(text))
                return null;

            if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var directSeconds))
                return directSeconds;

            return TryParseDurationTextToSeconds(text, out var parsedSeconds) ? parsedSeconds : null;
        }

        return null;
    }

    private static int? ParseOptionalIntProperty(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value)
            ? ParseOptionalInt(value)
            : null;
    }

    private static int? ParseOptionalDurationProperty(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value)
            ? ParseOptionalDurationSeconds(value)
            : null;
    }

    private void HandleMusicBrowse(HttpListenerContext ctx)
    {
        if (_musicIndex.Length == 0 && !_isMusicIndexing)
            StartMusicIndexRefresh();

        var folderParam = (ctx.Request.QueryString["folder"] ?? string.Empty).Trim();

        // If the user navigates to a specific folder that has no entries in the index yet,
        // scan it immediately on this thread so results are available right now â€” regardless
        // of whether the background BFS is still running or has already completed.
        if (!string.IsNullOrEmpty(folderParam) && Directory.Exists(folderParam))
        {
            // Check whether this folder already has entries in the index.
            bool alreadyIndexed;
            lock (_musicIndexGate)
                alreadyIndexed = _musicIndex.Any(f =>
                    string.Equals(Path.GetDirectoryName(f.FullPath), folderParam, StringComparison.OrdinalIgnoreCase));

            if (!alreadyIndexed)
            {
                // Quick synchronous scan of just this one directory.
                var instant = new List<MusicFile>();
                try
                {
                    foreach (var f in Directory.EnumerateFiles(folderParam, "*.*", SearchOption.TopDirectoryOnly))
                    {
                        if (!_musicExtensions.Contains(Path.GetExtension(f))) continue;
                        instant.Add(new MusicFile(Name: Path.GetFileNameWithoutExtension(f), FullPath: f));
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning("MusicScanner", $"Instant browse scan failed for '{folderParam}': {ex.Message}");
                }

                if (instant.Count > 0)
                {
                    // Merge into the live index; background scan will skip this dir via _scanned.
                    lock (_musicIndexGate)
                    {
                        var merged = _musicIndex.Concat(instant).ToArray();
                        Array.Sort(merged, (a, b) =>
                            string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
                        _musicIndex = merged;
                    }
                    // Tell the background job not to re-scan this folder.
                    MusicScanJob? activeJob;
                    lock (_musicIndexGate)
                        activeJob = _activeMusicScanJob;
                    activeJob?.MarkScanned(folderParam);

                    Logger.Detail("MusicScanner", $"Instant browse scan: {instant.Count} track(s) from '{folderParam}'");
                }
            }
            else
            {
                // Folder is already indexed â€” still tell the background job to skip it
                // and promote it so BFS moves on faster.
                MusicScanJob? activeJob;
                lock (_musicIndexGate)
                    activeJob = _activeMusicScanJob;
                activeJob?.Prioritize(folderParam);
            }
        }

        var offset = ReadNonNegativeInt(ctx.Request.QueryString["offset"]);
        var limit = ReadPositiveInt(ctx.Request.QueryString["limit"], _config.EffectiveLibraryPageSize, 1000);

        var allTracks = _musicIndex;
        var musicRoot = _config.ResolvedMusicPath;

        // Files are only returned when a specific subfolder path is requested,
        // and only direct children of that folder (not nested subdirectories).
        var filteredAll = string.IsNullOrEmpty(folderParam)
            ? []
            : allTracks.Where(f =>
                string.Equals(Path.GetDirectoryName(f.FullPath), folderParam, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        var page = filteredAll.Skip(offset).Take(limit).ToArray();

        // Show direct subfolders and folder-link .rplink entries in the current browse directory.
        var browseDir = string.IsNullOrEmpty(folderParam) ? musicRoot : folderParam;
        object[] folders;
        try
        {
            if (!Directory.Exists(browseDir))
            {
                folders = [];
            }
            else
            {
                var regularFolderPaths = Directory.GetDirectories(browseDir)
                    .Where(d => !_hiddenFolderNames.Contains(Path.GetFileName(d)))
                    .ToArray();

                var trackCountsByRegularFolder = regularFolderPaths
                    .ToDictionary(path => path, _ => 0, StringComparer.OrdinalIgnoreCase);

                if (trackCountsByRegularFolder.Count > 0)
                {
                    var browsePrefix = browseDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
                    foreach (var track in allTracks)
                    {
                        var fullPath = track.FullPath;
                        if (!fullPath.StartsWith(browsePrefix, StringComparison.OrdinalIgnoreCase))
                            continue;

                        var relPath = fullPath[browsePrefix.Length..];
                        var sepIndex = relPath.IndexOfAny(['\\', '/']);
                        if (sepIndex <= 0)
                            continue;

                        var childFolderPath = Path.Combine(browseDir, relPath[..sepIndex]);
                        if (trackCountsByRegularFolder.TryGetValue(childFolderPath, out var existingCount))
                            trackCountsByRegularFolder[childFolderPath] = existingCount + 1;
                    }
                }

                int CountTracksOnDiskTopDirectory(string folderPath)
                {
                    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                        return 0;

                    var key = "top:" + folderPath;
                    var now = DateTime.UtcNow;
                    if (_folderCountCache.TryGetValue(key, out var cached) && cached.expiry > now)
                        return cached.count;

                    try
                    {
                        var count = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                            .Count(p => _musicExtensions.Contains(Path.GetExtension(p)));
                        _folderCountCache[key] = (count, now.Add(FolderCountCacheTtl));
                        return count;
                    }
                    catch
                    {
                        _folderCountCache[key] = (0, now.Add(FolderCountCacheTtl));
                        return 0;
                    }
                }

                int CountTracksOnDiskRecursive(string folderPath)
                {
                    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                        return 0;

                    var key = "rec:" + folderPath;
                    var now = DateTime.UtcNow;
                    if (_folderCountCache.TryGetValue(key, out var cached) && cached.expiry > now)
                        return cached.count;

                    try
                    {
                        var count = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                            .Count(p => _musicExtensions.Contains(Path.GetExtension(p)));
                        _folderCountCache[key] = (count, now.Add(FolderCountCacheTtl));
                        return count;
                    }
                    catch
                    {
                        _folderCountCache[key] = (0, now.Add(FolderCountCacheTtl));
                        return 0;
                    }
                }

                int CountTracksUnderFolder(string folderPath)
                {
                    if (string.IsNullOrWhiteSpace(folderPath))
                        return 0;

                    var normalized = folderPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    var prefix = normalized + Path.DirectorySeparatorChar;
                    var count = 0;
                    foreach (var track in allTracks)
                    {
                        if (track.FullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                            count++;
                    }

                    if (count > 0)
                        return count;

                    // Fast fallback: try direct files first, then recursive subtree count.
                    // This avoids showing persistent zeroes for category folders like Albums/Singles
                    // that often store tracks in nested subfolders.
                    var topCount = CountTracksOnDiskTopDirectory(normalized);
                    return topCount > 0 ? topCount : CountTracksOnDiskRecursive(normalized);
                }

                int CountPlaylistsRecursive(string folderPath)
                {
                    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                        return 0;

                    var key = "pls:" + folderPath;
                    var now = DateTime.UtcNow;
                    if (_folderCountCache.TryGetValue(key, out var cached) && cached.expiry > now)
                        return cached.count;

                    try
                    {
                        var count = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.AllDirectories)
                            .Count(p =>
                            {
                                var ext = Path.GetExtension(p);
                                return string.Equals(ext, ".m3u", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(ext, ".m3u8", StringComparison.OrdinalIgnoreCase);
                            });
                        _folderCountCache[key] = (count, now.Add(FolderCountCacheTtl));
                        return count;
                    }
                    catch
                    {
                        _folderCountCache[key] = (0, now.Add(FolderCountCacheTtl));
                        return 0;
                    }
                }

                int CountVisibleItemsTopDirectory(string folderPath)
                {
                    if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
                        return 0;

                    var key = "vis:" + folderPath;
                    var now = DateTime.UtcNow;
                    if (_folderCountCache.TryGetValue(key, out var cached) && cached.expiry > now)
                        return cached.count;

                    try
                    {
                        var subFolderCount = Directory.GetDirectories(folderPath)
                            .Count(d => !_hiddenFolderNames.Contains(Path.GetFileName(d)));
                        var linkFolderCount = Directory.EnumerateFiles(folderPath, "*" + RplinkHelper.Extension, SearchOption.TopDirectoryOnly)
                            .Select(f => RplinkHelper.TryReadTarget(f))
                            .Count(target => !string.IsNullOrWhiteSpace(target) && Directory.Exists(target));
                        var musicFileCount = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                            .Count(p => _musicExtensions.Contains(Path.GetExtension(p)));
                        var dynamicFolderCount = Directory.EnumerateFiles(folderPath, "*.rpDynamic", SearchOption.TopDirectoryOnly).Count();
                        var playlistCount = Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                            .Count(p =>
                            {
                                var ext = Path.GetExtension(p);
                                return string.Equals(ext, ".m3u", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(ext, ".m3u8", StringComparison.OrdinalIgnoreCase);
                            });

                        var total = subFolderCount + linkFolderCount + musicFileCount + dynamicFolderCount + playlistCount;
                        _folderCountCache[key] = (total, now.Add(FolderCountCacheTtl));
                        return total;
                    }
                    catch
                    {
                        _folderCountCache[key] = (0, now.Add(FolderCountCacheTtl));
                        return 0;
                    }
                }

                var regularFolders = regularFolderPaths
                    .AsParallel().AsOrdered()
                    .Select(d =>
                    {
                        var indexCount = trackCountsByRegularFolder.TryGetValue(d, out var count) ? count : 0;
                        var topCount = indexCount > 0 ? 0 : CountTracksOnDiskTopDirectory(d);
                        var trackCount = indexCount > 0
                            ? indexCount
                            : (topCount > 0 ? topCount : CountTracksOnDiskRecursive(d));
                        var itemCount = CountVisibleItemsTopDirectory(d);
                        var playlistCount = trackCount == 0 ? CountPlaylistsRecursive(d) : 0;
                        return (
                            name: Path.GetFileName(d),
                            folder: d,
                            isAll: string.Equals(Path.GetFileName(d), "All", StringComparison.OrdinalIgnoreCase),
                            isLink: false,
                            linkPath: string.Empty,
                            virtualPath: string.Empty,
                            trackCount,
                            itemCount,
                            playlistCount);
                    });

                var linkedFolders = Directory.EnumerateFiles(browseDir, "*" + RplinkHelper.Extension, SearchOption.TopDirectoryOnly)
                    .Where(RplinkHelper.IsTargetFolder)
                    .Select(f => (rplinkPath: f, target: RplinkHelper.TryReadTarget(f)))
                    .Where(x => !string.IsNullOrWhiteSpace(x.target) && Directory.Exists(x.target))
                    .AsParallel().AsOrdered()
                    .Select(x =>
                    {
                        var targetFolder = x.target!.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                        return (
                            name: Path.GetFileNameWithoutExtension(x.rplinkPath),
                            folder: targetFolder,
                            isAll: false,
                            isLink: true,
                            linkPath: WebPathHelpers.EncodePath(x.rplinkPath),
                            virtualPath: Path.Combine(
                                Path.GetDirectoryName(x.rplinkPath) ?? string.Empty,
                                Path.GetFileNameWithoutExtension(x.rplinkPath)),
                            trackCount: CountTracksUnderFolder(targetFolder),
                            itemCount: CountVisibleItemsTopDirectory(targetFolder),
                            playlistCount: CountTracksUnderFolder(targetFolder) == 0 ? CountPlaylistsRecursive(targetFolder) : 0);
                    });

                folders = regularFolders
                    .Concat(linkedFolders)
                    .OrderBy(f => f.isAll ? 0 : 1)
                    .ThenBy(f => f.name, _naturalComparer)
                    .Select(f => (object)new { f.name, f.folder, f.isAll, f.isLink, f.linkPath, f.virtualPath, f.trackCount, f.itemCount, f.playlistCount })
                    .ToArray();
            }
        }
        catch
        {
            folders = [];
        }

        var files = page
            .Select(f => (object)BuildMusicFileObj(f))
            .ToArray();

        var scanDir = string.IsNullOrEmpty(folderParam) ? musicRoot : folderParam;

        // Discover .rpDynamic pseudo-folders in the current directory and append them to the folders list
        if (Directory.Exists(scanDir))
        {
            try
            {
                var dynamicFiles = Directory.EnumerateFiles(scanDir, "*.rpDynamic", SearchOption.TopDirectoryOnly)
                    .OrderBy(f => f, _naturalComparer)
                    .Select(f =>
                    {
                        var name = Path.GetFileNameWithoutExtension(f);
                        int trackCount = 0;
                        string mode = "sample";
                        string sort = "random";
                        string[] include = [];
                        string[] exclude = [];
                        string genre = string.Empty;
                        int? yearFrom = null;
                        int? yearTo = null;
                        int? minDuration = null;
                        int? maxDuration = null;
                        int? maxTotalDuration = null;
                        string? lastExpanded = null;
                        try
                        {
                            var json = File.ReadAllText(f);
                            using var doc = JsonDocument.Parse(json);
                            // Prefer lastCount (actual tracks found last expand) over count (configured limit)
                            if (doc.RootElement.TryGetProperty("lastCount", out var lcProp))
                                trackCount = lcProp.GetInt32();
                            else if (doc.RootElement.TryGetProperty("count", out var countProp))
                                trackCount = countProp.GetInt32();
                            if (doc.RootElement.TryGetProperty("mode", out var modeProp))
                                mode = modeProp.GetString() ?? mode;
                            if (doc.RootElement.TryGetProperty("sort", out var sortProp))
                                sort = sortProp.GetString() ?? sort;
                            if (doc.RootElement.TryGetProperty("name", out var nameProp))
                            {
                                var storedName = nameProp.GetString();
                                if (!string.IsNullOrWhiteSpace(storedName))
                                    name = storedName;
                            }
                            if (doc.RootElement.TryGetProperty("include", out var incP) && incP.ValueKind == JsonValueKind.Array)
                                include = [.. incP.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)];
                            if (doc.RootElement.TryGetProperty("exclude", out var exP) && exP.ValueKind == JsonValueKind.Array)
                                exclude = [.. exP.EnumerateArray().Select(x => x.GetString() ?? string.Empty).Where(s => s.Length > 0)];
                            if (doc.RootElement.TryGetProperty("genre", out var gp)) genre = gp.GetString() ?? string.Empty;
                            yearFrom = ParseOptionalIntProperty(doc.RootElement, "yearFrom");
                            yearTo = ParseOptionalIntProperty(doc.RootElement, "yearTo");
                            minDuration = ParseOptionalDurationProperty(doc.RootElement, "minDuration");
                            maxDuration = ParseOptionalDurationProperty(doc.RootElement, "maxDuration");
                            maxTotalDuration = ParseOptionalDurationProperty(doc.RootElement, "maxTotalDuration");
                            if (doc.RootElement.TryGetProperty("lastExpanded", out var lep)) lastExpanded = lep.GetString();
                        }
                        catch { }
                        return (object)new { name, folder = WebPathHelpers.EncodePath(f), isDynamic = true, dynamicPath = WebPathHelpers.EncodePath(f), trackCount, mode, sort, include, exclude, genre, yearFrom, yearTo, minDuration, maxDuration, maxTotalDuration, lastExpanded };
                    })
                    .ToArray();

                if (dynamicFiles.Length > 0)
                    folders = [.. folders, .. dynamicFiles];
            }
            catch (Exception ex)
            {
                Logger.Warning("MusicBrowse", $"Cannot scan .rpDynamic files in '{scanDir}': {ex.Message}");
            }
        }

        object[] playlists = [];
        if (Directory.Exists(scanDir))
        {
            try
            {
                playlists = Directory.EnumerateFiles(scanDir, "*.*", SearchOption.TopDirectoryOnly)
                    .Where(f =>
                    {
                        var ext = Path.GetExtension(f);
                        return string.Equals(ext, ".m3u", StringComparison.OrdinalIgnoreCase)
                            || string.Equals(ext, ".m3u8", StringComparison.OrdinalIgnoreCase);
                    })
                    .OrderBy(f => f, _naturalComparer)
                    .Select(f =>
                    {
                        int trackCount = 0;
                        int totalDurationSec = 0;
                        string? artist = null;
                        string albumForArt = Path.GetFileNameWithoutExtension(f);
                        string? albumArtUrl = null;
                        var plName = Path.GetFileNameWithoutExtension(f);
                        try
                        {
                            var allLines = File.ReadLines(f)
                                .Where(l => !string.IsNullOrWhiteSpace(l))
                                .ToList();
                            var trackPaths = allLines
                                .Where(l => !l.TrimStart().StartsWith('#'))
                                .ToList();
                            trackCount = trackPaths.Count;

                            // Sum durations from #EXTINF:seconds,... lines
                            foreach (var extInf in allLines.Where(
                                l => l.TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase)))
                            {
                                var colonIdx = extInf.IndexOf(':');
                                if (colonIdx < 0) continue;
                                var afterColon = extInf[(colonIdx + 1)..].TrimStart();
                                var endOfNum = afterColon.IndexOfAny([',', ' ']);
                                var numStr = endOfNum >= 0 ? afterColon[..endOfNum] : afterColon;
                                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out var durVal) && durVal > 0)
                                    totalDurationSec += (int)Math.Round(durVal);
                            }

                            Logger.Detail("CoverDiag", $"Playlist '{plName}': {trackPaths.Count} tracks, {allLines.Count(l => l.TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase))} #EXTINF lines");

                            // Step 1: Parse #EXTINF metadata — no disk access needed.
                            // Handles:  #EXTINF:duration,Artist - Title
                            //       and #EXTINF:... artist="Artist Name" ...
                            foreach (var extInf in allLines.Where(
                                l => l.TrimStart().StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase)))
                            {
                                Logger.Detail("CoverDiag", $"Playlist '{plName}': examining EXTINF line: {extInf.Trim()}");

                                // Attribute style: artist="André Hazes"
                                var attrM = System.Text.RegularExpressions.Regex.Match(
                                    extInf, @"artist=""([^""]+)""",
                                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                                if (attrM.Success && !string.IsNullOrWhiteSpace(attrM.Groups[1].Value))
                                {
                                    artist = attrM.Groups[1].Value.Trim();
                                    Logger.Detail("CoverDiag", $"Playlist '{plName}': artist from EXTINF attribute = '{artist}'");
                                    break;
                                }

                                // Comma-display style: #EXTINF:duration,Artist - Title
                                var comma = extInf.IndexOf(',');
                                if (comma >= 0 && comma + 1 < extInf.Length)
                                {
                                    var display = extInf[(comma + 1)..].Trim();
                                    Logger.Detail("CoverDiag", $"Playlist '{plName}': EXTINF display part = '{display}'");
                                    var dashM = System.Text.RegularExpressions.Regex.Match(
                                        display, @"^(.+?)\s+[-\u2013\u2014]\s+.+$");
                                    if (dashM.Success && !string.IsNullOrWhiteSpace(dashM.Groups[1].Value))
                                    {
                                        artist = dashM.Groups[1].Value.Trim();
                                        Logger.Detail("CoverDiag", $"Playlist '{plName}': artist from EXTINF display = '{artist}'");
                                        break;
                                    }
                                    else
                                    {
                                        Logger.Detail("CoverDiag", $"Playlist '{plName}': EXTINF display did not match 'Artist - Title' pattern");
                                    }
                                }
                            }

                            // Step 2: Fall back to reading embedded file tags.
                            // Try the first 3 tracks in case early paths don't resolve
                            // on this machine (e.g. different drive letter or moved files).
                            if (string.IsNullOrWhiteSpace(artist))
                            {
                                Logger.Detail("CoverDiag", $"Playlist '{plName}': no artist from EXTINF, trying file tags");
                                    foreach (var pathLine in trackPaths.Take(3))
                                    {
                                        var entry = pathLine.Trim();
                                        var filePath = Path.IsPathRooted(entry)
                                            ? entry
                                            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(f)!, entry));
                                        Logger.Detail("CoverDiag", $"Playlist '{plName}': checking track path '{filePath}' exists={File.Exists(filePath)}");
                                        if (!File.Exists(filePath)) continue;
                                        try
                                        {
                                            using var tagFile = TagLib.File.Create(filePath);
                                            var albumArtists = tagFile.Tag.AlbumArtists;
                                            var performers   = tagFile.Tag.Performers;
                                            Logger.Detail("CoverDiag", $"Playlist '{plName}': track AlbumArtists=[{string.Join(",", albumArtists)}] Performers=[{string.Join(",", performers)}]");
                                            var chosen = albumArtists.Length > 0 ? albumArtists : performers;
                                            if (chosen.Length > 0 && !string.IsNullOrWhiteSpace(chosen[0]))
                                            {
                                                artist = chosen[0];
                                                Logger.Detail("CoverDiag", $"Playlist '{plName}': artist from file tag = '{artist}'");
                                                break;
                                            }
                                        }
                                        catch (Exception tagEx) { Logger.Detail("CoverDiag", $"Playlist '{plName}': tag read failed for '{filePath}': {tagEx.Message}"); }
                                    }
                                }

                                // Step 3: Fall back to the folder hierarchy above the M3U file.
                                // Walk up the directory tree, skipping generic container folder
                                // names (Albums, All, CD, Disc, etc.) that are organisational,
                                // not artist names.  Handles layouts like:
                                //   \Music\André Hazes\1983 - Voor jou.m3u          (parent = artist)
                                //   \Music\André Hazes\Albums\1983 - Voor jou.m3u   (grandparent = artist)
                                if (string.IsNullOrWhiteSpace(artist))
                                {
                                    static bool IsGenericFolder(string name) =>
                                        string.IsNullOrWhiteSpace(name) ||
                                        name.Equals("albums",    StringComparison.OrdinalIgnoreCase) ||
                                        name.Equals("all",       StringComparison.OrdinalIgnoreCase) ||
                                        name.Equals("music",     StringComparison.OrdinalIgnoreCase) ||
                                        name.Equals("singles",   StringComparison.OrdinalIgnoreCase) ||
                                        name.StartsWith("cd",    StringComparison.OrdinalIgnoreCase) ||
                                        name.StartsWith("disc",  StringComparison.OrdinalIgnoreCase) ||
                                        name.StartsWith("disk",  StringComparison.OrdinalIgnoreCase);

                                    var dir = Path.GetDirectoryName(f);
                                    while (!string.IsNullOrEmpty(dir))
                                    {
                                        var folderName = Path.GetFileName(dir);
                                        if (!IsGenericFolder(folderName))
                                        {
                                            artist = folderName;
                                            Logger.Detail("CoverDiag", $"Playlist '{plName}': artist from folder '{dir}' = '{artist}'");
                                            break;
                                        }
                                        dir = Path.GetDirectoryName(dir);
                                    }
                                }

                            Logger.Detail("CoverDiag", $"Playlist '{plName}': final artist = '{artist ?? "(null)"}'");

                            if (TryInferPlaylistArtistAlbum(f, out var inferredArtist, out var inferredAlbum))
                            {
                                if (string.IsNullOrWhiteSpace(artist))
                                    artist = inferredArtist;

                                albumForArt = inferredAlbum;
                                var normalizedAlbum = BuildAlbumLookupCandidates(artist ?? string.Empty, albumForArt).FirstOrDefault() ?? albumForArt;
                                if (!string.IsNullOrWhiteSpace(normalizedAlbum))
                                {
                                    albumArtUrl = "/api/music/album-art?album=" + Uri.EscapeDataString(normalizedAlbum)
                                        + (string.IsNullOrWhiteSpace(artist) ? string.Empty : "&artist=" + Uri.EscapeDataString(artist));
                                }
                            }
                        }
                        catch (Exception plEx) { Logger.Warning("CoverDiag", $"Playlist scan exception for '{f}': {plEx.Message}"); }
                        return (object)new { name = Path.GetFileNameWithoutExtension(f), path = WebPathHelpers.EncodePath(f), trackCount, totalDurationSec, artist, albumForArt, albumArtUrl };
                    })
                    .ToArray();
            }
            catch (Exception ex)
            {
                Logger.Warning("MusicBrowse", $"Cannot scan playlists in '{scanDir}': {ex.Message}");
            }
        }

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
        {
            folders,
            playlists,
            files,
            total = files.Length,
            totalInFolder = filteredAll.Length,
            offset,
            limit,
            hasMore = offset + files.Length < filteredAll.Length,
            indexedFiles = allTracks.Length,
            indexing = _isMusicIndexing,
            enriching = _isMusicEnriching,
            lastError = _lastMusicScanError,
            lastRefreshUtc = _lastMusicIndexRefreshUtc,
            musicRoot = musicRoot,
            folder = string.IsNullOrEmpty(folderParam) ? musicRoot : folderParam,
            allMusicPathsInvalid = string.IsNullOrEmpty(folderParam) && !_isMusicIndexing
                && !_config.AllResolvedMusicPaths.Any(Directory.Exists)
        }));
    }

    private void HandleMusicPlaylist(HttpListenerContext ctx)
    {
        var encodedPath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(encodedPath))
        {
            TrySendResponse(ctx, 400, "text/plain", "Missing path");
            return;
        }
        var filePath = WebPathHelpers.DecodePath(encodedPath);
        if (!File.Exists(filePath))
        {
            TrySendResponse(ctx, 404, "text/plain", "Playlist not found");
            return;
        }
        var dir = Path.GetDirectoryName(filePath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(filePath);
        var tracks = new List<object>();
        try
        {
            foreach (var raw in File.ReadLines(filePath))
            {
                var line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;
                // Resolve relative or absolute path; normalise any forward-slash separators
                var normalised = line.Replace('/', Path.DirectorySeparatorChar);
                var resolved = Path.IsPathRooted(normalised)
                    ? normalised
                    : Path.GetFullPath(Path.Combine(dir, normalised));
                if (File.Exists(resolved))
                {
                    var track = new MusicFile(Path.GetFileNameWithoutExtension(resolved), resolved);
                    tracks.Add(BuildMusicFileObj(track, name));
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("MusicPlaylist", $"Error reading playlist '{filePath}': {ex.Message}");
        }
        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new { name, tracks }));
    }

    private void HandleMusicSearch(HttpListenerContext ctx)
    {
        var query = (ctx.Request.QueryString["q"] ?? string.Empty).Trim();
        if (_musicIndex.Length == 0 && !_isMusicIndexing)
            StartMusicIndexRefresh();

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var offset = ReadNonNegativeInt(ctx.Request.QueryString["offset"]);
        var limit = ReadPositiveInt(ctx.Request.QueryString["limit"], _config.EffectiveLibraryPageSize, 1000);

        var matching = terms.Length == 0
            ? []
            : _musicIndex
                .Where(f => terms.All(t =>
                    f.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                    (Path.GetFileName(Path.GetDirectoryName(f.FullPath)) ?? string.Empty).Contains(t, StringComparison.OrdinalIgnoreCase)))
                .OrderBy(f => f.Name)
                .ToArray();

        var files = matching
            .Skip(offset)
            .Take(limit)
            .Select(f => (object)BuildMusicFileObj(f))
            .ToArray();

        TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(new
        {
            files,
            total = matching.Length,
            offset,
            limit,
            hasMore = offset + files.Length < matching.Length,
            indexedFiles = _musicIndex.Length,
            indexing = _isMusicIndexing,
            enriching = _isMusicEnriching
        }));
    }


    private static bool IsGenericAlbumName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return true;

        var normalized = value.Trim();
        return normalized.Equals("all", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("all songs", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("singles", StringComparison.OrdinalIgnoreCase)
            || normalized.Equals("albums", StringComparison.OrdinalIgnoreCase);
    }

    private static object BuildMusicFileObj(MusicFile f, string? albumHint = null, int? yearHint = null)
    {
        var dir    = Path.GetDirectoryName(f.FullPath) ?? string.Empty;
        var ext    = Path.GetExtension(f.FullPath).TrimStart('.').ToLowerInvariant();

        // Fallback values from path structure; albumHint (e.g. from M3U filename) takes
        // priority over the raw folder name when no ID3 album tag is present.
        string album    = albumHint ?? Path.GetFileName(dir);
        string artist   = Path.GetFileName(Path.GetDirectoryName(dir)) ?? string.Empty;
        string tagTitle = string.Empty;
        int?   trackNum = null;
        int?   durationSec = f.Duration >= 0 ? f.Duration : (int?)null;
        string genre = f.Genre ?? string.Empty;
        int?   year  = f.Year > 0 ? (int)f.Year : yearHint;
        bool   hasCover = false;

        // Try to read embedded ID3/Vorbis/etc. tags for display fields.
        // Duration/genre/year pre-populated from the index above; only overwritten if TagLib has a better value.
        try
        {
            using var tfile = TagLib.File.Create(f.FullPath);
            var tag = tfile.Tag;

            if (!string.IsNullOrWhiteSpace(tag.Title))   tagTitle = tag.Title;
            if (!string.IsNullOrWhiteSpace(tag.Album))   album  = tag.Album;
            var performers = tag.AlbumArtists.Length > 0 ? tag.AlbumArtists : tag.Performers;
            if (performers.Length > 0 && !string.IsNullOrWhiteSpace(performers[0]))
                artist = performers[0];
            if (tag.Track > 0)  trackNum = (int)tag.Track;
            if (tag.Year > 0)   year     = (int)tag.Year;
            if (tag.Genres.Length > 0 && !string.IsNullOrWhiteSpace(tag.Genres[0]))
                genre = tag.Genres[0];
            hasCover = tfile.Tag.Pictures.Length > 0
                    || FolderHasCoverImage(dir);
            if (durationSec == null)
                durationSec = (int)Math.Round(tfile.Properties.Duration.TotalSeconds);
        }
        catch
        {
            // TagLib can't read this file â€” fall back to path-based values
            var tnMatch = System.Text.RegularExpressions.Regex.Match(f.Name, @"^(\d{1,3})[.\s\-]");
            if (tnMatch.Success && int.TryParse(tnMatch.Groups[1].Value, out var tn))
                trackNum = tn;
            hasCover = FolderHasCoverImage(dir);
        }

        if (!string.IsNullOrWhiteSpace(albumHint) && IsGenericAlbumName(album))
            album = albumHint;

        return new
        {
            name        = f.Name,
            tagTitle,
            path        = WebPathHelpers.EncodePath(f.FullPath),
            folder      = Path.GetFileName(dir),
            ext,
            album,
            artist,
            trackNum,
            durationSec,
            genre,
            year,
            hasCover
        };
    }

    private static readonly string[] _coverNames =
        ["cover.jpg", "cover.png", "folder.jpg", "folder.png", "front.jpg", "front.png", "album.jpg", "album.png"];

    private static bool FolderHasCoverImage(string dir)
    {
        if (!Directory.Exists(dir)) return false;
        foreach (var name in _coverNames)
            if (System.IO.File.Exists(Path.Combine(dir, name))) return true;
        return false;
    }

    // ── Cover art in-memory cache ──────────────────────────────────────────────
    // Key: absolute file path. Value: (bytes, mime) or null = confirmed miss.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (byte[] Data, string Mime)?> _coverCache
        = new(StringComparer.OrdinalIgnoreCase);

    private void HandleMusicCover(HttpListenerContext ctx)
    {
        var encodedPath = ctx.Request.QueryString["path"] ?? string.Empty;
        if (string.IsNullOrWhiteSpace(encodedPath))
        { TrySendResponse(ctx, 400, "text/plain", "missing path"); return; }

        string fullPath;
        try   { fullPath = WebPathHelpers.DecodePath(encodedPath); }
        catch { TrySendResponse(ctx, 400, "text/plain", "bad path"); return; }

        var allMusicRoots = _config.AllResolvedMusicPaths;
        if (!allMusicRoots.Any(root => WebPathHelpers.IsUnderRoot(fullPath, root)))
        { TrySendResponse(ctx, 403, "text/plain", "forbidden"); return; }

        // Cache hit
        if (_coverCache.TryGetValue(fullPath, out var cached))
        {
            if (cached is null) { TrySendResponse(ctx, 404, "text/plain", "no cover"); return; }
            ctx.Response.ContentType = cached.Value.Mime;
            ctx.Response.ContentLength64 = cached.Value.Data.Length;
            ctx.Response.OutputStream.Write(cached.Value.Data, 0, cached.Value.Data.Length);
            ctx.Response.OutputStream.Close();
            return;
        }

        // 1. Try embedded picture (TagLib read — only happens once per path)
        try
        {
            using var tfile = TagLib.File.Create(fullPath);
            var pic = tfile.Tag.Pictures.FirstOrDefault();
            if (pic?.Data?.Data is { Length: > 0 } data)
            {
                var mime = string.IsNullOrEmpty(pic.MimeType) ? "image/jpeg" : pic.MimeType;
                _coverCache[fullPath] = (data, mime);
                ctx.Response.ContentType = mime;
                ctx.Response.ContentLength64 = data.Length;
                ctx.Response.OutputStream.Write(data, 0, data.Length);
                ctx.Response.OutputStream.Close();
                return;
            }
        }
        catch { /* fall through to folder art */ }

        // 2. Try folder cover image (shared across all tracks in the same dir)
        var dir = Path.GetDirectoryName(fullPath) ?? string.Empty;
        foreach (var name in _coverNames)
        {
            var candidate = Path.Combine(dir, name);
            if (!System.IO.File.Exists(candidate)) continue;
            var mime = name.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg";
            try
            {
                var bytes = System.IO.File.ReadAllBytes(candidate);
                // Store folder art under both the track path and the folder path so
                // sibling tracks in the same album benefit immediately.
                var entry = (bytes, mime);
                _coverCache[fullPath] = entry;
                _coverCache.TryAdd(dir, entry);
                ctx.Response.ContentType = mime;
                ctx.Response.ContentLength64 = bytes.Length;
                ctx.Response.OutputStream.Write(bytes, 0, bytes.Length);
                ctx.Response.OutputStream.Close();
                return;
            }
            catch { }
        }

        // Confirmed miss — cache so we stop hitting disk for this path
        _coverCache[fullPath] = null;
        TrySendResponse(ctx, 404, "text/plain", "no cover");
    }

    // â”€â”€ Album Art Cache â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    // In-memory: null = confirmed-miss, byte[] = image bytes (already on disk too)
    // Disk:      %AppData%\RemotePlay\AlbumArtCache\<safeKey>.jpg
    // â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
    private object GetMusicScanStatus()
    {
        var pb = _callbacks.GetMusicStatus();

        string album = pb.Album;
        int? year = null;

        if (!string.IsNullOrWhiteSpace(pb.CurrentPath))
        {
            string normalizedPath;
            try
            {
                normalizedPath = Path.GetFullPath(pb.CurrentPath);
            }
            catch
            {
                normalizedPath = pb.CurrentPath;
            }

            if (IsGenericAlbumName(album) && _m3uTrackAlbumHints.TryGetValue(normalizedPath, out var hintedAlbum)
                && !string.IsNullOrWhiteSpace(hintedAlbum))
            {
                album = hintedAlbum;
            }

            if (_m3uTrackYearHints.TryGetValue(normalizedPath, out var hintedYear) && hintedYear > 0)
            {
                year = hintedYear;
            }
            else
            {
                var fromIndex = _musicIndex.FirstOrDefault(f => string.Equals(f.FullPath, normalizedPath, StringComparison.OrdinalIgnoreCase));
                if (fromIndex is not null && fromIndex.Year > 0)
                    year = (int)fromIndex.Year;
            }
        }

        return new
        {
            sessionId     = _serverSessionId,
            isScanning    = _isMusicIndexing,
            indexedFiles  = _isMusicIndexing ? _musicScanProgress : _musicIndex.Length,
            currentScanFolder = _musicScanFolder,
            musicRoot     = _config.ResolvedMusicPath,
            lastRefreshUtc = _lastMusicIndexRefreshUtc,
            lastError     = _lastMusicScanError,
            // playback fields
            isPlaying     = pb.IsPlaying,
            isPaused      = pb.IsPaused,
            currentPath   = pb.CurrentPath is not null ? WebPathHelpers.EncodePath(pb.CurrentPath) : null,
            title         = pb.Title,
            artist        = pb.Artist,
            album         = album,
            year          = year,
            position      = pb.Position,
            duration      = pb.Duration,
            playbackError = pb.LastError,
            eqPreset      = pb.EqPreset,
            reverbPreset  = pb.ReverbPreset,
            reverbStrength = Math.Round(pb.ReverbStrength, 2),
            reverbDryLevel = Math.Round(pb.ReverbDryLevel, 2),
            reverbPreDelayMs = Math.Round(pb.ReverbPreDelayMs, 1),
            reverbBypass = pb.ReverbBypass,
            vocalRemoval  = pb.VocalRemovalEnabled,
            vocalMode     = pb.VocalMode
        };
    }

    private void HandleResetM3uCache(HttpListenerContext ctx)
    {
        lock (_musicIndexGate)
        {
            _m3uIndex = new Dictionary<string, M3uEntry>(StringComparer.OrdinalIgnoreCase);
            _m3uTrackYearHints = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            _m3uTrackAlbumHints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        Logger.Info("M3U cache cleared by user — triggering re-index.");
        StartM3uIndexRefresh();
        TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
    }

}
