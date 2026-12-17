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

internal sealed partial class WebServer
{
    private static readonly Dictionary<string, byte[]?> _albumArtCache = new(StringComparer.OrdinalIgnoreCase);
    // On first use, purge stale zero-byte miss-sentinels written by older logic (e.g. before release-group fallback)
    private static int _albumArtMissPurged = 0;
    private static void PurgeStaleAlbumArtMisses()
    {
        if (Interlocked.Exchange(ref _albumArtMissPurged, 1) != 0) return;
        try
        {
            var dir = Path.Combine(AppPaths.UserDataDirectory, "AlbumArtCache");
            if (!Directory.Exists(dir)) return;
            int count = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*.jpg"))
            {
                if (new FileInfo(f).Length == 0) { File.Delete(f); count++; }
            }
            if (count > 0) Logger.Detail("AlbumArt", $"Purged {count} stale miss-sentinel(s) from disk cache");
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Miss-sentinel purge failed: {ex.Message}");
        }
    }
    private static readonly SemaphoreSlim _albumArtLock = new(1, 1);
    // In-flight deduplication: if N requests arrive for the same key simultaneously,
    // only one fetch runs; the rest await the same Task.
    private static readonly Dictionary<string, Task<byte[]?>> _albumArtInflight = new(StringComparer.OrdinalIgnoreCase);
    // MusicBrainz rate-limit: max 1 request per second
    private static readonly SemaphoreSlim _mbRateLimit = new(1, 1);
    private static long _mbLastRequestTick = 0;
    // Discogs fallback: keep a conservative 1 request/sec cadence.
    private static readonly SemaphoreSlim _discogsRateLimit = new(1, 1);
    private static long _discogsLastRequestTick = 0;
    private static readonly System.Net.Http.HttpClient _albumArtHttpClient = CreateAlbumArtHttpClient();

    private static string AlbumArtCacheDir =>
        Path.Combine(AppPaths.UserDataDirectory, "AlbumArtCache");

    private static System.Net.Http.HttpClient CreateAlbumArtHttpClient()
    {
        var client = new System.Net.Http.HttpClient();
        client.Timeout = TimeSpan.FromSeconds(15);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (album-art-lookup)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }

