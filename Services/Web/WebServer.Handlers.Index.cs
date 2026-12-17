using System.IO;
using System.Net;
using System.Diagnostics;

namespace RemotePlay;

// Background library and music index refresh management.

internal sealed partial class WebServer
{
    private void RefreshLibraryIndexIfIdle()
    {
        DateTimeOffset? lastIndexRefreshUtc;
        lock (_libraryIndexGate)
        {
            if (_isIndexing)
                return;
            lastIndexRefreshUtc = _lastIndexRefreshUtc;
        }

        var nowLocal = DateTimeOffset.Now;
        var lastRequestUtc = new DateTimeOffset(
            Interlocked.Read(ref _lastRequestUtcTicks),
            TimeSpan.Zero);
        if (!IsAutomaticLibraryScanDue(nowLocal, lastRequestUtc, lastIndexRefreshUtc))
            return;

        if (_browserLocalPlaying || _callbacks.GetStatus().IsPlaying)
            return;

        Logger.Info("Scheduled overnight library scan starting after 30 minutes idle.");
        StartLibraryIndexRefresh(force: true);
    }

    internal static bool IsAutomaticLibraryScanDue(
        DateTimeOffset nowLocal,
        DateTimeOffset lastRequestUtc,
        DateTimeOffset? lastIndexRefreshUtc)
    {
        var timeOfDay = nowLocal.TimeOfDay;
        if (timeOfDay < TimeSpan.FromHours(2)
            || timeOfDay >= TimeSpan.FromHours(6)
            || nowLocal - lastRequestUtc < TimeSpan.FromMinutes(30))
        {
            return false;
        }

        if (lastIndexRefreshUtc is not { } lastRefresh)
            return true;

        var lastRefreshLocal = lastRefresh.ToOffset(nowLocal.Offset);
        return lastRefreshLocal.Date != nowLocal.Date
            || lastRefreshLocal.TimeOfDay < TimeSpan.FromHours(2)
            || lastRefreshLocal.TimeOfDay >= TimeSpan.FromHours(6);
    }

    private void StartLibraryIndexRefresh(bool force)
    {
        lock (_libraryIndexGate)
        {
            if (_isIndexing)
            {
                Logger.Info($"Library index refresh skipped; already indexing (force={force})");
                return;
            }

            if (!force && HasFreshLibraryIndex())
            {
                Logger.Info($"Library index refresh skipped; cache is fresh ({_libraryIndex.Length} videos)");
                return;
            }

            _isIndexing = true;
            _scanStartedUtc = DateTimeOffset.UtcNow;
            Interlocked.Exchange(ref _libraryScanDurationMs, -1);
            _scannedFiles = 0;
            _scannedFolders = 0;
            _lastScanError = string.Empty;
            Logger.Info($"Library index refresh starting (force={force}, cached={_libraryIndex.Length})");
        }

        var scanStartedTimestamp = Stopwatch.GetTimestamp();
        Task.Run(() =>
        {
            try
            {
                NetworkShareHelper.EnsureConnected(_config.AllResolvedMoviesPaths, _config.NetworkShareCredentials);

                var allFiles = new List<LibraryFile>();
                _libraryTargetLookupCache.Clear();

                foreach (var root in _config.AllResolvedMoviesPaths)
                {
                    if (!Directory.Exists(root))
                    {
                        Logger.Info($"Movie library root not found, skipping: {root}");
                        continue;
                    }

                    _libraryTargetLookupCache.WarmUp(root);
                    var rootFiles = EnumerateLibraryVideoFiles(root, _hiddenFolderNames, () => Interlocked.Increment(ref _scannedFolders))
                        .Select(f =>
                        {
                            Interlocked.Increment(ref _scannedFiles);
                            return f;
                        })
                        .ToArray();

                    var videoFiles = rootFiles
                        .Where(f => WebPathHelpers.IsVideoFile(f, _videoExtensions))
                        .Select(f => BuildLibraryFile(root, f));

                    var linkFiles = rootFiles
                        .Where(RplinkHelper.IsRplinkFile)
                        .Select(f => BuildLibraryFileForLink(root, f, _libraryTargetLookupCache))
                        .Where(f => f is not null)
                        .Select(f => f!);

                    var folderLinkFiles = rootFiles
                        .Where(RplinkHelper.IsRplinkFile)
                        .SelectMany(f =>
                        {
                            var items = BuildLibraryFilesForFolderLink(root, f, _libraryTargetLookupCache).ToList();
                            if (items.Count > 0)
                                Interlocked.Add(ref _scannedFiles, items.Count);
                            return items;
                        });

                    allFiles.AddRange(videoFiles.Concat(linkFiles).Concat(folderLinkFiles));
                }

                if (allFiles.Count == 0 && _config.AllResolvedMoviesPaths.Length == 0)
                {
                    _libraryIndex = [];
                    _lastIndexRefreshUtc = DateTimeOffset.UtcNow;
                    return;
                }

                var files = allFiles
                    // deduplicate: prefer the link entry over a plain entry for the same real path
                    .GroupBy(f => f.FilePath, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.OrderByDescending(f => f.IsLink).First())
                    .OrderBy(f => f.SearchText, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                _libraryIndex = files;
                _lastIndexRefreshUtc = DateTimeOffset.UtcNow;
                SaveLibraryIndexCache();
                Logger.Detail($"Library index refreshed: {files.Length} videos across {_config.AllResolvedMoviesPaths.Length} root(s)");
            }
            catch (Exception ex)
            {
                _lastScanError = ex.Message;
                Logger.Error("Library index refresh failed", ex);
            }
            finally
            {
                var scanDurationMs = (long)Stopwatch.GetElapsedTime(scanStartedTimestamp).TotalMilliseconds;
                Interlocked.Exchange(ref _libraryScanDurationMs, scanDurationMs);
                Logger.Detail($"Library index refresh finished in {scanDurationMs} ms");
                lock (_libraryIndexGate)
                    _isIndexing = false;
            }
        });
    }

    private bool StartBrowseCatalogBuild(bool queueIfRunning = false)
    {
        lock (_browseCatalogBuildGate)
            {
                if (_browseCatalogBuildState.IsRunning)
                {
                    _browseCatalogBuildPending |= queueIfRunning;
                    return false;
                }

                var startedUtc = DateTimeOffset.UtcNow;
                _browseCatalogBuildState = new BrowseCatalogBuildState(
                    IsRunning: true,
                    StartedUtc: startedUtc,
                    LastProgressUtc: startedUtc);
                _browseCatalogBuildPending = false;
            }

        _ = Task.Run(BuildBrowseCatalog);
        return true;
    }

    private object GetBrowseCatalogBuildStatus()
        {
            lock (_browseCatalogBuildGate)
            {
                var state = _browseCatalogBuildState;
                return new
                {
                    isRunning = state.IsRunning,
                    foldersScanned = state.FoldersScanned,
                    entriesIndexed = state.EntriesIndexed,
                    currentPath = state.CurrentPath,
                    currentFolderEntriesRead = state.CurrentFolderEntriesRead,
                    currentItem = state.CurrentItem,
                    currentPathStartedUtc = state.CurrentPathStartedUtc,
                    lastProgressUtc = state.LastProgressUtc,
                    startedUtc = state.StartedUtc,
                    completedUtc = state.CompletedUtc,
                    lastError = state.LastError,
                    hasCatalog = _browseCatalog.Value.HasCatalog,
                };
            }
    }

    private void BuildBrowseCatalog()
    {
            var scannedFolders = 0;
            var indexedEntries = 0;
            try
            {
                NetworkShareHelper.EnsureConnected(_config.AllResolvedMoviesPaths, _config.NetworkShareCredentials);
                var scopes = ResolveBrowseCatalogScopes();
                var existingScopes = scopes.Where(scope => scope.Exists).ToArray();
                var catalog = _browseCatalog.Value;
                if (scopes.Length == 0 || (existingScopes.Length == 0 && !catalog.HasCatalog))
                    throw new DirectoryNotFoundException("No Genres or Actors folders were found under the configured movie roots.");

                using var rebuild = catalog.BeginRebuild();
                var visitedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var scope in existingScopes)
                {
                    IndexBrowseCatalogTree(
                        scope.LibraryRoot,
                        scope.Path,
                        rebuild,
                        visitedDirectories,
                        ref scannedFolders,
                        ref indexedEntries);
                }

                rebuild.Commit();
                Logger.Info(
                    "BrowseCatalog",
                    $"Bulk browse catalog build completed: scopes={existingScopes.Length}/{scopes.Length}, "
                        + $"folders={scannedFolders}, entries={indexedEntries}.");
                lock (_browseCatalogBuildGate)
                {
                    _browseCatalogBuildState = _browseCatalogBuildState with
                    {
                        IsRunning = false,
                        FoldersScanned = scannedFolders,
                        EntriesIndexed = indexedEntries,
                        CurrentPath = string.Empty,
                        CurrentFolderEntriesRead = 0,
                        CurrentItem = string.Empty,
                        CurrentPathStartedUtc = null,
                        LastProgressUtc = DateTimeOffset.UtcNow,
                        CompletedUtc = DateTimeOffset.UtcNow,
                        LastError = string.Empty,
                    };
                }
            }
            catch (Exception ex)
            {
                Logger.Error("BrowseCatalog", "Bulk browse catalog build failed; the previous catalog was retained.", ex);
                lock (_browseCatalogBuildGate)
                {
                    _browseCatalogBuildState = _browseCatalogBuildState with
                    {
                        IsRunning = false,
                        FoldersScanned = scannedFolders,
                        EntriesIndexed = indexedEntries,
                        CurrentPath = string.Empty,
                        CurrentFolderEntriesRead = 0,
                        CurrentItem = string.Empty,
                        CurrentPathStartedUtc = null,
                        LastProgressUtc = DateTimeOffset.UtcNow,
                        CompletedUtc = DateTimeOffset.UtcNow,
                        LastError = ex.Message,
                    };
                }
            }
            finally
            {
                lock (_browseCatalogBuildGate)
                {
                    if (_browseCatalogBuildPending)
                    {
                        _browseCatalogBuildPending = false;
                        _browseCatalogWatcherTimer.Change(TimeSpan.FromSeconds(5), Timeout.InfiniteTimeSpan);
                    }
                }
            }
    }