    /// <summary>Returns a filesystem-safe filename for a cache key.</summary>
    private static string AlbumArtCacheFile(string cacheKey)
    {
        // Replace characters that are invalid in filenames
        var safe = string.Concat(cacheKey.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        return Path.Combine(AlbumArtCacheDir, safe + ".jpg");
    }

    /// <summary>
    /// Computes a normalized cache key for album art using artist+album.
    /// This normalizes unicode, removes diacritics, trims and lowercases to reduce
    /// accidental collisions when artists/titles differ only by case or diacritics.
    /// </summary>
    private static string ComputeAlbumArtCacheKey(string artist, string album)
    {
        static string Normalize(string? s)
        {
            if (string.IsNullOrWhiteSpace(s)) return string.Empty;
            var trimmed = s.Trim();
            // Decompose to separate base characters and diacritics
            var decomposed = trimmed.Normalize(NormalizationForm.FormD);
            var sb = new StringBuilder(decomposed.Length);
            foreach (var ch in decomposed)
            {
                var uc = CharUnicodeInfo.GetUnicodeCategory(ch);
                if (uc != UnicodeCategory.NonSpacingMark)
                    sb.Append(ch);
            }
            // Recompose, collapse whitespace, lowercase
            var recomposed = sb.ToString().Normalize(NormalizationForm.FormC);
            // Collapse multiple whitespace to single space
            var collapsed = System.Text.RegularExpressions.Regex.Replace(recomposed, "\\s+", " ");
            return collapsed.ToLowerInvariant();
        }

        var a = Normalize(artist);
        var al = Normalize(album);
        if (string.IsNullOrEmpty(a)) a = "__noartist__";
        if (string.IsNullOrEmpty(al)) al = "__noalbum__";
        return $"{a}|{al}";
    }

    private sealed class M3uAlbumArtScanProgress
    {
        public bool IsRunning { get; set; }
        public int PlaylistsTotal { get; set; }
        public int PlaylistsScanned { get; set; }
        public int UniqueAlbumsTotal { get; set; }
        public int ProcessedAlbums { get; set; }
        public int Downloaded { get; set; }
        public int AlreadyCached { get; set; }
        public int Misses { get; set; }
        public int Errors { get; set; }
        public string CurrentPlaylist { get; set; } = string.Empty;
        public string CurrentAlbum { get; set; } = string.Empty;
        public string LastMessage { get; set; } = string.Empty;
        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
    }

    private sealed class DiscogsImportProgress
    {
        public bool IsRunning { get; set; }
        public int RecordsRead { get; set; }
        public int RecordsIndexed { get; set; }
        public int Errors { get; set; }
        public string SourcePath { get; set; } = string.Empty;
        public string LastMessage { get; set; } = string.Empty;
        public DateTime? StartedUtc { get; set; }
        public DateTime? FinishedUtc { get; set; }
    }

    private sealed record M3uAlbumArtWorkItem(string PlaylistPath, string Artist, string Album, string CacheKey, string CacheFile);

    private readonly object _m3uAlbumArtScanGate = new();
    private readonly M3uAlbumArtScanProgress _m3uAlbumArtScan = new();
    private Task? _m3uAlbumArtScanTask;

    private readonly object _discogsImportGate = new();
    private readonly DiscogsImportProgress _discogsImport = new();
    private Task? _discogsImportTask;

    private object GetM3uAlbumArtScanStatus()
    {
        lock (_m3uAlbumArtScanGate)
        {
            var started = _m3uAlbumArtScan.StartedUtc;
            var finished = _m3uAlbumArtScan.FinishedUtc;
            var end = finished ?? DateTime.UtcNow;
            var elapsedSec = started.HasValue ? Math.Max(0, (int)(end - started.Value).TotalSeconds) : 0;
            return new
            {
                isRunning = _m3uAlbumArtScan.IsRunning,
                playlistsTotal = _m3uAlbumArtScan.PlaylistsTotal,
                playlistsScanned = _m3uAlbumArtScan.PlaylistsScanned,
                uniqueAlbumsTotal = _m3uAlbumArtScan.UniqueAlbumsTotal,
                processedAlbums = _m3uAlbumArtScan.ProcessedAlbums,
                downloaded = _m3uAlbumArtScan.Downloaded,
                alreadyCached = _m3uAlbumArtScan.AlreadyCached,
                misses = _m3uAlbumArtScan.Misses,
                errors = _m3uAlbumArtScan.Errors,
                currentPlaylist = _m3uAlbumArtScan.CurrentPlaylist,
                currentAlbum = _m3uAlbumArtScan.CurrentAlbum,
                lastMessage = _m3uAlbumArtScan.LastMessage,
                startedUtc = _m3uAlbumArtScan.StartedUtc,
                finishedUtc = _m3uAlbumArtScan.FinishedUtc,
                elapsedSeconds = elapsedSec,
            };
        }
    }

    private static string DiscogsIndexDbPath => Path.Combine(AppPaths.UserDataDirectory, "DiscogsIndex.sqlite3");

    private object GetDiscogsImportStatus()
    {
        lock (_discogsImportGate)
        {
            var started = _discogsImport.StartedUtc;
            var finished = _discogsImport.FinishedUtc;
            var end = finished ?? DateTime.UtcNow;
            var elapsedSec = started.HasValue ? Math.Max(0, (int)(end - started.Value).TotalSeconds) : 0;
            return new
            {
                isRunning = _discogsImport.IsRunning,
                recordsRead = _discogsImport.RecordsRead,
                recordsIndexed = _discogsImport.RecordsIndexed,
                errors = _discogsImport.Errors,
                sourcePath = _discogsImport.SourcePath,
                lastMessage = _discogsImport.LastMessage,
                startedUtc = _discogsImport.StartedUtc,
                finishedUtc = _discogsImport.FinishedUtc,
                elapsedSeconds = elapsedSec,
                indexDbPath = DiscogsIndexDbPath,
                hasIndex = File.Exists(DiscogsIndexDbPath),
            };
        }
    }

    private bool TryStartDiscogsImport(string sourcePath)
    {
        lock (_discogsImportGate)
        {
            if (_discogsImport.IsRunning)
                return false;

            _discogsImport.IsRunning = true;
            _discogsImport.RecordsRead = 0;
            _discogsImport.RecordsIndexed = 0;
            _discogsImport.Errors = 0;
            _discogsImport.SourcePath = sourcePath;
            _discogsImport.LastMessage = "Starting Discogs masters import…";
            _discogsImport.StartedUtc = DateTime.UtcNow;
            _discogsImport.FinishedUtc = null;

            _discogsImportTask = Task.Run(() => RunDiscogsImportAsync(sourcePath));
            return true;
        }
    }

    private bool TryStartM3uAlbumArtScan()
    {
        lock (_m3uAlbumArtScanGate)
        {
            if (_m3uAlbumArtScan.IsRunning)
                return false;

            _m3uAlbumArtScan.IsRunning = true;
            _m3uAlbumArtScan.PlaylistsTotal = 0;
            _m3uAlbumArtScan.UniqueAlbumsTotal = 0;
            _m3uAlbumArtScan.PlaylistsScanned = 0;
            _m3uAlbumArtScan.ProcessedAlbums = 0;
            _m3uAlbumArtScan.Downloaded = 0;
            _m3uAlbumArtScan.AlreadyCached = 0;
            _m3uAlbumArtScan.Misses = 0;
            _m3uAlbumArtScan.Errors = 0;
            _m3uAlbumArtScan.CurrentPlaylist = string.Empty;
            _m3uAlbumArtScan.CurrentAlbum = string.Empty;
            _m3uAlbumArtScan.LastMessage = "Starting playlist scan…";
            _m3uAlbumArtScan.StartedUtc = DateTime.UtcNow;
            _m3uAlbumArtScan.FinishedUtc = null;

            _m3uAlbumArtScanTask = Task.Run(RunM3uAlbumArtScanAsync);
            return true;
        }
    }

    private async Task RunM3uAlbumArtScanAsync()
    {
        try
        {
            KeyValuePair<string, M3uEntry>[] m3uSnapshot;
            lock (_musicIndexGate)
            {
                m3uSnapshot = _m3uIndex
                    .Where(kv => !string.Equals(Path.GetFileName(kv.Key), "all.m3u", StringComparison.OrdinalIgnoreCase)
                              && !string.Equals(Path.GetFileName(kv.Key), "all.m3u8", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
            }

            if (m3uSnapshot.Length == 0)
            {
                lock (_m3uAlbumArtScanGate)
                {
                    _m3uAlbumArtScan.LastMessage = "No eligible album/single playlists found in M3U index (all.m3u is excluded).";
                }
                return;
            }

            lock (_m3uAlbumArtScanGate)
            {
                _m3uAlbumArtScan.PlaylistsTotal = m3uSnapshot.Length;
                _m3uAlbumArtScan.LastMessage = $"Using indexed playlists: {m3uSnapshot.Length}.";
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var work = new List<M3uAlbumArtWorkItem>();

            for (var i = 0; i < m3uSnapshot.Length; i++)
            {
                var pair = m3uSnapshot[i];
                var playlist = pair.Key;
                lock (_m3uAlbumArtScanGate)
                {
                    _m3uAlbumArtScan.PlaylistsScanned = i + 1;
                    _m3uAlbumArtScan.CurrentPlaylist = playlist;
                    _m3uAlbumArtScan.LastMessage = $"Analyzing playlist {i + 1}/{m3uSnapshot.Length}…";
                }

                if (!TryInferPlaylistArtistAlbum(playlist, out var artist, out var album))
                    continue;

                var normalizedAlbum = BuildAlbumLookupCandidates(artist, album).FirstOrDefault() ?? album;
                if (string.IsNullOrWhiteSpace(normalizedAlbum))
                    continue;

                var cacheKey = ComputeAlbumArtCacheKey(artist, normalizedAlbum);
                if (!seen.Add(cacheKey))
                    continue;

                work.Add(new M3uAlbumArtWorkItem(playlist, artist, normalizedAlbum, cacheKey, AlbumArtCacheFile(cacheKey)));
            }

            lock (_m3uAlbumArtScanGate)
            {
                _m3uAlbumArtScan.PlaylistsTotal = m3uSnapshot.Length;
                _m3uAlbumArtScan.UniqueAlbumsTotal = work.Count;
                _m3uAlbumArtScan.LastMessage = work.Count == 0
                    ? "Indexed playlists found, but no artist+album candidates could be inferred."
                    : $"Found {m3uSnapshot.Length} indexed playlists and {work.Count} unique artist+album keys.";
            }

            if (work.Count == 0)
            {
                Logger.Info("AlbumArt", "M3U album-art scan complete: no album candidates inferred from indexed playlists");
                return;
            }

            Logger.Info("AlbumArt", $"M3U album-art scan started from index: playlists={m3uSnapshot.Length} albums={work.Count}");

            for (var i = 0; i < work.Count; i++)
            {
                var item = work[i];
                lock (_m3uAlbumArtScanGate)
                {
                    _m3uAlbumArtScan.CurrentPlaylist = item.PlaylistPath;
                    _m3uAlbumArtScan.CurrentAlbum = string.IsNullOrWhiteSpace(item.Artist)
                        ? item.Album
                        : $"{item.Artist} - {item.Album}";
                    _m3uAlbumArtScan.LastMessage = $"Processing album {i + 1}/{work.Count}…";
                }

                try
                {
                    if (IsAlbumArtCached(item.CacheKey, item.CacheFile))
                    {
                        lock (_m3uAlbumArtScanGate)
                        {
                            _m3uAlbumArtScan.ProcessedAlbums++;
                            _m3uAlbumArtScan.AlreadyCached++;
                        }
                        continue;
                    }

                    var imageBytes = await FetchAndCacheAlbumArtAsync(
                        item.Artist,
                        item.Album,
                        item.CacheKey,
                        item.CacheFile,
                        _config.EnableMusicBrainzAlbumArtLookup,
                        _config.EnableDiscogsAlbumArtLookup,
                        _config.DiscogsToken,
                        allowDiscogsApiFallback: false).ConfigureAwait(false);

                    lock (_m3uAlbumArtScanGate)
                    {
                        _m3uAlbumArtScan.ProcessedAlbums++;
                        if (imageBytes is not null) _m3uAlbumArtScan.Downloaded++;
                        else _m3uAlbumArtScan.Misses++;
                    }
                }
                catch (Exception ex)
                {
                    Logger.Warning("AlbumArt", $"M3U scan item failed for '{item.Artist} - {item.Album}': {ex.Message}");
                    lock (_m3uAlbumArtScanGate)
                    {
                        _m3uAlbumArtScan.ProcessedAlbums++;
                        _m3uAlbumArtScan.Errors++;
                    }
                }
            }

            lock (_m3uAlbumArtScanGate)
            {
                _m3uAlbumArtScan.LastMessage =
                    $"Completed: downloaded={_m3uAlbumArtScan.Downloaded}, cached={_m3uAlbumArtScan.AlreadyCached}, misses={_m3uAlbumArtScan.Misses}, errors={_m3uAlbumArtScan.Errors}";
            }

            Logger.Info("AlbumArt", "M3U album-art scan complete");
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"M3U album-art scan failed: {ex.Message}");
            lock (_m3uAlbumArtScanGate)
            {
                _m3uAlbumArtScan.Errors++;
                _m3uAlbumArtScan.LastMessage = $"Scan failed: {ex.Message}";
            }
        }
        finally
        {
            lock (_m3uAlbumArtScanGate)
            {
                _m3uAlbumArtScan.IsRunning = false;
                _m3uAlbumArtScan.FinishedUtc = DateTime.UtcNow;
                _m3uAlbumArtScan.CurrentPlaylist = string.Empty;
                _m3uAlbumArtScan.CurrentAlbum = string.Empty;
            }
        }
    }

    private static bool TryInferPlaylistArtistAlbum(string playlistPath, out string artist, out string album)
    {
        artist = string.Empty;
        album = string.Empty;

        var parsedName = Path.GetFileNameWithoutExtension(playlistPath) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(parsedName)) return false;

        var m = Regex.Match(parsedName, "^\\(?\\d{4}\\)?\\s*[-–—:]\\s*(.+)$", RegexOptions.CultureInvariant);
        var noYear = m.Success ? m.Groups[1].Value.Trim() : parsedName.Trim();
        var split = Regex.Match(noYear, "^(.+?)\\s+[-–—]\\s+(.+)$");
        if (split.Success)
        {
            artist = split.Groups[1].Value.Trim();
            album = split.Groups[2].Value.Trim();
        }
        else
        {
            album = noYear;
        }

        if (string.IsNullOrWhiteSpace(artist))
        {
            try
            {
                static bool IsContainerFolder(string name) =>
                    string.IsNullOrWhiteSpace(name) ||
                    name.Equals("all", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("albums", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("singles", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("music", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("cd", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("disc", StringComparison.OrdinalIgnoreCase) ||
                    name.StartsWith("disk", StringComparison.OrdinalIgnoreCase);

                // Path-first inference for layouts like:
                // <Library>/All/<Artist>/Albums/<Year> - <Album>.m3u
                // <Library>/All/<Artist>/Singles/<Year> - <Single>.m3u
                var dir = Path.GetDirectoryName(playlistPath);
                while (!string.IsNullOrWhiteSpace(dir))
                {
                    var folderName = Path.GetFileName(dir) ?? string.Empty;
                    if (!IsContainerFolder(folderName))
                    {
                        artist = folderName.Trim();
                        break;
                    }
                    dir = Path.GetDirectoryName(dir);
                }

                if (string.IsNullOrWhiteSpace(artist))
                {
                    foreach (var rawLine in File.ReadLines(playlistPath).Take(60))
                    {
                        var line = (rawLine ?? string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;

                        var path = Path.IsPathRooted(line)
                            ? line
                            : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(playlistPath) ?? string.Empty, line));
                        if (!File.Exists(path)) continue;

                        using var tf = TagLib.File.Create(path);
                        var tag = tf.Tag;
                        var albumArtists = tag?.AlbumArtists ?? Array.Empty<string>();
                        var performers = albumArtists.Length > 0 ? albumArtists : (tag?.Performers ?? Array.Empty<string>());
                        if (performers.Length > 0 && !string.IsNullOrWhiteSpace(performers[0]))
                        {
                            artist = performers[0].Trim();
                        }

                        var tagAlbum = tag?.Album;
                        if (string.IsNullOrWhiteSpace(album) && !string.IsNullOrWhiteSpace(tagAlbum))
                            album = tagAlbum.Trim();

                        if (!string.IsNullOrWhiteSpace(artist)) break;
                    }
                }
            }
            catch
            {
                // best effort only
            }
        }

        album = (album ?? string.Empty).Trim();
        artist = (artist ?? string.Empty).Trim();
        return !string.IsNullOrWhiteSpace(album);
    }

    private static bool IsAlbumArtCached(string cacheKey, string cacheFile)
    {
        lock (_albumArtCache)
        {
            if (_albumArtCache.TryGetValue(cacheKey, out var mem) && mem is not null)
                return true;
        }

        if (!File.Exists(cacheFile)) return false;

        try
        {
            var bytes = File.ReadAllBytes(cacheFile);
            return IsJpeg(bytes);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsJpeg(ReadOnlySpan<byte> bytes) =>
        bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

    private async Task RunDiscogsImportAsync(string sourcePath)
    {
        try
        {
            lock (_discogsImportGate)
            {
                _discogsImport.LastMessage = "Preparing Discogs import…";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(DiscogsIndexDbPath) ?? AppPaths.UserDataDirectory);
            var tempDbPath = DiscogsIndexDbPath + ".tmp";
            if (File.Exists(tempDbPath)) File.Delete(tempDbPath);

            await using (var conn = new SqliteConnection($"Data Source={tempDbPath};Mode=ReadWriteCreate;Cache=Shared;Pooling=False"))
            {
                await conn.OpenAsync().ConfigureAwait(false);
                await using (var pragma = conn.CreateCommand())
                {
                    pragma.CommandText = "PRAGMA journal_mode=DELETE; PRAGMA synchronous=NORMAL;";
                    await pragma.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                await using (var create = conn.CreateCommand())
                {
                    create.CommandText = @"
CREATE TABLE IF NOT EXISTS discogs_master_art (
  master_id INTEGER NOT NULL,
  artist_norm TEXT NOT NULL,
  album_norm TEXT NOT NULL,
  year INTEGER NULL,
  image_url TEXT NOT NULL,
  PRIMARY KEY(master_id, artist_norm, album_norm)
);
CREATE INDEX IF NOT EXISTS ix_discogs_master_art_artist_album ON discogs_master_art(artist_norm, album_norm);
CREATE INDEX IF NOT EXISTS ix_discogs_master_art_album ON discogs_master_art(album_norm);
";
                    await create.ExecuteNonQueryAsync().ConfigureAwait(false);
                }

                await using SqliteTransaction tx = (SqliteTransaction)await conn.BeginTransactionAsync().ConfigureAwait(false);
                await using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT OR REPLACE INTO discogs_master_art(master_id,artist_norm,album_norm,year,image_url) VALUES($id,$artist,$album,$year,$url);";
                var pId = insert.CreateParameter(); pId.ParameterName = "$id"; insert.Parameters.Add(pId);
                var pArtist = insert.CreateParameter(); pArtist.ParameterName = "$artist"; insert.Parameters.Add(pArtist);
                var pAlbum = insert.CreateParameter(); pAlbum.ParameterName = "$album"; insert.Parameters.Add(pAlbum);
                var pYear = insert.CreateParameter(); pYear.ParameterName = "$year"; insert.Parameters.Add(pYear);
                var pUrl = insert.CreateParameter(); pUrl.ParameterName = "$url"; insert.Parameters.Add(pUrl);

                await using var fs = File.OpenRead(sourcePath);
                await using var gz = new GZipStream(fs, CompressionMode.Decompress, leaveOpen: false);
                var xrSettings = new XmlReaderSettings { IgnoreWhitespace = true, DtdProcessing = DtdProcessing.Ignore, Async = false };
                using var xr = XmlReader.Create(gz, xrSettings);

                while (xr.Read())
                {
                    if (xr.NodeType != XmlNodeType.Element || !string.Equals(xr.Name, "master", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var masterIdText = xr.GetAttribute("id") ?? string.Empty;
                    if (!long.TryParse(masterIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var masterId))
                    {
                        lock (_discogsImportGate) _discogsImport.Errors++;
                        continue;
                    }

                    using var node = xr.ReadSubtree();
                    node.Read();

                    string title = string.Empty;
                    string mainReleaseUrl = string.Empty;
                    string primaryImageUrl = string.Empty;
                    string fallbackImageUrl = string.Empty;
                    int? year = null;
                    var artists = new List<string>();

                    while (node.Read())
                    {
                        if (node.NodeType != XmlNodeType.Element) continue;

                        if (string.Equals(node.Name, "title", StringComparison.OrdinalIgnoreCase))
                        {
                            title = (node.ReadElementContentAsString() ?? string.Empty).Trim();
                            continue;
                        }

                        if (string.Equals(node.Name, "year", StringComparison.OrdinalIgnoreCase))
                        {
                            var y = (node.ReadElementContentAsString() ?? string.Empty).Trim();
                            if (int.TryParse(y, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedYear)) year = parsedYear;
                            continue;
                        }

                        if (string.Equals(node.Name, "main_release_url", StringComparison.OrdinalIgnoreCase))
                        {
                            var u = (node.ReadElementContentAsString() ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(u)) mainReleaseUrl = u;
                            continue;
                        }

                        if (string.Equals(node.Name, "image", StringComparison.OrdinalIgnoreCase))
                        {
                            var uri = (node.GetAttribute("uri") ?? string.Empty).Trim();
                            var type = (node.GetAttribute("type") ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(uri))
                            {
                                if (string.IsNullOrWhiteSpace(fallbackImageUrl)) fallbackImageUrl = uri;
                                if (string.Equals(type, "primary", StringComparison.OrdinalIgnoreCase)) primaryImageUrl = uri;
                            }

                            continue;
                        }

                        if (string.Equals(node.Name, "name", StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(node.Prefix, string.Empty, StringComparison.Ordinal))
                        {
                            var an = (node.ReadElementContentAsString() ?? string.Empty).Trim();
                            if (!string.IsNullOrWhiteSpace(an) && artists.Count < 4) artists.Add(an);
                            continue;
                        }
                    }

                    var albumNorm = NormalizeArtistName(title);
                    if (string.IsNullOrWhiteSpace(albumNorm))
                    {
                        lock (_discogsImportGate) _discogsImport.RecordsRead++;
                        continue;
                    }

                    var imageUrl = !string.IsNullOrWhiteSpace(primaryImageUrl)
                        ? primaryImageUrl
                        : (!string.IsNullOrWhiteSpace(fallbackImageUrl) ? fallbackImageUrl : mainReleaseUrl);

                    if (string.IsNullOrWhiteSpace(imageUrl))
                        imageUrl = $"https://api.discogs.com/masters/{masterId}";

                    if (artists.Count == 0)
                        artists.Add(string.Empty);

                    foreach (var rawArtist in artists)
                    {
                        var artistNorm = NormalizeArtistName(rawArtist);
                        pId.Value = masterId;
                        pArtist.Value = artistNorm;
                        pAlbum.Value = albumNorm;
                        pYear.Value = (object?)year ?? DBNull.Value;
                        pUrl.Value = imageUrl;
                        await insert.ExecuteNonQueryAsync().ConfigureAwait(false);
                    }

                    lock (_discogsImportGate)
                    {
                        _discogsImport.RecordsRead++;
                        _discogsImport.RecordsIndexed += Math.Max(1, artists.Count);
                        if (_discogsImport.RecordsRead % 500 == 0)
                            _discogsImport.LastMessage = $"Imported {_discogsImport.RecordsRead} masters…";
                    }
                }

                await tx.CommitAsync().ConfigureAwait(false);
            }

            var swapped = false;
            Exception? lastSwapError = null;
            for (var attempt = 1; attempt <= 20; attempt++)
            {
                try
                {
                    if (File.Exists(DiscogsIndexDbPath))
                        File.Delete(DiscogsIndexDbPath);

                    File.Move(tempDbPath, DiscogsIndexDbPath, overwrite: true);
                    swapped = true;
                    break;
                }
                catch (Exception ex)
                {
                    lastSwapError = ex;
                    await Task.Delay(250).ConfigureAwait(false);
                }
            }

            if (!swapped)
            {
                throw new IOException($"Failed to finalize Discogs index swap: {lastSwapError?.Message}", lastSwapError);
            }

            lock (_discogsImportGate)
            {
                _discogsImport.LastMessage = $"Discogs import complete. Indexed {_discogsImport.RecordsIndexed} rows.";
            }
        }
        catch (Exception ex)
        {
            lock (_discogsImportGate)
            {
                _discogsImport.Errors++;
                _discogsImport.LastMessage = $"Discogs import failed: {ex.Message}";
            }
        }
        finally
        {
            lock (_discogsImportGate)
            {
                _discogsImport.IsRunning = false;
                _discogsImport.FinishedUtc = DateTime.UtcNow;
            }
        }
    }

    // â”€â”€ Album art export / import â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€

    /// <summary>
    /// Accepts a JPEG body and stores it in the local AlbumArtCache under the provided key.
    /// Called by a remote server's export push. No auth required beyond network access.
    /// Query params: key (the cache key, e.g. "artist|album")
    /// </summary>
     private static async Task HandleMusicAlbumArtImportAsync(HttpListenerContext ctx)
    {
        // DELETE /api/music/album-art/import?clear=1 — delete all album art
        if (ctx.Request.HttpMethod.Equals("DELETE", StringComparison.OrdinalIgnoreCase))
        {
            if (ctx.Request.QueryString["clear"] == "1")
            {
                try
                {
                    if (Directory.Exists(AlbumArtCacheDir))
                    {
                        foreach (var f in Directory.EnumerateFiles(AlbumArtCacheDir, "*.jpg"))
                            File.Delete(f);
                        Logger.Detail("AlbumArt", $"Clear: deleted all album art from cache");
                    }
                    lock (_albumArtCache) _albumArtCache.Clear();
                    TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
                }
                catch (Exception ex)
                {
                    Logger.Warning("AlbumArt", $"Clear failed: {ex.Message}");
                    TrySendResponse(ctx, 500, "application/json", "{\"error\":\"clear failed\"}");
                }
                return;
            }

            // DELETE /api/music/album-art/import?key=... — delete single file
            var deleteKey = (ctx.Request.QueryString["key"] ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(deleteKey))
            {
                TrySendResponse(ctx, 400, "application/json", "{\"error\":\"missing key\"}");
                return;
            }

            try
            {
                var file = AlbumArtCacheFile(deleteKey);
                if (File.Exists(file))
                    File.Delete(file);
                lock (_albumArtCache) _albumArtCache.Remove(deleteKey);
                Logger.Detail("AlbumArt", $"Delete: removed '{deleteKey}'");
                TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
            }
            catch (Exception ex)
            {
                Logger.Warning("AlbumArt", $"Delete failed for key '{deleteKey}': {ex.Message}");
                TrySendResponse(ctx, 500, "application/json", "{\"error\":\"delete failed\"}");
            }
            return;
        }

        // Index request: return a map of key → file size so exporter can skip identical items.
        if (ctx.Request.HttpMethod.Equals("GET", StringComparison.OrdinalIgnoreCase)
            && ctx.Request.QueryString["index"] == "1")
        {
            var index = new System.Collections.Generic.Dictionary<string, long>();
            if (Directory.Exists(AlbumArtCacheDir))
            {
                foreach (var f in Directory.EnumerateFiles(AlbumArtCacheDir, "*.jpg"))
                    index[Path.GetFileNameWithoutExtension(f)] = new FileInfo(f).Length;
            }

            TrySendResponse(ctx, 200, "application/json", JsonSerializer.Serialize(index));
            return;
        }

        var key = (ctx.Request.QueryString["key"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(key))
        { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"missing key\"}"); return; }

        if (ctx.Request.ContentLength64 <= 0 || ctx.Request.ContentLength64 > 5 * 1024 * 1024)
        { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"invalid content length\"}"); return; }

        try
        {
            using var ms = new System.IO.MemoryStream();
            await ctx.Request.InputStream.CopyToAsync(ms).ConfigureAwait(false);
            var bytes = ms.ToArray();

            if (bytes.Length == 0)
            { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"empty body\"}"); return; }

            // Validate it looks like a JPEG (FF D8 FF)
            if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
            { TrySendResponse(ctx, 400, "application/json", "{\"error\":\"not a JPEG\"}"); return; }

            Directory.CreateDirectory(AlbumArtCacheDir);
            var destFile = AlbumArtCacheFile(key);
            await File.WriteAllBytesAsync(destFile, bytes).ConfigureAwait(false);

            // Update in-memory cache so it's immediately available
            lock (_albumArtCache) _albumArtCache[key] = bytes;

            Logger.Detail("AlbumArt", $"Import: stored '{key}' ({bytes.Length} bytes)");
            TrySendResponse(ctx, 200, "application/json", "{\"ok\":true}");
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Import failed for key '{key}': {ex.Message}");
            TrySendResponse(ctx, 500, "application/json", "{\"error\":\"write failed\"}");
        }
    }

    /// <summary>
    /// Iterates AlbumArtCache on disk and pushes every non-empty JPEG to the target server's
    /// /api/music/album-art/import endpoint. Returns a JSON summary with totals.
    /// Body (JSON): { "targetUrl": "http://host:port" }
    /// </summary>
    private static async Task HandleMusicAlbumArtExportAsync(HttpListenerContext ctx)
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

        if (!Directory.Exists(AlbumArtCacheDir))
        {
            TrySendResponse(ctx, 200, "application/json",
                JsonSerializer.Serialize(new { ok = true, sent = 0, skipped = 0, failed = 0, total = 0 }));
            return;
        }

        var files = Directory.EnumerateFiles(AlbumArtCacheDir, "*.jpg")
            .Where(f => new FileInfo(f).Length > 0)
            .ToArray();

        Logger.Info("AlbumArt", $"Export: pushing {files.Length} cached images to {targetUrl}");

        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (album-art-export)");

        int sent = 0, skipped = 0, failed = 0;
        var importBase = $"{targetUrl}/api/music/album-art/import";
        var failReasons = new System.Collections.Generic.List<string>();
        // Throttle to ~20 req/s to stay well under the target's default 300-req/10-s rate limit.
        const int InterRequestDelayMs = 50;
        const int MaxRetries          = 3;

        // Fetch the remote index so we can skip files the peer already has (same key + same size).
        System.Collections.Generic.Dictionary<string, long>? remoteIndex = null;
        try
        {
            var idxRes = await http.GetAsync($"{targetUrl}/api/music/album-art/import?index=1").ConfigureAwait(false);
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
            // Derive the original cache key from the filename (strip .jpg extension)
            var fileName = Path.GetFileNameWithoutExtension(file);
            try
            {
                var bytes = await File.ReadAllBytesAsync(file).ConfigureAwait(false);
                if (bytes.Length < 3 || bytes[0] != 0xFF || bytes[1] != 0xD8 || bytes[2] != 0xFF)
                { skipped++; continue; }

                // Skip if the remote already has the same file (matching key + byte-length).
                if (remoteIndex is not null
                    && remoteIndex.TryGetValue(fileName, out var remoteSize)
                    && remoteSize == bytes.LongLength)
                { skipped++; continue; }

                var url = $"{importBase}?key={Uri.EscapeDataString(fileName)}";

                System.Net.Http.HttpResponseMessage resp;
                int retryDelayMs = 2000;
                int attempt = 0;
                while (true)
                {
                    using var content = new System.Net.Http.ByteArrayContent(bytes);
                    content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
                    resp = await http.PostAsync(url, content).ConfigureAwait(false);

                    if ((int)resp.StatusCode != 429 || attempt >= MaxRetries)
                        break;

                    // Honour Retry-After if present, otherwise use exponential back-off.
                    if (resp.Headers.RetryAfter?.Delta is { } delta)
                        retryDelayMs = (int)delta.TotalMilliseconds + 200;

                    Logger.Warning("AlbumArt", $"Export: 429 for '{fileName}', retrying in {retryDelayMs}ms (attempt {attempt + 1}/{MaxRetries})");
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
                    var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                    var reason = $"HTTP {(int)resp.StatusCode} for '{fileName}': {body.Trim()}";
                    Logger.Warning("AlbumArt", $"Export: {reason}");
                    if (failReasons.Count < 10) failReasons.Add(reason);
                    failed++;
                }
            }
            catch (Exception ex)
            {
                var reason = $"Exception for '{fileName}': {ex.Message}";
                Logger.Warning("AlbumArt", $"Export: {reason}");
                if (failReasons.Count < 10) failReasons.Add(reason);
                failed++;
            }

            await Task.Delay(InterRequestDelayMs).ConfigureAwait(false);
        }

        Logger.Info("AlbumArt", $"Export complete: sent={sent} skipped={skipped} failed={failed} total={files.Length}");
        TrySendResponse(ctx, 200, "application/json",
            JsonSerializer.Serialize(new { ok = true, sent, skipped, failed, total = files.Length, failSamples = failReasons }));
    }

    /// <summary>Fetches the Wikipedia introduction section for an artist and returns stripped HTML + page URL.</summary>
    private async Task HandleMusicWikiAsync(HttpListenerContext ctx)
    {
        var artist = (ctx.Request.QueryString["artist"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(artist))
        { TrySendResponse(ctx, 400, "text/plain", "missing artist"); return; }

        // Apply wiki.names mapping: translate folder-safe names to their Wikipedia equivalents (e.g. ACDC → AC/DC)
        artist = ResolveWikiArtistName(artist);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            var lang    = string.IsNullOrWhiteSpace(_config.WikiLanguage) ? "en" : _config.WikiLanguage.ToLowerInvariant().Trim();
            var encoded = Uri.EscapeDataString(artist);

            using var http = new System.Net.Http.HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("RemotePlay/1.0 (https://github.com/ebrprive-lgtm/RemotePlay)");
            http.Timeout = TimeSpan.FromSeconds(18);

            // If a non-English language is configured, try to resolve the article title in that language
            // via the English Wikipedia langlinks API, then fetch from the target wiki.
            var wikiHost    = "en.wikipedia.org";
            var articlePage = encoded; // default: use the artist name as the page title
            if (lang != "en")
            {
                var llUrl = $"https://en.wikipedia.org/w/api.php?action=query&titles={encoded}&prop=langlinks&lllang={lang}&redirects=1&format=json";
                try
                {
                    var llJson = await http.GetStringAsync(llUrl, cts.Token).ConfigureAwait(false);
                    using var llDoc = JsonDocument.Parse(llJson);
                    if (llDoc.RootElement.TryGetProperty("query", out var llQuery) &&
                        llQuery.TryGetProperty("pages", out var llPages))
                    {
                        foreach (var page in llPages.EnumerateObject())
                        {
                            if (page.Value.TryGetProperty("langlinks", out var ll) && ll.GetArrayLength() > 0)
                            {
                                var title = ll[0].TryGetProperty("*", out var t) ? t.GetString() : null;
                                if (!string.IsNullOrWhiteSpace(title))
                                {
                                    wikiHost    = $"{lang}.wikipedia.org";
                                    articlePage = Uri.EscapeDataString(title);
                                }
                            }
                            break;
                        }
                    }
                }
                catch { /* fall through to English */ }
            }

            var textApiUrl  = $"https://{wikiHost}/w/api.php?action=parse&page={articlePage}&prop=text&section=0&redirects=1&format=json";
            var imageApiUrl = $"https://{wikiHost}/w/api.php?action=query&titles={articlePage}&prop=pageimages&piprop=thumbnail&pithumbsize=500&redirects=1&format=json";
            var pageUrl     = $"https://{wikiHost}/wiki/{articlePage}";

            // Fetch text and image in parallel
            var textTask  = http.GetStringAsync(textApiUrl,  cts.Token);
            var imageTask = http.GetStringAsync(imageApiUrl, cts.Token);
            await Task.WhenAll(textTask, imageTask).ConfigureAwait(false);

            using var textDoc  = JsonDocument.Parse(textTask.Result);
            using var imageDoc = JsonDocument.Parse(imageTask.Result);

            if (!textDoc.RootElement.TryGetProperty("parse", out var parse))
            { TrySendResponse(ctx, 404, "text/plain", "not found"); return; }

            var html = parse.TryGetProperty("text", out var textEl) && textEl.TryGetProperty("*", out var starEl)
                ? starEl.GetString() ?? string.Empty
                : string.Empty;

            // Strip edit-section spans and hatnotes
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<span[^>]*class=""[^""]*mw-editsection[^""]*""[^>]*>.*?</span>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<[^>]*class=""[^""]*hatnote[^""]*""[^>]*>.*?</div>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);

            // Strip reference lists (reflist, references, mw-references-wrap)
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<div[^>]*class=""[^""]*(?:reflist|references|mw-references)[^""]*""[^>]*>.*?</div>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<ol[^>]*class=""[^""]*references[^""]*""[^>]*>.*?</ol>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);
            // Strip inline citation superscripts: <sup class="reference">...</sup>
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<sup[^>]*class=""[^""]*reference[^""]*""[^>]*>.*?</sup>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);

            // Strip all inline images/figures so the banner image we inject is not duplicated
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<figure[^>]*>.*?</figure>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);
            html = System.Text.RegularExpressions.Regex.Replace(html, @"<div[^>]*class=""[^""]*(?:thumb|tmbox|floatright|floatleft|infobox)[^""]*""[^>]*>.*?</div>", string.Empty,
                System.Text.RegularExpressions.RegexOptions.Singleline);

            // Extract thumbnail URL from pageimages response
            var imageUrl = string.Empty;
            if (imageDoc.RootElement.TryGetProperty("query", out var query) &&
                query.TryGetProperty("pages", out var pages))
            {
                foreach (var page in pages.EnumerateObject())
                {
                    if (page.Value.TryGetProperty("thumbnail", out var thumb) &&
                        thumb.TryGetProperty("source", out var src))
                    {
                        imageUrl = src.GetString() ?? string.Empty;
                    }
                    break;
                }
            }

            var result = JsonSerializer.Serialize(new { html, pageUrl, imageUrl });
            TrySendResponse(ctx, 200, "application/json", result);
        }
        catch (OperationCanceledException)
        { TrySendResponse(ctx, 504, "text/plain", "timeout"); }
        catch (Exception ex)
        { TrySendResponse(ctx, 502, "text/plain", ex.Message); }
    }

    /// <summary>Proxy-fetches album art from MusicBrainz/CAA. Cached in memory + on disk.</summary>
    private async Task HandleMusicAlbumArtAsync(HttpListenerContext ctx)
    {
        // One-time purge of zero-byte miss-sentinels written before the release-group fallback was added
        PurgeStaleAlbumArtMisses();

        var album  = (ctx.Request.QueryString["album"]  ?? string.Empty).Trim();
        var artist = (ctx.Request.QueryString["artist"] ?? string.Empty).Trim();

        if (string.IsNullOrWhiteSpace(album))
        { TrySendResponse(ctx, 400, "text/plain", "missing album"); return; }

        // Cap the wait time so a navigating-away client doesn't hold the queue open indefinitely.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = cts.Token;

        var cacheKey  = ComputeAlbumArtCacheKey(artist, album);
        var cacheFile = AlbumArtCacheFile(cacheKey);
        var enableMusicBrainz = _config.EnableMusicBrainzAlbumArtLookup;
        var enableDiscogs = _config.EnableDiscogsAlbumArtLookup;
        var discogsToken = _config.DiscogsToken;

        // 1. Fast path â€” in-memory cache
        await _albumArtLock.WaitAsync(ct).ConfigureAwait(false);
        bool hasCached = _albumArtCache.TryGetValue(cacheKey, out var cached);
        _albumArtLock.Release();

        if (hasCached)
        {
            if (cached is null)
            {
                // If album normalization now yields alternate candidates (e.g. "2016 - Klein geluk" → "Klein geluk"),
                // bypass old miss sentinels so the improved lookup logic can retry.
                var candidates = BuildAlbumLookupCandidates(artist, album);
                if (candidates.Count <= 1)
                {
                    TrySendResponse(ctx, 404, "text/plain", "not found");
                    return;
                }
                Logger.Detail("AlbumArt", $"Bypassing stale miss cache for '{artist} - {album}' due to normalized candidates");
            }
            else
            {
                ctx.Response.ContentType = "image/jpeg";
                ctx.Response.ContentLength64 = cached.Length;
                try
                {
                    await ctx.Response.OutputStream.WriteAsync(cached, ct).ConfigureAwait(false);
                    ctx.Response.OutputStream.Close();
                }
                catch (OperationCanceledException) { }
                catch (System.Net.HttpListenerException) { }  // client disconnected
                return;
            }
        }

        Logger.Detail("CoverDiag", $"AlbumArt lookup miss-cache: artist='{artist}' album='{album}' cacheKey='{cacheKey}' providers=MB:{enableMusicBrainz} Discogs:{enableDiscogs}");

        // 2. Disk cache â€” load without going to the network
        if (File.Exists(cacheFile))
        {
            try
            {
                var diskBytes = await File.ReadAllBytesAsync(cacheFile, ct).ConfigureAwait(false);
                if (diskBytes.Length > 0)
                {
                    // Validate the cached file is actually a JPEG.  Stale entries may contain
                    // a JSON body written by an older code path that sent the wrong Accept header
                    // to Cover Art Archive.  Delete and re-fetch from the network in that case.
                    if (diskBytes.Length < 3 || diskBytes[0] != 0xFF || diskBytes[1] != 0xD8 || diskBytes[2] != 0xFF)
                    {
                        Logger.Warning("AlbumArt", $"Disk cache '{Path.GetFileName(cacheFile)}' is not a valid JPEG ({diskBytes.Length} bytes), deleting for re-fetch");
                        try { File.Delete(cacheFile); } catch { }
                        // Fall through to network fetch below
                    }
                    else
                    {
                        await _albumArtLock.WaitAsync(ct).ConfigureAwait(false);
                        _albumArtCache[cacheKey] = diskBytes;
                        _albumArtLock.Release();
                        Logger.Detail("AlbumArt", $"Served from disk cache: '{cacheKey}'");
                        ctx.Response.ContentType = "image/jpeg";
                        ctx.Response.ContentLength64 = diskBytes.Length;
                        try
                        {
                            await ctx.Response.OutputStream.WriteAsync(diskBytes, ct).ConfigureAwait(false);
                            ctx.Response.OutputStream.Close();
                        }
                        catch (OperationCanceledException) { }
                        catch (System.Net.HttpListenerException) { }  // client disconnected
                        return;
                    }
                }
                else
                {
                    // Zero-byte file = persisted miss. If normalization now yields alternate titles,
                    // invalidate sentinel and allow a retry with normalized candidates.
                    var candidates = BuildAlbumLookupCandidates(artist, album);
                    if (candidates.Count <= 1)
                    {
                        await _albumArtLock.WaitAsync(ct).ConfigureAwait(false);
                        _albumArtCache[cacheKey] = null;
                        _albumArtLock.Release();
                        TrySendResponse(ctx, 404, "text/plain", "not found");
                        return;
                    }

                    try { File.Delete(cacheFile); } catch { }
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                Logger.Warning("AlbumArt", $"Failed to read disk cache '{cacheFile}': {ex.Message}");
            }
        }

        // 3. Fetch from MusicBrainz / Cover Art Archive.
        //    In-flight deduplication: if another request is already fetching this key, await its
        //    Task instead of firing a second network fetch.  This is the primary fix for the hang
        //    when many playlist cards load at the same time â€” only one outbound chain runs per key.
        Task<byte[]?> fetchTask;
        bool isOwner = false;
        await _albumArtLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_albumArtInflight.TryGetValue(cacheKey, out var existing))
            {
                fetchTask = existing;   // join the already-running fetch
            }
            else
            {
                fetchTask = FetchAndCacheAlbumArtAsync(artist, album, cacheKey, cacheFile, enableMusicBrainz, enableDiscogs, discogsToken);
                _albumArtInflight[cacheKey] = fetchTask;
                isOwner = true;
            }
        }
        finally
        {
            _albumArtLock.Release();
        }

        byte[]? imageBytes;
        try
        {
            imageBytes = await fetchTask.WaitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;  // client navigated away â€” drop silently
        }
        finally
        {
            // Owner cleans up the inflight entry once the task finishes
            if (isOwner)
            {
                await _albumArtLock.WaitAsync().ConfigureAwait(false);
                _albumArtInflight.Remove(cacheKey);
                _albumArtLock.Release();
            }
        }

        if (imageBytes is null) { TrySendResponse(ctx, 404, "text/plain", "not found"); return; }

        ctx.Response.ContentType = "image/jpeg";
        ctx.Response.ContentLength64 = imageBytes.Length;
        try
        {
            await ctx.Response.OutputStream.WriteAsync(imageBytes, ct).ConfigureAwait(false);
            ctx.Response.OutputStream.Close();
        }
        catch (OperationCanceledException) { }
        catch (System.Net.HttpListenerException) { }  // client disconnected
    }

    private void HandleMusicAlbumArtScanStatus(HttpListenerContext ctx)
    {
        var json = JsonSerializer.Serialize(GetM3uAlbumArtScanStatus());
        TrySendResponse(ctx, 200, "application/json; charset=utf-8", json);
    }

    private void HandleMusicAlbumArtScanStart(HttpListenerContext ctx)
    {
        var started = TryStartM3uAlbumArtScan();
        var payload = new
        {
            ok = true,
            started,
            status = GetM3uAlbumArtScanStatus(),
            message = started ? "M3U album-art scan started." : "M3U album-art scan is already running.",
        };
        var json = JsonSerializer.Serialize(payload);
        TrySendResponse(ctx, 200, "application/json; charset=utf-8", json);
    }

    private void HandleDiscogsImportStatus(HttpListenerContext ctx)
    {
        var json = JsonSerializer.Serialize(GetDiscogsImportStatus());
        TrySendResponse(ctx, 200, "application/json; charset=utf-8", json);
    }

    private void HandleDiscogsImportStart(HttpListenerContext ctx)
    {
        var sourcePath = (ctx.Request.QueryString["path"] ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            TrySendResponse(ctx, 400, "application/json; charset=utf-8", JsonSerializer.Serialize(new { ok = false, error = "Missing 'path' query parameter." }));
            return;
        }

        if (!File.Exists(sourcePath))
        {
            TrySendResponse(ctx, 404, "application/json; charset=utf-8", JsonSerializer.Serialize(new { ok = false, error = "Source file does not exist." }));
            return;
        }

        var started = TryStartDiscogsImport(sourcePath);
        var payload = new
        {
            ok = true,
            started,
            status = GetDiscogsImportStatus(),
            message = started ? "Discogs import started." : "Discogs import is already running.",
        };
        TrySendResponse(ctx, 200, "application/json; charset=utf-8", JsonSerializer.Serialize(payload));
    }

    /// <summary>
    /// Performs the actual MusicBrainz/CAA network fetch and persists the result to disk and
    /// in-memory cache.  Extracted so multiple concurrent requests for the same key can share
    /// a single Task via <c>_albumArtInflight</c>.
    /// </summary>
    private static async Task<byte[]?> FetchAndCacheAlbumArtAsync(
        string artist, string album, string cacheKey, string cacheFile,
        bool enableMusicBrainz, bool enableDiscogs, string? discogsToken,
        bool allowDiscogsApiFallback = true)
    {
        byte[]? imageBytes = null;
        bool fetchWasTransient = false;
        try
        {
            var albumCandidates = BuildAlbumLookupCandidates(artist, album);

            if (enableMusicBrainz)
            {
                foreach (var candidate in albumCandidates)
                {
                    imageBytes = await FetchAlbumArtFromMusicBrainzAsync(artist, candidate).ConfigureAwait(false);
                    if (imageBytes is not null) break;
                }
            }

            if (imageBytes is null && enableDiscogs)
            {
                var localDiscogsCandidates = LookupDiscogsCoverCandidatesFromLocalIndex(artist, albumCandidates);
                foreach (var coverUrl in localDiscogsCandidates)
                {
                    var resolvedCover = coverUrl;
                    if (resolvedCover.Contains("api.discogs.com/masters/", StringComparison.OrdinalIgnoreCase)
                        || resolvedCover.Contains("api.discogs.com/releases/", StringComparison.OrdinalIgnoreCase))
                    {
                        var resolved = await ResolveDiscogsCoverUrlFromResourceAsync(resolvedCover, discogsToken, default).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(resolved)) resolvedCover = resolved;
                    }

                    imageBytes = await TryFetchDiscogsCoverAsync(resolvedCover, artist, album, default).ConfigureAwait(false);
                    if (imageBytes is not null) break;
                }

                if (imageBytes is null && allowDiscogsApiFallback)
                {
                    foreach (var candidate in albumCandidates)
                    {
                        imageBytes = await FetchAlbumArtFromDiscogsAsync(artist, candidate, discogsToken, default).ConfigureAwait(false);
                        if (imageBytes is not null) break;
                    }
                }
                else if (imageBytes is null && !allowDiscogsApiFallback)
                {
                    Logger.Detail("AlbumArt", $"Discogs API fallback disabled for '{artist} - {album}' (scan mode). Using local index only.");
                }
            }

            if (imageBytes is null && !enableMusicBrainz && !enableDiscogs)
            {
                Logger.Detail("AlbumArt", "All online album-art providers are disabled by settings.");
            }
        }
        catch (AlbumArtTransientException ex)
        {
            Logger.Warning("AlbumArt", $"Fetch failed (transient) for '{artist} - {album}': {ex.Message}");
            fetchWasTransient = true;
        }
        catch (OperationCanceledException ex)
        {
            Logger.Warning("AlbumArt", $"Fetch timed out (transient) for '{artist} - {album}': {ex.Message}");
            fetchWasTransient = true;
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Fetch failed for '{artist} - {album}': {ex.Message}");
        }

        // Persist to disk
        //   image found        â†’ write bytes (positive hit)
        //   permanent miss     â†’ write 0-byte sentinel so we don't retry
        //   transient failure  â†’ don't write; allow retry on next request
        if (imageBytes is not null)
        {
            try
            {
                Directory.CreateDirectory(AlbumArtCacheDir);
                await File.WriteAllBytesAsync(cacheFile, imageBytes).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning("AlbumArt", $"Failed to write disk cache '{cacheFile}': {ex.Message}");
            }
        }
        else if (!fetchWasTransient)
        {
            try
            {
                Directory.CreateDirectory(AlbumArtCacheDir);
                await File.WriteAllBytesAsync(cacheFile, []).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Warning("AlbumArt", $"Failed to write miss sentinel '{cacheFile}': {ex.Message}");
            }
        }

        // Update in-memory cache (don't cache transient failures)
        if (!fetchWasTransient)
        {
            await _albumArtLock.WaitAsync().ConfigureAwait(false);
            _albumArtCache[cacheKey] = imageBytes;
            _albumArtLock.Release();
        }

        return imageBytes;
    }

    /// <summary>Thrown when the failure is transient (rate-limit/timeout) â€” must not be persisted as a miss sentinel.</summary>
    private sealed class AlbumArtTransientException(string message) : Exception(message) { }

    /// <summary>Enforces MusicBrainz 1-request-per-second policy before each HTTP call.</summary>
    private static async Task ThrottleMusicBrainzAsync(CancellationToken ct = default)
    {
        await _mbRateLimit.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now   = Environment.TickCount64;
            var delta = now - Interlocked.Read(ref _mbLastRequestTick);
            if (delta >= 0 && delta < 1100)
                await Task.Delay((int)(1100 - delta), ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _mbLastRequestTick, Environment.TickCount64);
        }
        finally
        {
            _mbRateLimit.Release();
        }
    }

    private static async Task ThrottleDiscogsAsync(CancellationToken ct = default)
    {
        await _discogsRateLimit.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var now = Environment.TickCount64;
            var delta = now - Interlocked.Read(ref _discogsLastRequestTick);
            if (delta >= 0 && delta < 1100)
                await Task.Delay((int)(1100 - delta), ct).ConfigureAwait(false);
            Interlocked.Exchange(ref _discogsLastRequestTick, Environment.TickCount64);
        }
        finally
        {
            _discogsRateLimit.Release();
        }
    }

    private static async Task<byte[]?> FetchAlbumArtFromMusicBrainzAsync(string artist, string album,
        CancellationToken ct = default)
    {
        // Step 1: Search MusicBrainz for matching releases (up to 5), including release-group ids
        var searchTerms = string.IsNullOrWhiteSpace(artist)
            ? Uri.EscapeDataString($"release:\"{album}\"")
            : Uri.EscapeDataString($"release:\"{album}\" AND artist:\"{artist}\"");
        if (string.IsNullOrWhiteSpace(artist))
            Logger.Detail("AlbumArt", $"Artist missing for '{album}', searching MB by release title only");

        var searchUrl = $"https://musicbrainz.org/ws/2/release/?query={searchTerms}&limit=5&fmt=json&inc=release-groups";
        Logger.Detail("AlbumArt", $"MusicBrainz search: {searchUrl}");

        await ThrottleMusicBrainzAsync(ct).ConfigureAwait(false);

        System.Net.Http.HttpResponseMessage searchResponse;
        try
        {
            searchResponse = await _albumArtHttpClient.GetAsync(searchUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new AlbumArtTransientException($"MB search request failed: {ex.Message}");
        }

        if ((int)searchResponse.StatusCode == 503 || (int)searchResponse.StatusCode == 429)
            throw new AlbumArtTransientException($"MB search returned {(int)searchResponse.StatusCode}");

        if (!searchResponse.IsSuccessStatusCode)
        {
            Logger.Detail("AlbumArt", $"MB search non-success {(int)searchResponse.StatusCode} for '{artist} - {album}'");
            return null;
        }

        var searchJson = await searchResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var (releaseIds, releaseGroupIds) = ExtractMusicBrainzIds(searchJson, artist);

        if (releaseIds.Count == 0 && releaseGroupIds.Count == 0)
        {
            Logger.Detail("AlbumArt", $"No MBID found for '{artist} - {album}'");
            return null;
        }
        Logger.Detail("AlbumArt", $"Found {releaseIds.Count} release(s) + {releaseGroupIds.Count} release-group(s) for '{artist} - {album}'");

        // Step 2a: Try each release MBID against Cover Art Archive
        var result = await TryCaaUrlsAsync(
            releaseIds.Select(id => $"https://coverartarchive.org/release/{id}/front-500"),
            artist, album, ct).ConfigureAwait(false);
        if (result is not null) return result;

        // Step 2b: Fall back to release-group CAA endpoint (covers the common case where
        //          individual releases have no art but the release group does)
        result = await TryCaaUrlsAsync(
            releaseGroupIds.Select(id => $"https://coverartarchive.org/release-group/{id}/front-500"),
            artist, album, ct).ConfigureAwait(false);
        if (result is not null) return result;

        // Step 3: Recording search â€” finds the parent album when the title is a single track,
        //         not an album/EP name.  E.g. "Three Drinks Behind" by George Strait exists as
        //         a single release with no CAA art, but the same recording appears on the album
        //         "Cowboys and Dreamers" which does have CAA art.
        result = await FetchAlbumArtViaRecordingSearchAsync(artist, album, ct).ConfigureAwait(false);
        if (result is not null) return result;

        Logger.Detail("AlbumArt", $"No CAA cover found for '{artist} - {album}'");
        return null;
    }

    /// <summary>
    /// Searches MusicBrainz by recording (track) name, collects the release-groups of every
    /// release the recording appears on, then tries Cover Art Archive on those groups.
    /// Results are ordered so Album release-groups are tried before EP, then Single.
    /// </summary>
    private static async Task<byte[]?> FetchAlbumArtViaRecordingSearchAsync(string artist, string trackName,
        CancellationToken ct = default)
    {
        var searchTerms = string.IsNullOrWhiteSpace(artist)
            ? Uri.EscapeDataString($"recording:\"{trackName}\"")
            : Uri.EscapeDataString($"recording:\"{trackName}\" AND artist:\"{artist}\"");

        var searchUrl = $"https://musicbrainz.org/ws/2/recording/?query={searchTerms}&limit=10&fmt=json&inc=releases+release-groups";
        Logger.Detail("AlbumArt", $"MB recording search: {searchUrl}");

        await ThrottleMusicBrainzAsync(ct).ConfigureAwait(false);

        System.Net.Http.HttpResponseMessage searchResponse;
        try
        {
            searchResponse = await _albumArtHttpClient.GetAsync(searchUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new AlbumArtTransientException($"MB recording search failed: {ex.Message}");
        }

        if ((int)searchResponse.StatusCode == 503 || (int)searchResponse.StatusCode == 429)
            throw new AlbumArtTransientException($"MB recording search returned {(int)searchResponse.StatusCode}");

        if (!searchResponse.IsSuccessStatusCode)
        {
            Logger.Detail("AlbumArt", $"MB recording search non-success {(int)searchResponse.StatusCode} for '{artist} - {trackName}'");
            return null;
        }

        var json = await searchResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var releaseGroupIds = ExtractReleaseGroupsFromRecordingSearch(json, artist);

        if (releaseGroupIds.Count == 0)
        {
            Logger.Detail("AlbumArt", $"No release-groups found via recording search for '{artist} - {trackName}'");
            return null;
        }

        Logger.Detail("AlbumArt", $"Recording search found {releaseGroupIds.Count} release-group(s) for '{artist} - {trackName}'");

        return await TryCaaUrlsAsync(
            releaseGroupIds.Select(id => $"https://coverartarchive.org/release-group/{id}/front-500"),
            artist, trackName, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses a MusicBrainz recording-search JSON response and returns release-group IDs
    /// ordered by primary-type preference: Album first, then EP, then others (e.g. Single).
    /// Duplicate release-group IDs are removed.
    /// Only recordings whose artist-credit approximately matches <paramref name="artist"/> are included.
    /// </summary>
    private static List<string> ExtractReleaseGroupsFromRecordingSearch(string json, string artist)
    {
        // MB JSON structure:
        // { "recordings": [ { "artist-credit": [...], "releases": [ { "id": "...", "release-group": { "id": "...", "primary-type": "Album" } } ] } ] }
        var seen    = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var albums  = new List<string>();
        var eps     = new List<string>();
        var others  = new List<string>();

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("recordings", out var recordings)) return albums;

            foreach (var recording in recordings.EnumerateArray())
            {
                // Skip recordings whose credited artist doesn't match the requested artist.
                if (!ReleaseArtistMatchesQuery(recording, artist)) continue;

                if (!recording.TryGetProperty("releases", out var releases)) continue;
                foreach (var release in releases.EnumerateArray())
                {
                    if (!release.TryGetProperty("release-group", out var rg)) continue;
                    if (!rg.TryGetProperty("id", out var idProp)) continue;
                    var rgId = idProp.GetString() ?? string.Empty;
                    if (string.IsNullOrEmpty(rgId) || !seen.Add(rgId)) continue;

                    var primaryType = rg.TryGetProperty("primary-type", out var pt)
                        ? (pt.GetString() ?? string.Empty)
                        : string.Empty;

                    if (string.Equals(primaryType, "Album", StringComparison.OrdinalIgnoreCase))
                        albums.Add(rgId);
                    else if (string.Equals(primaryType, "EP", StringComparison.OrdinalIgnoreCase))
                        eps.Add(rgId);
                    else
                        others.Add(rgId);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Failed to parse MB recording JSON: {ex.Message}");
        }

        // Prefer Album > EP > Single/other
        albums.AddRange(eps);
        albums.AddRange(others);
        return albums;
    }

    /// <summary>Tries a sequence of CAA URLs, returning the first successful image bytes.</summary>
    private static async Task<byte[]?> TryCaaUrlsAsync(IEnumerable<string> urls, string artist, string album,
        CancellationToken ct = default)
    {
        foreach (var coverUrl in urls)
        {
            Logger.Detail("AlbumArt", $"CAA fetch: {coverUrl}");

            System.Net.Http.HttpResponseMessage coverResponse;
            try
            {
                // Use a per-request Accept header so CAA returns the actual JPEG via
                // its redirect chain instead of a JSON metadata object.  The shared
                // HttpClient has Accept: application/json as its default (needed for
                // MusicBrainz API calls), which would make CAA serve JSON here.
                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, coverUrl);
                req.Headers.Accept.Clear();
                req.Headers.Accept.ParseAdd("image/jpeg, image/*;q=0.8");
                coverResponse = await _albumArtHttpClient.SendAsync(req, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                throw new AlbumArtTransientException($"CAA request failed: {ex.Message}");
            }

            if ((int)coverResponse.StatusCode == 503 || (int)coverResponse.StatusCode == 429)
                throw new AlbumArtTransientException($"CAA returned {(int)coverResponse.StatusCode}");

            if (coverResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                Logger.Detail("AlbumArt", $"CAA 404 for {coverUrl}, trying next");
                continue;
            }

            if (!coverResponse.IsSuccessStatusCode)
            {
                Logger.Detail("AlbumArt", $"CAA {(int)coverResponse.StatusCode} for {coverUrl}, trying next");
                continue;
            }

            var imageBytes = await coverResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
            if (imageBytes.Length > 3 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8 && imageBytes[2] == 0xFF)
            {
                Logger.Detail("AlbumArt", $"Got {imageBytes.Length} bytes for '{artist} - {album}' via {coverUrl}");
                return imageBytes;
            }

            if (imageBytes.Length > 0)
                Logger.Warning("AlbumArt", $"CAA response for {coverUrl} is not a JPEG ({imageBytes.Length} bytes); skipping");
        }
        return null;
    }

    private static List<string> LookupDiscogsCoverCandidatesFromLocalIndex(string artist, IEnumerable<string> albumCandidates)
    {
        var covers = new List<string>();
        if (!File.Exists(DiscogsIndexDbPath)) return covers;

        var artistNorm = NormalizeArtistName(artist);
        var albums = albumCandidates
            .Select(NormalizeArtistName)
            .Where(a => !string.IsNullOrWhiteSpace(a))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        if (albums.Length == 0) return covers;

        try
        {
            using var conn = new SqliteConnection($"Data Source={DiscogsIndexDbPath};Mode=ReadOnly;Cache=Shared;Pooling=False");
            conn.Open();

            foreach (var albumNorm in albums)
            {
                using var cmd = conn.CreateCommand();
                if (string.IsNullOrWhiteSpace(artistNorm))
                {
                    cmd.CommandText = @"SELECT image_url FROM discogs_master_art WHERE album_norm=$album ORDER BY year DESC LIMIT 6;";
                    cmd.Parameters.AddWithValue("$album", albumNorm);
                }
                else
                {
                    cmd.CommandText = @"
SELECT image_url FROM discogs_master_art
WHERE album_norm=$album AND (artist_norm=$artist OR artist_norm='')
ORDER BY CASE WHEN artist_norm=$artist THEN 0 ELSE 1 END, year DESC
LIMIT 6;";
                    cmd.Parameters.AddWithValue("$artist", artistNorm);
                    cmd.Parameters.AddWithValue("$album", albumNorm);
                }

                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var u = (reader.GetString(0) ?? string.Empty).Trim();
                    if (string.IsNullOrWhiteSpace(u)) continue;
                    if (!covers.Contains(u, StringComparer.OrdinalIgnoreCase)) covers.Add(u);
                }

                // Fallback to album-only candidates when artist-normalized match misses
                // (e.g., punctuation differences like "ACDC" vs "AC/DC" in imported data).
                if (covers.Count == 0 && !string.IsNullOrWhiteSpace(artistNorm))
                {
                    using var cmdAlbumOnly = conn.CreateCommand();
                    cmdAlbumOnly.CommandText = @"SELECT image_url FROM discogs_master_art WHERE album_norm=$album ORDER BY year DESC LIMIT 4;";
                    cmdAlbumOnly.Parameters.AddWithValue("$album", albumNorm);
                    using var readerAlbumOnly = cmdAlbumOnly.ExecuteReader();
                    while (readerAlbumOnly.Read())
                    {
                        var u = (readerAlbumOnly.GetString(0) ?? string.Empty).Trim();
                        if (string.IsNullOrWhiteSpace(u)) continue;
                        if (!covers.Contains(u, StringComparer.OrdinalIgnoreCase)) covers.Add(u);
                    }
                }

                if (covers.Count >= 12) break;
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Discogs local index lookup failed: {ex.Message}");
        }

        return covers;
    }

    private static async Task<byte[]?> FetchAlbumArtFromDiscogsAsync(string artist, string album, string? discogsToken, CancellationToken ct = default)
    {
        var query = string.IsNullOrWhiteSpace(artist) ? album : $"{artist} - {album}";
        if (string.IsNullOrWhiteSpace(query)) return null;

        var token = (discogsToken ?? string.Empty).Trim();
        var searchUrl = "https://api.discogs.com/database/search?per_page=25&q="
            + Uri.EscapeDataString(query)
            + (string.IsNullOrWhiteSpace(token) ? string.Empty : "&token=" + Uri.EscapeDataString(token));

        Logger.Detail("AlbumArt", $"Discogs search for '{artist} - {album}'" + (string.IsNullOrWhiteSpace(token) ? " (anonymous)" : " (token)"));

        await ThrottleDiscogsAsync(ct).ConfigureAwait(false);

        System.Net.Http.HttpResponseMessage searchResponse;
        try
        {
            searchResponse = await _albumArtHttpClient.GetAsync(searchUrl, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new AlbumArtTransientException($"Discogs search request failed: {ex.Message}");
        }

        if ((int)searchResponse.StatusCode == 503 || (int)searchResponse.StatusCode == 429)
            throw new AlbumArtTransientException($"Discogs search returned {(int)searchResponse.StatusCode}");

        if (!searchResponse.IsSuccessStatusCode)
        {
            Logger.Detail("AlbumArt", $"Discogs search non-success {(int)searchResponse.StatusCode} for '{artist} - {album}'");
            return null;
        }

        var searchJson = await searchResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        var candidates = ExtractDiscogsCoverCandidates(searchJson, artist, album);
        if (candidates.Count > 0)
        {
            foreach (var candidate in candidates)
            {
                var imageBytes = await TryFetchDiscogsCoverAsync(candidate, artist, album, ct).ConfigureAwait(false);
                if (imageBytes is not null) return imageBytes;
            }
        }

        // Some Discogs search hits have metadata but no direct cover_image/thumb on the result.
        // Fall back to resource details (release/master endpoint) and read images[] there.
        var resourceCandidates = ExtractDiscogsResourceCandidates(searchJson);
        foreach (var resourceUrl in resourceCandidates)
        {
            var resolvedCover = await ResolveDiscogsCoverUrlFromResourceAsync(resourceUrl, token, ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(resolvedCover)) continue;
            var imageBytes = await TryFetchDiscogsCoverAsync(resolvedCover, artist, album, ct).ConfigureAwait(false);
            if (imageBytes is not null) return imageBytes;
        }

        Logger.Detail("AlbumArt", $"Discogs found no usable cover candidates for '{artist} - {album}' (query='{query}')");
        Logger.Detail("AlbumArt", $"Discogs debug: {BuildDiscogsSearchDebugSummary(searchJson)}");
        return null;
    }

    private static string BuildDiscogsSearchDebugSummary(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return "results=0";

            var total = results.GetArrayLength();
            var samples = results.EnumerateArray().Take(5).Select(item =>
            {
                var type = item.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
                var title = item.TryGetProperty("title", out var tt) ? (tt.GetString() ?? "") : "";
                var hasCover = item.TryGetProperty("cover_image", out var cp) && !string.IsNullOrWhiteSpace(cp.GetString());
                var hasThumb = item.TryGetProperty("thumb", out var th) && !string.IsNullOrWhiteSpace(th.GetString());
                return $"[{type}] {title} (cover:{hasCover} thumb:{hasThumb})";
            }).ToArray();

            return $"results={total}; sample={string.Join(" | ", samples)}";
        }
        catch (Exception ex)
        {
            return $"debug-parse-failed: {ex.Message}";
        }
    }

    private static List<string> ExtractDiscogsResourceCandidates(string json)
    {
        var urls = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
                return urls;

            foreach (var item in results.EnumerateArray())
            {
                if (!item.TryGetProperty("resource_url", out var rp)) continue;
                var u = (rp.GetString() ?? string.Empty).Trim();
                if (string.IsNullOrWhiteSpace(u)) continue;
                if (!urls.Contains(u, StringComparer.OrdinalIgnoreCase)) urls.Add(u);
            }
        }
        catch { }
        return urls;
    }

    private static async Task<string?> ResolveDiscogsCoverUrlFromResourceAsync(string resourceUrl, string? discogsToken, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(resourceUrl)) return null;

        string url = resourceUrl;
        var token = (discogsToken ?? string.Empty).Trim();
        if (!string.IsNullOrWhiteSpace(token)
            && resourceUrl.StartsWith("https://api.discogs.com/", StringComparison.OrdinalIgnoreCase)
            && !resourceUrl.Contains("token=", StringComparison.OrdinalIgnoreCase))
        {
            url += (resourceUrl.Contains('?') ? "&" : "?") + "token=" + Uri.EscapeDataString(token);
        }

        await ThrottleDiscogsAsync(ct).ConfigureAwait(false);

        System.Net.Http.HttpResponseMessage resp;
        try
        {
            resp = await _albumArtHttpClient.GetAsync(url, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch { return null; }

        if (!resp.IsSuccessStatusCode) return null;

        try
        {
            var json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("images", out var images) || images.ValueKind != JsonValueKind.Array)
                return null;

            string? fallback = null;
            foreach (var img in images.EnumerateArray())
            {
                var uri = img.TryGetProperty("uri", out var up) ? (up.GetString() ?? string.Empty).Trim() : string.Empty;
                var uri150 = img.TryGetProperty("uri150", out var u150) ? (u150.GetString() ?? string.Empty).Trim() : string.Empty;
                var chosen = !string.IsNullOrWhiteSpace(uri) ? uri : uri150;
                if (string.IsNullOrWhiteSpace(chosen)) continue;

                var type = img.TryGetProperty("type", out var tp) ? (tp.GetString() ?? string.Empty) : string.Empty;
                if (string.Equals(type, "primary", StringComparison.OrdinalIgnoreCase)) return chosen;
                fallback ??= chosen;
            }

            return fallback;
        }
        catch
        {
            return null;
        }
    }

    private static List<string> ExtractDiscogsCoverCandidates(string json, string artist, string album)
    {
        static string NormalizeAlbumText(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return string.Empty;
            var normalized = value.Trim().ToLowerInvariant();
            normalized = Regex.Replace(normalized, "\\s+", " ");
            return normalized;
        }

        var artistKey = NormalizeArtistName(artist);
        var albumKey = NormalizeAlbumText(album);
        var ranked = new List<(string url, int score)>();

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out var results)) return [];

            foreach (var item in results.EnumerateArray())
            {
                var coverUrl = item.TryGetProperty("cover_image", out var coverProp)
                    ? coverProp.GetString() ?? string.Empty
                    : string.Empty;
                if (string.IsNullOrWhiteSpace(coverUrl) && item.TryGetProperty("thumb", out var thumbProp))
                    coverUrl = thumbProp.GetString() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(coverUrl)) continue;

                var title = item.TryGetProperty("title", out var titleProp)
                    ? titleProp.GetString() ?? string.Empty
                    : string.Empty;
                var type = item.TryGetProperty("type", out var typeProp)
                    ? typeProp.GetString() ?? string.Empty
                    : string.Empty;

                var titleKey = NormalizeAlbumText(title);
                var score = 0;
                if (!string.IsNullOrWhiteSpace(albumKey) && titleKey.Contains(albumKey, StringComparison.Ordinal)) score += 3;
                if (!string.IsNullOrWhiteSpace(artistKey) && NormalizeArtistName(title).Contains(artistKey, StringComparison.Ordinal)) score += 3;
                if (string.Equals(type, "release", StringComparison.OrdinalIgnoreCase)) score += 2;
                else if (string.Equals(type, "master", StringComparison.OrdinalIgnoreCase)) score += 1;

                ranked.Add((coverUrl, score));
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Failed to parse Discogs search JSON: {ex.Message}");
        }

        return ranked
            .OrderByDescending(x => x.score)
            .Select(x => x.url)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static async Task<byte[]?> TryFetchDiscogsCoverAsync(string coverUrl, string artist, string album, CancellationToken ct = default)
    {
        await ThrottleDiscogsAsync(ct).ConfigureAwait(false);

        System.Net.Http.HttpResponseMessage coverResponse;
        try
        {
            using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, coverUrl);
            req.Headers.Accept.Clear();
            req.Headers.Accept.ParseAdd("image/jpeg, image/*;q=0.8");
            coverResponse = await _albumArtHttpClient.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            throw new AlbumArtTransientException($"Discogs cover request failed: {ex.Message}");
        }

        if ((int)coverResponse.StatusCode == 503 || (int)coverResponse.StatusCode == 429)
            throw new AlbumArtTransientException($"Discogs cover returned {(int)coverResponse.StatusCode}");

        if (!coverResponse.IsSuccessStatusCode) return null;

        var imageBytes = await coverResponse.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (imageBytes.Length > 3 && imageBytes[0] == 0xFF && imageBytes[1] == 0xD8 && imageBytes[2] == 0xFF)
        {
            Logger.Detail("AlbumArt", $"Got {imageBytes.Length} bytes for '{artist} - {album}' via Discogs");
            return imageBytes;
        }

        if (imageBytes.Length > 0)
            Logger.Warning("AlbumArt", $"Discogs cover response is not a JPEG ({imageBytes.Length} bytes); skipping");

        return null;
    }

    private static List<string> BuildAlbumLookupCandidates(string artist, string album)
    {
        var candidates = new List<string>();

        static string Clean(string? value)
        {
            var v = (value ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(v)) return string.Empty;
            // Trim leading bullets/separators often present in UI display strings.
            v = Regex.Replace(v, "^[-•·▪◦–—:|]+\\s*", string.Empty, RegexOptions.CultureInvariant);
            v = Regex.Replace(v, "\\s+", " ", RegexOptions.CultureInvariant).Trim();
            return v;
        }

        static void Add(List<string> list, string? value)
        {
            var v = Clean(value);
            if (string.IsNullOrWhiteSpace(v)) return;
            if (!list.Any(x => string.Equals(x, v, StringComparison.OrdinalIgnoreCase)))
                list.Add(v);
        }

        var trimmed = Clean(album);
        Add(candidates, trimmed);

        // Drop leading "YYYY - " style prefixes.
        var noLeadingYear = Regex.Replace(trimmed, "^\\(?\\d{4}\\)?\\s*[-–—:]\\s*", string.Empty, RegexOptions.CultureInvariant);
        Add(candidates, noLeadingYear);

        // Drop trailing "(YYYY)" suffixes.
        var noTrailingYear = Regex.Replace(trimmed, "\\s*\\(\\d{4}\\)\\s*$", string.Empty, RegexOptions.CultureInvariant);
        Add(candidates, noTrailingYear);

        // Apply both year normalizations.
        var normalized = Regex.Replace(noLeadingYear, "\\s*\\(\\d{4}\\)\\s*$", string.Empty, RegexOptions.CultureInvariant);
        Add(candidates, normalized);

        // If album text already contains "Artist - Album", strip artist prefix.
        var artistNorm = NormalizeArtistName(artist);
        var albumNorm = NormalizeArtistName(trimmed);
        if (!string.IsNullOrWhiteSpace(artistNorm) && albumNorm.StartsWith(artistNorm + " - ", StringComparison.Ordinal))
        {
            Add(candidates, trimmed[(artistNorm.Length + 3)..]);
        }

        return candidates;
    }

    /// <summary>
    /// Normalizes an artist name for fuzzy comparison: trims, lowercases, strips a
    /// leading "the ", and removes diacritics so that "Andre Hazes" matches "André Hazes"
    /// and "The Beatles" matches "Beatles".
    /// </summary>
    private static string NormalizeArtistName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;
        var n = name.Trim().ToLowerInvariant();
        if (n.StartsWith("the ", StringComparison.Ordinal)) n = n[4..];
        // Strip diacritics: decompose to base + combining marks, discard the marks,
        // then recompose.  Mirrors the logic in ComputeAlbumArtCacheKey so the two
        // are always consistent.
        var decomposed = n.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark)
                sb.Append(ch);
        }
        return sb.ToString().Normalize(NormalizationForm.FormC);
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="pattern"/> appears inside
    /// <paramref name="text"/> as a complete sequence of words — bounded by the
    /// start/end of the string or a space character on each side.  Both strings
    /// must already be normalized (lowercased).  An empty pattern always returns
    /// <see langword="false"/>.
    /// </summary>
    private static bool IsContainedAsWholeWords(string text, string pattern)
    {
        if (pattern.Length == 0) return false;
        int idx = text.IndexOf(pattern, StringComparison.Ordinal);
        if (idx < 0) return false;
        bool startOk = idx == 0 || text[idx - 1] == ' ';
        bool endOk   = idx + pattern.Length == text.Length || text[idx + pattern.Length] == ' ';
        return startOk && endOk;
    }

    /// <summary>
    /// Yields every artist name (display name and sort-name) from a MusicBrainz
    /// <c>artist-credit</c> array attached to the given JSON element.
    /// </summary>
    private static IEnumerable<string> GetArtistNamesFromCredit(JsonElement element)
    {
        if (!element.TryGetProperty("artist-credit", out var credits)) yield break;
        foreach (var credit in credits.EnumerateArray())
        {
            if (credit.TryGetProperty("artist", out var artist))
            {
                if (artist.TryGetProperty("name", out var n) && n.GetString() is { Length: > 0 } nm)
                    yield return nm;
                if (artist.TryGetProperty("sort-name", out var sn) && sn.GetString() is { Length: > 0 } snm)
                    yield return snm;
            }
            // MB sometimes exposes a display-name override directly on the credit
            if (credit.TryGetProperty("name", out var cn) && cn.GetString() is { Length: > 0 } cnm)
                yield return cnm;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> if any artist in the <c>artist-credit</c> array of
    /// <paramref name="element"/> approximately matches <paramref name="requestedArtist"/>.
    /// When <paramref name="requestedArtist"/> is empty the method always returns true
    /// (no filter applied).  Matching is case-insensitive and strips "the " prefixes.
    /// Containment is only accepted when the shorter name is at least 4 characters and
    /// appears at a word boundary, so short names like "Air" (3 chars) no longer
    /// falsely match "Air Supply", while "George Strait" still matches
    /// "George Strait &amp; The Ace In The Hole Band".
    /// </summary>
    private static bool ReleaseArtistMatchesQuery(JsonElement element, string requestedArtist)
    {
        if (string.IsNullOrWhiteSpace(requestedArtist)) return true;
        var normalized = NormalizeArtistName(requestedArtist);
        foreach (var creditedName in GetArtistNamesFromCredit(element))
        {
            var n = NormalizeArtistName(creditedName);
            Logger.Detail("CoverDiag", $"ArtistMatch: normalized-requested='{normalized}' normalized-credited='{n}' (raw='{creditedName}')");
            if (n == normalized) return true;
            // Word-boundary containment with a minimum-length guard prevents short names
            // (e.g. "Air", 3 chars) from falsely matching longer unrelated ones
            // (e.g. "Air Supply") while still allowing "george strait" to match
            // "george strait & the ace in the hole band".
            if (normalized.Length >= 4 && IsContainedAsWholeWords(n, normalized)) return true;
            if (n.Length >= 4 && IsContainedAsWholeWords(normalized, n)) return true;
        }
        return false;
    }

    /// <summary>
    /// Parses a MusicBrainz release-search JSON response and returns
    /// (releaseIds, releaseGroupIds) â€" both in result order, deduplicated.
    /// Only releases whose artist-credit approximately matches <paramref name="artist"/> are included.
    /// </summary>
    private static (List<string> ReleaseIds, List<string> ReleaseGroupIds) ExtractMusicBrainzIds(string json, string artist)
    {
        // MB JSON structure (simplified):
        // { "releases": [ { "id": "<release-mbid>", "artist-credit": [...], "release-group": { "id": "<rg-mbid>" }, ... } ] }
        var releaseIds      = new List<string>();
        var releaseGroupIds = new List<string>();
        var seenRg          = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("releases", out var releases)) return (releaseIds, releaseGroupIds);

            foreach (var release in releases.EnumerateArray())
            {
                var releaseTitle  = release.TryGetProperty("title",  out var tp)  ? tp.GetString()  : "?";
                var releaseScore  = release.TryGetProperty("score",  out var sp)  ? sp.GetInt32()   : -1;
                var creditedNames = string.Join(", ", GetArtistNamesFromCredit(release));
                var passed = ReleaseArtistMatchesQuery(release, artist);
                Logger.Detail("CoverDiag", $"MB release: score={releaseScore} title='{releaseTitle}' credited='{creditedNames}' requested='{artist}' → {(passed ? "ACCEPTED" : "REJECTED")}");
                if (!passed) continue;

                if (release.TryGetProperty("id", out var idProp))
                    releaseIds.Add(idProp.GetString() ?? string.Empty);

                if (release.TryGetProperty("release-group", out var rg) &&
                    rg.TryGetProperty("id", out var rgId))
                {
                    var rgIdStr = rgId.GetString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(rgIdStr) && seenRg.Add(rgIdStr))
                        releaseGroupIds.Add(rgIdStr);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warning("AlbumArt", $"Failed to parse MB JSON: {ex.Message}");
        }

        releaseIds.RemoveAll(string.IsNullOrEmpty);
        return (releaseIds, releaseGroupIds);
    }

    /// <summary>
    /// Reads <c>wiki.names</c> from the app data directory and returns the mapped Wikipedia
    /// display name for <paramref name="artist"/>, or the original name if no mapping exists.
    /// Each non-blank, non-comment line must be in <c>KEY=VALUE</c> format (case-insensitive key match).
    /// </summary>
    private static string ResolveWikiArtistName(string artist)
    {
        var path = AppPaths.WikiNamesFile;
        if (!File.Exists(path)) return artist;

        try
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;

                var eq = line.IndexOf('=');
                if (eq <= 0) continue;

                var key   = line[..eq].Trim();
                var value = line[(eq + 1)..].Trim();

                if (string.Equals(key, artist, StringComparison.OrdinalIgnoreCase) && value.Length > 0)
                    return value;
            }
        }
        catch
        {
            // Best-effort: if the file can't be read, fall back to the original name.
        }

        return artist;
    }

}