    private (string Path, string LibraryRoot, bool Exists)[] ResolveBrowseCatalogScopes()
    {
            var scopes = new Dictionary<string, (string LibraryRoot, bool Exists)>(StringComparer.OrdinalIgnoreCase);
            foreach (var configuredRoot in _config.AllResolvedMoviesPaths)
            {
                var normalizedRoot = Path.GetFullPath(configuredRoot);
                if (!Directory.Exists(normalizedRoot))
                    continue;

                var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(normalizedRoot));
                var libraryRoot = string.Equals(rootName, "Genres", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rootName, "Actors", StringComparison.OrdinalIgnoreCase)
                    ? Directory.GetParent(normalizedRoot)?.FullName ?? normalizedRoot
                    : normalizedRoot;
                var childNames = Directory.EnumerateDirectories(normalizedRoot)
                    .Select(Path.GetFileName)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var folderName in new[] { "Genres", "Actors" })
                {
                    var isRoot = string.Equals(rootName, folderName, StringComparison.OrdinalIgnoreCase);
                    var candidate = isRoot ? normalizedRoot : Path.Combine(normalizedRoot, folderName);
                    var exists = isRoot || childNames.Contains(folderName);
                    var fullPath = Path.GetFullPath(candidate);
                    if (!scopes.TryGetValue(fullPath, out var previous) || exists)
                        scopes[fullPath] = (libraryRoot, exists || previous.Exists);
                }
            }

            return scopes
                .OrderBy(scope => scope.Key, StringComparer.OrdinalIgnoreCase)
                .Select(scope => (Path: scope.Key, scope.Value.LibraryRoot, scope.Value.Exists))
                .ToArray();
    }

    private void IndexBrowseCatalogTree(
        string libraryRoot,
        string firstDirectory,
        BrowseCatalog.Rebuild rebuild,
        HashSet<string> visitedDirectories,
        ref int scannedFolders,
        ref int indexedEntries)
    {
            var pending = new Stack<string>();
            pending.Push(firstDirectory);
            var naturalComparer = _naturalComparer;

            while (pending.Count > 0)
            {
                var directory = pending.Pop();
                var normalizedDirectory = Path.GetFullPath(directory);
                if (!visitedDirectories.Add(normalizedDirectory))
                    continue;

                var currentPathStartedUtc = DateTimeOffset.UtcNow;
                var currentFolderEntriesRead = 0;
                UpdateBrowseCatalogBuildProgress(
                    scannedFolders,
                    indexedEntries,
                    directory,
                    currentFolderEntriesRead,
                    string.Empty,
                    currentPathStartedUtc);

                var visibleFolders = new List<BrowseCatalogEntry>();
                foreach (var childDirectory in Directory.EnumerateDirectories(directory))
                {
                    currentFolderEntriesRead++;
                    var folderName = Path.GetFileName(childDirectory);
                    if (_hiddenFolderNames.Contains(folderName) || folderName.StartsWith('@'))
                    {
                        if (currentFolderEntriesRead % 25 == 0)
                        {
                            UpdateBrowseCatalogBuildProgress(
                                scannedFolders,
                                indexedEntries,
                                directory,
                                currentFolderEntriesRead,
                                folderName,
                                currentPathStartedUtc);
                        }
                        continue;
                    }

                    visibleFolders.Add(new BrowseCatalogEntry(
                        BrowseCatalogEntryKind.Folder,
                        folderName,
                        childDirectory));
                    pending.Push(childDirectory);
                    if (currentFolderEntriesRead % 25 == 0)
                    {
                        UpdateBrowseCatalogBuildProgress(
                            scannedFolders,
                            indexedEntries,
                            directory,
                            currentFolderEntriesRead,
                            folderName,
                            currentPathStartedUtc);
                    }
                }

                var files = new List<BrowseCatalogEntry>();
                foreach (var file in Directory.EnumerateFiles(directory))
                {
                    currentFolderEntriesRead++;
                    var fileName = Path.GetFileNameWithoutExtension(file);
                    if (RplinkHelper.IsRplinkFile(file)
                        || currentFolderEntriesRead % 25 == 0)
                    {
                        UpdateBrowseCatalogBuildProgress(
                            scannedFolders,
                            indexedEntries,
                            directory,
                            currentFolderEntriesRead,
                            Path.GetFileName(file),
                            currentPathStartedUtc);
                    }

                    if (WebPathHelpers.IsVideoFile(file, _videoExtensions))
                    {
                        files.Add(new BrowseCatalogEntry(
                            BrowseCatalogEntryKind.File,
                            fileName,
                            file,
                            SizeBytes: TryGetFileSize(new FileInfo(file))));
                        continue;
                    }

                    if (!RplinkHelper.IsRplinkFile(file))
                        continue;

                    var inspection = RplinkHelper.InspectTarget(file, _libraryTargetLookupCache, libraryRoot);
                    if (inspection.Status != RplinkHelper.RplinkTargetStatus.Resolved
                        || inspection.ResolvedTarget is not { } targetPath)
                        continue;

                    if (Directory.Exists(targetPath))
                    {
                        visibleFolders.Add(new BrowseCatalogEntry(
                            BrowseCatalogEntryKind.Folder,
                            fileName,
                            targetPath,
                            IsLink: true,
                            LinkSourcePath: file,
                            VirtualPath: Path.Combine(directory, fileName)));
                        if (WebPathHelpers.IsUnderRoot(targetPath, _config.ResolvedMoviesPath))
                            pending.Push(targetPath);
                        continue;
                    }

                    files.Add(new BrowseCatalogEntry(
                        BrowseCatalogEntryKind.File,
                        fileName,
                        targetPath,
                        IsLink: true,
                        LinkSourcePath: file,
                        SizeBytes: TryGetFileSize(new FileInfo(targetPath))));
                }

                var orderedEntries = visibleFolders
                    .OrderBy(entry => entry.Name, naturalComparer)
                    .Concat(files.OrderBy(entry => entry.Name, naturalComparer))
                    .ToArray();
                rebuild.ReplaceDirectory(directory, orderedEntries);
                scannedFolders++;
                indexedEntries += orderedEntries.Length;
            }
    }

    private void UpdateBrowseCatalogBuildProgress(
        int scannedFolders,
        int indexedEntries,
        string currentPath,
        int currentFolderEntriesRead,
        string currentItem,
        DateTimeOffset currentPathStartedUtc)
    {
            lock (_browseCatalogBuildGate)
            {
                _browseCatalogBuildState = _browseCatalogBuildState with
                {
                    FoldersScanned = scannedFolders,
                    EntriesIndexed = indexedEntries,
                    CurrentPath = currentPath,
                    CurrentFolderEntriesRead = currentFolderEntriesRead,
                    CurrentItem = currentItem,
                    CurrentPathStartedUtc = currentPathStartedUtc,
                    LastProgressUtc = DateTimeOffset.UtcNow,
                };
            }
    }

    // How long a persisted music index is considered fresh before a background re-scan is run.
    private static readonly TimeSpan MusicIndexMaxAge = TimeSpan.FromHours(24);

    /// <summary>
    /// Called on startup. If a recent cache was loaded, defers the full re-scan by a short
    /// warm-up period so the app is immediately usable; the background scan still runs to pick
    /// up any files added since the cache was written. If no cache (or it is stale), scans now.
    /// </summary>
    private void StartMusicIndexRefreshIfNeeded()
    {
        DateTimeOffset? lastRefresh;
        int cachedCount;
        lock (_musicIndexGate)
        {
            lastRefresh = _lastMusicIndexRefreshUtc;
            cachedCount = _musicIndex.Length;
        }

        if (lastRefresh.HasValue && cachedCount > 0 && DateTimeOffset.UtcNow - lastRefresh.Value < MusicIndexMaxAge)
        {
            Logger.Info($"Music index cache is fresh ({cachedCount} tracks, age {(DateTimeOffset.UtcNow - lastRefresh.Value).TotalMinutes:F0} min). " +
                        "Background re-scan deferred by 60 s.");
            // Give the app 60 seconds to fully start before doing the verify scan in the background.
            Task.Delay(TimeSpan.FromSeconds(60)).ContinueWith(_ => StartMusicIndexRefresh());
        }
        else
        {
            Logger.Info(cachedCount == 0
                ? "No music index cache found â€” starting full scan."
                : $"Music index cache is stale ({cachedCount} tracks) â€” starting full scan.");
            StartMusicIndexRefresh();
        }
    }

    /// <summary>
    /// Rebuilds only the M3U/M3U8 index without re-scanning audio files.
    /// Called on startup when the music track cache is already loaded from disk
    /// so that dynamic-folder include/exclude filtering works immediately.
    /// </summary>
    private void StartM3uIndexRefresh()
    {
        Task.Run(() =>
        {
            try
            {
                var scanRoot = _config.ResolvedMusicPath;
                Logger.Info($"M3U index: starting background scan of '{scanRoot}'");
                var m3uAudioExtSet = new HashSet<string>(_musicExtensions, StringComparer.OrdinalIgnoreCase);
                var newM3uIndex = MusicScanner.ScanM3uFiles(
                    scanRoot,
                    audioExtensions: m3uAudioExtSet,
                    ignoredFolderNames: _hiddenFolderNames);
                foreach (var additionalRoot in _config.AllResolvedMusicPaths.Skip(1))
                {
                    if (!Directory.Exists(additionalRoot)) continue;
                    var extra = MusicScanner.ScanM3uFiles(additionalRoot, m3uAudioExtSet, _hiddenFolderNames);
                    Logger.Info($"M3U index: additional root '{additionalRoot}' found {extra.Count} playlist(s)");
                    foreach (var kv in extra) newM3uIndex[kv.Key] = kv.Value;
                }
                // Log sample paths so path/separator issues are visible in logs
                int n = 0;
                foreach (var key in newM3uIndex.Keys)
                {
                    Logger.Info($"M3U index sample [{n}]: '{key}' ({newM3uIndex[key].TrackPaths.Length} track(s))");
                    if (++n >= 5) break;
                }
                var yearHints = BuildM3uTrackYearHints(newM3uIndex);
                var albumHints = BuildM3uTrackAlbumHints(newM3uIndex);
                lock (_musicIndexGate)
                {
                    _m3uIndex = newM3uIndex;
                    _m3uTrackYearHints = yearHints;
                    _m3uTrackAlbumHints = albumHints;
                }
                Logger.Info($"M3U index: indexed {newM3uIndex.Count} playlist(s) total with {yearHints.Count} track-year hint(s) and {albumHints.Count} track-album hint(s)");
                SaveM3uIndexCache();
            }
            catch (Exception ex)
            {
                Logger.Warning("M3uIndexRefresh", $"M3U scan failed: {ex.Message}");
            }
        });
    }

        private void StartMusicIndexRefresh()
    {
        CancellationTokenSource cts;
        MusicScanJob job;
        lock (_musicIndexGate)
        {
            if (_isMusicIndexing)
                _musicScanCts?.Cancel();

            _musicScanCts?.Dispose();
            cts = _musicScanCts = new CancellationTokenSource(TimeSpan.FromMinutes(30));
            job = _activeMusicScanJob = new MusicScanJob(_config.ResolvedMusicPath);
            _isMusicIndexing = true;
            _musicScanProgress = 0;
            _musicScanFolder = string.Empty;
            _lastMusicScanError = string.Empty;
        }

        Task.Run(() =>
        {
            try
            {
                NetworkShareHelper.EnsureConnected(_config.AllResolvedMusicPaths, _config.NetworkShareCredentials);

                // Accumulate all files; merge each folder's batch into the live index as it arrives
                var allFiles = new List<MusicFile>();

                var progress = new Progress<int>(count =>
                {
                    lock (_musicIndexGate)
                        _musicScanProgress = count;
                });

                void onFolder(string folder)
                {
                    lock (_musicIndexGate)
                        _musicScanFolder = folder;
                }

                void onFolderComplete(IReadOnlyList<MusicFile> batch)
                {
                    allFiles.AddRange(batch);
                    // Update the live index after every folder so browse requests
                    // immediately see the newly indexed tracks.
                    var snapshot = allFiles.ToArray();
                    Array.Sort(snapshot, (a, b) =>
                        string.Compare(a.FullPath, b.FullPath, StringComparison.OrdinalIgnoreCase));
                    lock (_musicIndexGate)
                        _musicIndex = snapshot;
                }

                // Scan the primary root with the live-prioritisable job, then scan
                // any additional roots with simple independent jobs.
                MusicScanner.Scan(job, _musicExtensions, onFolderComplete, onFolder, progress, cts.Token, _hiddenFolderNames);

                foreach (var additionalRoot in _config.AllResolvedMusicPaths.Skip(1))
                {
                    if (cts.Token.IsCancellationRequested) break;
                    if (!Directory.Exists(additionalRoot)) continue;

                    Logger.Info($"Music scan: starting additional root '{additionalRoot}'");
                    var additionalJob = new MusicScanJob(additionalRoot);
                    MusicScanner.Scan(additionalJob, _musicExtensions, onFolderComplete, onFolder, progress, cts.Token, _hiddenFolderNames);
                }

                // â”€â”€ M3U index pass â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
                // Build the in-memory M3U index so dynamic-folder expand never reads from
                // disk at expand time. Done while _isMusicIndexing is still true so callers
                // don't start using the index prematurely.
                Logger.Info("Music scan: indexing M3U/M3U8 playlistsâ€¦");
                var m3uAudioExtSet = new HashSet<string>(_musicExtensions, StringComparer.OrdinalIgnoreCase);
                var newM3uIndex = MusicScanner.ScanM3uFiles(
                    _config.ResolvedMusicPath,
                    audioExtensions: m3uAudioExtSet,
                    ignoredFolderNames: _hiddenFolderNames,
                    cancellationToken: cts.Token);
                foreach (var additionalRoot in _config.AllResolvedMusicPaths.Skip(1))
                {
                    if (cts.Token.IsCancellationRequested) break;
                    if (!Directory.Exists(additionalRoot)) continue;
                    var extra = MusicScanner.ScanM3uFiles(additionalRoot, m3uAudioExtSet, _hiddenFolderNames, cts.Token);
                    foreach (var kv in extra) newM3uIndex[kv.Key] = kv.Value;
                }
                var yearHints = BuildM3uTrackYearHints(newM3uIndex);
                var albumHints = BuildM3uTrackAlbumHints(newM3uIndex);
                lock (_musicIndexGate)
                {
                    _m3uIndex = newM3uIndex;
                    _m3uTrackYearHints = yearHints;
                    _m3uTrackAlbumHints = albumHints;
                }
                Logger.Info($"Music scan: indexed {newM3uIndex.Count} playlist(s) with {yearHints.Count} track-year hint(s) and {albumHints.Count} track-album hint(s)");
                SaveM3uIndexCache();

                lock (_musicIndexGate)
                {
                    _musicScanProgress = _musicIndex.Length;
                    _lastMusicIndexRefreshUtc = DateTimeOffset.UtcNow;
                    _activeMusicScanJob = null;
                    _isMusicIndexing = false;       // fast scan done â€” index is usable now
                    _isMusicEnriching = true;
                }
                Logger.Info($"Music index refreshed: {_musicIndex.Length} tracks â€” starting tag enrichment pass");
                SaveMusicIndexCache();

                // â”€â”€ Tag enrichment pass â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€â”€
                // The fast scan above built the index with name+path only. Now read audio
                // tags in the background so genre/year become available for dynamic-folder
                // filters. The index stays usable throughout; batches are pushed live.
                try
                {
                    MusicFile[] snapshot;
                    lock (_musicIndexGate) snapshot = _musicIndex;

                    MusicScanner.EnrichWithTags(snapshot, enriched =>
                    {
                        lock (_musicIndexGate)
                            _musicIndex = enriched;
                    }, batchSize: 200, cancellationToken: cts.Token);

                    Logger.Info($"Music tag enrichment complete: {_musicIndex.Length} tracks enriched");
                    SaveMusicIndexCache();
                }
                catch (OperationCanceledException) { Logger.Info("Music tag enrichment was cancelled"); }
                catch (Exception ex)               { Logger.Warning("MusicTagEnrich", $"Tag enrichment failed: {ex.Message}"); }
                finally
                {
                    lock (_musicIndexGate)
                        _isMusicEnriching = false;
                }
            }
            catch (OperationCanceledException)
            {
                Logger.Info("Music scan was cancelled");
                lock (_musicIndexGate)
                    _activeMusicScanJob = null;
            }
            catch (Exception ex)
            {
                lock (_musicIndexGate)
                {
                    _lastMusicScanError = ex.Message;
                    _activeMusicScanJob = null;
                }
                Logger.Error("Music index refresh failed", ex);
            }
            finally
            {
                lock (_musicIndexGate)
                {
                    _isMusicIndexing = false;
                    _isMusicEnriching = false;
                }
            }
        }, cts.Token);
    }

    private static string BuildSearchText(string root, string filePath) =>
        LibraryIndexHelpers.BuildSearchText(root, filePath);

    private static LibraryFile BuildLibraryFile(string root, string filePath) =>
        LibraryIndexHelpers.BuildLibraryFile(root, filePath);

    private static LibraryFile? BuildLibraryFileForLink(
        string root,
        string rplinkPath,
        RplinkHelper.TargetLookupCache? targetLookupCache = null) =>
        LibraryIndexHelpers.BuildLibraryFileForLink(root, rplinkPath, targetLookupCache);

    /// <summary>Enumerates all video files inside the target directory of a folder-type <c>.rplink</c>.
    /// Each yielded entry is tagged with <see cref="LibraryFile.IsLink"/> and
    /// <see cref="LibraryFile.LinkSourcePath"/> so all index-driven operations
    /// (search, thumbnail queue, favourites) work on the linked content.</summary>
    private IEnumerable<LibraryFile> BuildLibraryFilesForFolderLink(
        string root,
        string rplinkPath,
        RplinkHelper.TargetLookupCache? targetLookupCache = null)
    {
        var inspection = RplinkHelper.InspectTarget(rplinkPath, targetLookupCache, root);
        if (inspection.Status != RplinkHelper.RplinkTargetStatus.Resolved
            || inspection.ResolvedTarget is not { } targetDir
            || !Directory.Exists(targetDir))
            yield break;

        var linkLabel = Path.GetFileNameWithoutExtension(rplinkPath);

        foreach (var file in LibraryIndexHelpers.EnumerateLibraryVideoFiles(targetDir, _hiddenFolderNames))
        {
            if (!WebPathHelpers.IsVideoFile(file, _videoExtensions))
                continue;

            long sizeBytes = 0;
            DateTime lastWriteUtc = default;
            try
            {
                var info = new FileInfo(file);
                sizeBytes = info.Length;
                lastWriteUtc = info.LastWriteTimeUtc;
            }
            catch { }

            var relativeInTarget = Path.GetRelativePath(targetDir, file)
                .Replace(Path.DirectorySeparatorChar, ' ')
                .Replace(Path.AltDirectorySeparatorChar, ' ');
            var searchText = $"{linkLabel} {relativeInTarget}";

            yield return new LibraryFile(
                Path.GetFileNameWithoutExtension(file),
                file,
                WebPathHelpers.EncodePath(file),
                Path.GetFileName(Path.GetDirectoryName(file)) ?? string.Empty,
                searchText,
                sizeBytes,
                lastWriteUtc,
                IsLink: true,
                LinkSourcePath: rplinkPath,
                IsFolderLink: true);
        }
    }

    private static IEnumerable<string> EnumerateLibraryVideoFiles(string root, IReadOnlySet<string> ignoredFolderNames, Action? onFolderScanned = null) =>
        LibraryIndexHelpers.EnumerateLibraryVideoFiles(root, ignoredFolderNames, onFolderScanned);

    private static object[] BuildBreadcrumbs(string root, string targetDir) =>
        LibraryIndexHelpers.BuildBreadcrumbs(root, targetDir);


}