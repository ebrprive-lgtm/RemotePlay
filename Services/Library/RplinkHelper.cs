using System.ComponentModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.ExceptionServices;

namespace RemotePlay;

/// <summary>Helpers for the <c>.rplink</c> file format — a single-line text file whose content is a
/// target path or a library directive such as <c>@Series</c> or <c>@Movie</c>. Empty links are
/// inferred by searching for a same-name folder under <c>@Master.Series</c>, then
/// <c>@Master.Anime</c>, before searching for a same-name video file under <c>@Master.Movies</c>.
/// Year-prefixed names also search their corresponding decade folders, including legacy concrete
/// paths to the old flat master layout. Targets that are themselves <c>.rplink</c> files are
/// followed with a bounded depth and cycle check.</summary>
internal static class RplinkHelper
{
    public const string Extension = ".rplink";
    private const int MaxNestedRplinkDepth = 16;
    private const uint InvalidFileAttributes = 0xFFFFFFFF;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFileAttributesW")]
    private static extern uint GetFileAttributesNative(string fileName);

    internal enum RplinkTargetStatus
    {
        Resolved,
        Missing,
        UnreadableLink,
        InaccessibleTarget,
    }

    internal readonly record struct RplinkTargetInspection(
        RplinkTargetStatus Status,
        string? ResolvedTarget,
        string? Details);

    /// <summary>Shares recursive movie and series lookups across a library scan.</summary>
    internal sealed class TargetLookupCache
    {
        private readonly CancellationToken _cancellationToken;
        private readonly object _gate = new();
        private readonly Dictionary<string, MovieLookup> _movieLookups = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, SeriesLookup> _seriesLookups = new(StringComparer.OrdinalIgnoreCase);

        internal TargetLookupCache(CancellationToken cancellationToken = default) =>
            _cancellationToken = cancellationToken;

        internal string? FindMatchingMovieFile(string movieDirectory, string movieName, out string? error)
        {
            lock (_gate)
            {
                var lookup = GetMovieLookup(movieDirectory);
                error = lookup.Error;
                return lookup.Paths.TryGetValue(movieName, out var targetPath) ? targetPath : null;
            }
        }

        internal string? FindMatchingSeriesDirectory(string seriesDirectory, string seriesName)
        {
            lock (_gate)
            {
                var lookup = GetSeriesLookup(seriesDirectory);
                lookup.Error?.Throw();
                return lookup.Paths.TryGetValue(seriesName, out var targetPath) ? targetPath : null;
            }
        }

        internal void Clear()
        {
            lock (_gate)
            {
                _movieLookups.Clear();
                _seriesLookups.Clear();
            }
        }

        internal void WarmUp(string libraryRoot)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
            var masterLibraryRoot = FindMasterLibraryRoot(libraryRoot);
            if (masterLibraryRoot is null)
                return;

            lock (_gate)
            {
                _ = GetSeriesLookup(Path.Combine(masterLibraryRoot, "@Master.Series"));
                _ = GetSeriesLookup(Path.Combine(masterLibraryRoot, "@Master.Anime"));
                _ = GetMovieLookup(Path.Combine(masterLibraryRoot, "@Master.Movies"));
            }
        }

        private MovieLookup GetMovieLookup(string movieDirectory)
        {
            if (_movieLookups.TryGetValue(movieDirectory, out var cached))
                return cached;

            Logger.Info("RplinkLookup", $"Recursive movie lookup started: directory='{movieDirectory}'.");
            var stopwatch = Stopwatch.StartNew();
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var scannedFileCount = 0;
            string? error = null;
            var outcome = "completed";
            try
            {
                foreach (var path in Directory.EnumerateFiles(movieDirectory, "*", SearchOption.AllDirectories))
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    scannedFileCount++;
                    if (!MovieScanner.IsSupportedVideoFile(path))
                        continue;

                    AddPreferredPath(paths, Path.GetFileNameWithoutExtension(path), path);
                }
            }
            catch (DirectoryNotFoundException)
            {
                outcome = "directory-not-found";
            }
            catch (FileNotFoundException)
            {
                outcome = "file-not-found";
            }
            catch (UnauthorizedAccessException ex)
            {
                paths.Clear();
                error = BuildErrorDetails(ex);
                outcome = nameof(UnauthorizedAccessException);
            }
            catch (IOException ex)
            {
                paths.Clear();
                error = BuildErrorDetails(ex);
                outcome = ex.GetType().Name;
            }

            var lookup = new MovieLookup(paths, error);
            _movieLookups.Add(movieDirectory, lookup);
            stopwatch.Stop();
            Logger.Info(
                "RplinkLookup",
                $"Recursive movie lookup completed: directory='{movieDirectory}', outcome={outcome}, "
                    + $"scannedFiles={scannedFileCount}, matchedMovies={paths.Count}, elapsedMs={stopwatch.ElapsedMilliseconds}.");
            return lookup;
        }

        private SeriesLookup GetSeriesLookup(string seriesDirectory)
        {
            if (_seriesLookups.TryGetValue(seriesDirectory, out var cached))
                return cached;

            if (!Directory.Exists(seriesDirectory))
            {
                var missingLookup = new SeriesLookup(
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                    Error: null);
                _seriesLookups.Add(seriesDirectory, missingLookup);
                return missingLookup;
            }

            Logger.Info("RplinkLookup", $"Recursive series lookup started: directory='{seriesDirectory}'.");
            var stopwatch = Stopwatch.StartNew();
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var scannedDirectoryCount = 0;
            ExceptionDispatchInfo? error = null;
            var outcome = "completed";
            try
            {
                foreach (var path in Directory.EnumerateDirectories(seriesDirectory, "*", SearchOption.AllDirectories))
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    scannedDirectoryCount++;
                    AddPreferredPath(paths, Path.GetFileName(path), path);
                }
            }
            catch (DirectoryNotFoundException)
            {
                outcome = "directory-not-found";
            }
            catch (FileNotFoundException)
            {
                outcome = "file-not-found";
            }
            catch (UnauthorizedAccessException ex)
            {
                paths.Clear();
                error = ExceptionDispatchInfo.Capture(ex);
                outcome = nameof(UnauthorizedAccessException);
            }
            catch (IOException ex)
            {
                paths.Clear();
                error = ExceptionDispatchInfo.Capture(ex);
                outcome = ex.GetType().Name;
            }

            var lookup = new SeriesLookup(paths, error);
            _seriesLookups.Add(seriesDirectory, lookup);
            stopwatch.Stop();
            Logger.Info(
                "RplinkLookup",
                $"Recursive series lookup completed: directory='{seriesDirectory}', outcome={outcome}, "
                    + $"scannedDirectories={scannedDirectoryCount}, matchedSeries={paths.Count}, elapsedMs={stopwatch.ElapsedMilliseconds}.");
            return lookup;
        }

        private static void AddPreferredPath(Dictionary<string, string> paths, string name, string path)
        {
            if (string.IsNullOrEmpty(name) ||
                !paths.TryGetValue(name, out var currentPath) ||
                ComparePaths(path, currentPath) < 0)
            {
                paths[name] = path;
            }
        }

        private static int ComparePaths(string left, string right)
        {
            var comparison = StringComparer.OrdinalIgnoreCase.Compare(left, right);
            return comparison != 0
                ? comparison
                : StringComparer.Ordinal.Compare(left, right);
        }

        private sealed record MovieLookup(Dictionary<string, string> Paths, string? Error);
        private sealed record SeriesLookup(Dictionary<string, string> Paths, ExceptionDispatchInfo? Error);
    }

    /// <summary>Returns true when the file path has the <c>.rplink</c> extension.</summary>
    public static bool IsRplinkFile(string path) =>
        string.Equals(Path.GetExtension(path), Extension, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the stored text from a <c>.rplink</c> file without resolving it.
    /// Returns <c>null</c> when the file is unreadable or empty.</summary>
    public static string? TryReadStoredTargetText(string rplinkPath)
    {
        try
        {
            var raw = File.ReadAllText(rplinkPath).Trim().TrimStart('\uFEFF');
            raw = raw.Trim('"');
            return string.IsNullOrWhiteSpace(raw) ? null : raw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Reads the resolved target path from a <c>.rplink</c> file without requiring the
    /// target to exist. A missing <c>@Movie</c> target is returned as its expected wildcard path.</summary>
    public static string? TryReadTargetRaw(string rplinkPath) =>
        TryResolveTargetPath(rplinkPath, out var targetPath, out _, out _, out _)
            ? targetPath
            : null;

    internal static string GetMasterLibraryTargetDirectory(string masterLibraryDirectory, string itemName)
    {
        var decade = GetDecadeFolderName(itemName);
        return decade is null ? masterLibraryDirectory : Path.Combine(masterLibraryDirectory, decade);
    }

    /// <summary>Returns <c>true</c> when the raw target of the link points to a directory
    /// (folder link), regardless of whether the directory currently exists.</summary>
    public static bool IsTargetFolder(string rplinkPath)
    {
        if (!TryResolveTargetPath(
            rplinkPath,
            out var raw,
            out _,
            out var isSeriesTarget,
            out var missingMovieTarget))
            return false;

        if (isSeriesTarget) return true;
        if (missingMovieTarget) return false;

        // Heuristic: if the stored path has no extension it is very likely a folder.
        // We also check on disk when possible.
        if (Directory.Exists(raw)) return true;
        if (File.Exists(raw)) return false;
        if (MovieScanner.IsSupportedVideoFile(raw)) return false;

        if (raw.Split(
                new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar },
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment =>
                string.Equals(segment, "@Master.Series", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segment, "@Master.Anime", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return string.IsNullOrEmpty(Path.GetExtension(raw));
    }

    /// <summary>Reads the target path from a <c>.rplink</c> file.
    /// Returns <c>null</c> when the link is unreadable, empty, or the target does not exist
    /// (either as a file or a directory).</summary>
    public static string? TryReadTarget(string rplinkPath)
    {
        var inspection = InspectTarget(rplinkPath);
        return inspection.Status == RplinkTargetStatus.Resolved
            ? inspection.ResolvedTarget
            : null;
    }

    internal static RplinkTargetInspection InspectTarget(string rplinkPath)
        => InspectTarget(rplinkPath, targetLookupCache: null, knownLibraryRoot: null);

    internal static RplinkTargetInspection InspectTarget(
        string rplinkPath,
        TargetLookupCache? targetLookupCache,
        string? knownLibraryRoot = null)
    {
        if (!TryResolveTargetPath(
            rplinkPath,
            out var targetPath,
            out var resolveError,
            out var isSeriesTarget,
            out var missingMovieTarget,
            targetLookupCache,
            knownLibraryRoot))
            return new(RplinkTargetStatus.UnreadableLink, null, resolveError);

        if (missingMovieTarget)
        {
            return resolveError is null
                ? new(RplinkTargetStatus.Missing, targetPath, null)
                : new(RplinkTargetStatus.InaccessibleTarget, targetPath, resolveError);
        }

        if (isSeriesTarget && !Directory.Exists(targetPath))
            return new(RplinkTargetStatus.Missing, targetPath, null);

        if (GetFileAttributesNative(targetPath) != InvalidFileAttributes)
            return new(RplinkTargetStatus.Resolved, targetPath, null);

        var errorCode = Marshal.GetLastWin32Error();
        if (errorCode is ErrorFileNotFound or ErrorPathNotFound)
            return new(RplinkTargetStatus.Missing, targetPath, null);

        var details = errorCode == 0
            ? "Could not inspect target attributes."
            : BuildErrorDetails(new Win32Exception(errorCode));
        return new(RplinkTargetStatus.InaccessibleTarget, targetPath, details);
    }

    /// <summary>Creates (or overwrites) a <c>.rplink</c> file at <paramref name="linkPath"/>
    /// that points to <paramref name="targetPath"/>.</summary>
    public static void Create(string linkPath, string targetPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(linkPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);

        File.WriteAllText(linkPath, targetPath);
    }

    /// <summary>Returns a path relative to <paramref name="linkPath"/>'s directory when both
    /// paths share the same volume root, otherwise returns <paramref name="targetPath"/> unchanged.
    /// Relative links make the library portable across drive-letter changes.</summary>
    public static string MakeRelativeIfPossible(string linkPath, string targetPath)
    {
        try
        {
            var linkRoot   = Path.GetPathRoot(Path.GetFullPath(linkPath));
            var targetRoot = Path.GetPathRoot(Path.GetFullPath(targetPath));

            if (string.IsNullOrEmpty(linkRoot) || string.IsNullOrEmpty(targetRoot))
                return targetPath;

            if (!string.Equals(linkRoot, targetRoot, StringComparison.OrdinalIgnoreCase))
                return targetPath;   // different volumes — must keep absolute

            var linkDir = Path.GetDirectoryName(Path.GetFullPath(linkPath)) ?? string.Empty;
            return Path.GetRelativePath(linkDir, Path.GetFullPath(targetPath));
        }
        catch
        {
            return targetPath;
        }
    }

    private static bool TryResolveTargetPath(
        string rplinkPath,
        out string targetPath,
        out string? error,
        out bool isSeriesTarget,
        out bool missingMovieTarget,
        TargetLookupCache? targetLookupCache = null,
        string? knownLibraryRoot = null,
        HashSet<string>? visitedRplinkPaths = null,
        int recursionDepth = 0)
    {
        targetPath = string.Empty;
        error = null;
        isSeriesTarget = false;
        missingMovieTarget = false;

        try
        {
            var fullRplinkPath = Path.GetFullPath(rplinkPath);
            visitedRplinkPaths ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (recursionDepth >= MaxNestedRplinkDepth
                || !visitedRplinkPaths.Add(fullRplinkPath))
            {
                error = $"Nested .rplink target cycle or depth limit reached at '{fullRplinkPath}'.";
                return false;
            }

            var raw = File.ReadAllText(fullRplinkPath).Trim().TrimStart('\uFEFF');

            // Some links may be stored with accidental wrapping quotes (for example,
            // copied shell strings). Quotes are not valid path characters, so trim
            // them to avoid false "broken link" detections.
            raw = raw.Trim('"');
            if (string.IsNullOrWhiteSpace(raw))
            {
                var libraryRoot = ResolveAtPrefixRoot(rplinkPath, knownLibraryRoot);
                if (string.IsNullOrEmpty(libraryRoot))
                {
                    error = "Link root is unavailable for empty-link target inference.";
                    return false;
                }

                var linkName = Path.GetFileNameWithoutExtension(rplinkPath);
                var isYearPrefixedMovieFolderLink =
                    string.Equals(
                        Path.GetFileName(Path.GetDirectoryName(rplinkPath)),
                        "Movies",
                        StringComparison.OrdinalIgnoreCase)
                    && GetDecadeFolderName(linkName) is not null;
                if (isYearPrefixedMovieFolderLink)
                {
                    // Keep exact and decade-organized series matches first, but avoid a full
                    // recursive series scan when this Movies folder has a canonical movie match.
                    var directSeriesResolution = ResolveSeriesTarget(
                        libraryRoot,
                        linkName,
                        targetLookupCache,
                        searchNested: false);
                    if (directSeriesResolution.Exists)
                    {
                        targetPath = directSeriesResolution.TargetPath;
                        isSeriesTarget = true;
                        return true;
                    }

                    var movieResolved = TryResolveMovieTarget(
                        libraryRoot,
                        linkName,
                        out var expectedMovieTarget,
                        out var movieResolveError,
                        out var missingExpectedMovie,
                        targetLookupCache,
                        searchNested: false);
                    if (movieResolved && movieResolveError is null && !missingExpectedMovie)
                    {
                        targetPath = expectedMovieTarget;
                        return true;
                    }
                }

                var seriesResolution = ResolveSeriesTarget(libraryRoot, linkName, targetLookupCache);
                if (seriesResolution.Exists)
                {
                    targetPath = seriesResolution.TargetPath;
                    isSeriesTarget = true;
                    return true;
                }

                return TryResolveMovieTarget(
                    libraryRoot,
                    linkName,
                    out targetPath,
                    out error,
                    out missingMovieTarget,
                    targetLookupCache);
            }

            if (string.Equals(raw, "@Series", StringComparison.OrdinalIgnoreCase))
            {
                var libraryRoot = ResolveAtPrefixRoot(rplinkPath, knownLibraryRoot);
                if (string.IsNullOrEmpty(libraryRoot))
                {
                    error = "Link root is unavailable for the @Series target.";
                    return false;
                }

                var seriesResolution = ResolveSeriesTarget(
                    libraryRoot,
                    Path.GetFileNameWithoutExtension(rplinkPath),
                    targetLookupCache);
                isSeriesTarget = true;
                targetPath = seriesResolution.TargetPath;
                return true;
            }

            if (string.Equals(raw, "@Movie", StringComparison.OrdinalIgnoreCase))
            {
                var libraryRoot = ResolveAtPrefixRoot(rplinkPath, knownLibraryRoot);
                if (string.IsNullOrEmpty(libraryRoot))
                {
                    error = "Link root is unavailable for the @Movie target.";
                    return false;
                }

                return TryResolveMovieTarget(
                    libraryRoot,
                    Path.GetFileNameWithoutExtension(rplinkPath),
                    out targetPath,
                    out error,
                    out missingMovieTarget,
                    targetLookupCache);
            }

            // Handle anchored paths with "@" prefix.
            // Prefer the nearest ancestor that contains a master library directory,
            // then fall back to the drive/share root.
            if (raw.StartsWith("@\\") || raw.StartsWith("@/"))
            {
                var anchorMasterDirectory = raw[2..]
                    .Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault();
                if (!string.Equals(anchorMasterDirectory, "@Master.Movies", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(anchorMasterDirectory, "@Master.Series", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(anchorMasterDirectory, "@Master.Anime", StringComparison.OrdinalIgnoreCase))
                {
                    anchorMasterDirectory = null;
                }

                var atRoot = ResolveAtPrefixRoot(rplinkPath, knownLibraryRoot, anchorMasterDirectory);
                if (string.IsNullOrEmpty(atRoot))
                {
                    error = "Link root is unavailable for @-prefixed target.";
                    return false;
                }

                // Replace the "@" prefix with the inferred anchor root.
                raw = atRoot.TrimEnd('\\', '/') + raw[1..];
            }

            // Support paths relative to the .rplink file's own directory.
            targetPath = Path.IsPathRooted(raw)
                ? raw
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(rplinkPath) ?? string.Empty, raw));

            // Older concrete links can still point at the former flat master-folder layout.
            if (TryResolveDecadeTargetPath(targetPath, out var decadeTarget, out var decadeSeriesTarget))
            {
                targetPath = decadeTarget;
                isSeriesTarget = decadeSeriesTarget;
            }

            if (IsRplinkFile(targetPath) && File.Exists(targetPath))
            {
                var nestedRplinkPath = targetPath;
                return TryResolveTargetPath(
                    nestedRplinkPath,
                    out targetPath,
                    out error,
                    out isSeriesTarget,
                    out missingMovieTarget,
                    targetLookupCache,
                    knownLibraryRoot,
                    visitedRplinkPaths,
                    recursionDepth + 1);
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = BuildErrorDetails(ex);
            return false;
        }
    }

    internal static bool TryResolveDecadeTargetPath(
        string targetPath,
        out string resolvedTarget,
        out bool isSeriesTarget)
    {
        resolvedTarget = targetPath;
        isSeriesTarget = false;

        if (File.Exists(targetPath) || Directory.Exists(targetPath))
            return false;

        var normalizedPath = Path.TrimEndingDirectorySeparator(targetPath);
        var masterDirectory = Path.GetDirectoryName(normalizedPath);
        if (string.IsNullOrWhiteSpace(masterDirectory))
            return false;

        var masterDirectoryName = Path.GetFileName(masterDirectory);
        var targetName = Path.GetFileName(normalizedPath);
        var isMovieTarget = string.Equals(
            masterDirectoryName,
            "@Master.Movies",
            StringComparison.OrdinalIgnoreCase);
        var isSeriesCandidate = string.Equals(
            masterDirectoryName,
            "@Master.Series",
            StringComparison.OrdinalIgnoreCase)
            || string.Equals(
                masterDirectoryName,
                "@Master.Anime",
                StringComparison.OrdinalIgnoreCase);

        if (!isMovieTarget && !isSeriesCandidate)
            return false;

        if (isMovieTarget && !MovieScanner.IsSupportedVideoFile(normalizedPath))
            return false;

        var itemName = isMovieTarget
            ? Path.GetFileNameWithoutExtension(targetName)
            : targetName;
        var decade = GetDecadeFolderName(itemName);
        if (decade is null)
            return false;

        var decadeTarget = Path.Combine(masterDirectory, decade, targetName);
        var targetExists = isMovieTarget
            ? File.Exists(decadeTarget)
            : Directory.Exists(decadeTarget);
        if (!targetExists)
            return false;

        resolvedTarget = decadeTarget;
        isSeriesTarget = isSeriesCandidate;
        return true;
    }

    private static bool TryResolveMovieTarget(
        string libraryRoot,
        string movieName,
        out string targetPath,
        out string? error,
        out bool missingMovieTarget,
        TargetLookupCache? targetLookupCache,
        bool searchNested = true)
    {
        var movieDirectory = Path.Combine(libraryRoot, "@Master.Movies");
        var movieDirectories = new List<string> { movieDirectory };
        var decade = GetDecadeFolderName(movieName);
        if (decade is not null)
            movieDirectories.Add(Path.Combine(movieDirectory, decade));

        var expectedPattern = Path.Combine(movieDirectories[^1], movieName + ".*");
        targetPath = expectedPattern;
        error = null;
        missingMovieTarget = true;

        foreach (var candidateDirectory in movieDirectories)
        {
            targetPath = Path.Combine(candidateDirectory, movieName + ".*");
            try
            {
                var movieTarget = FindMatchingMovieFile(
                    candidateDirectory,
                    movieName,
                    SearchOption.TopDirectoryOnly);

                if (movieTarget is null)
                    continue;

                targetPath = movieTarget;
                missingMovieTarget = false;
                return true;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (UnauthorizedAccessException ex)
            {
                error = BuildErrorDetails(ex);
                return true;
            }
            catch (IOException ex)
            {
                error = BuildErrorDetails(ex);
                return true;
            }
        }

        if (!searchNested)
            return true;

        try
        {
            var movieTarget = targetLookupCache is null
                ? FindMatchingMovieFile(movieDirectory, movieName, SearchOption.AllDirectories)
                : targetLookupCache.FindMatchingMovieFile(movieDirectory, movieName, out error);

            if (error is not null)
                return true;

            if (movieTarget is not null)
            {
                targetPath = movieTarget;
                missingMovieTarget = false;
            }
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (FileNotFoundException)
        {
        }
        catch (UnauthorizedAccessException ex)
        {
            error = BuildErrorDetails(ex);
        }
        catch (IOException ex)
        {
            error = BuildErrorDetails(ex);
        }

        return true;
    }

    private static string? FindMatchingMovieFile(
        string movieDirectory,
        string movieName,
        SearchOption searchOption)
    {
        var searchPattern = movieName + ".*";

        return Directory
            .EnumerateFiles(movieDirectory, searchPattern, searchOption)
            .Where(path => string.Equals(
                Path.GetFileNameWithoutExtension(path),
                movieName,
                StringComparison.OrdinalIgnoreCase))
            .Where(MovieScanner.IsSupportedVideoFile)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ThenBy(path => path, StringComparer.Ordinal)
            .FirstOrDefault();
    }

    private static (string TargetPath, bool Exists) ResolveSeriesTarget(
        string libraryRoot,
        string seriesName,
        TargetLookupCache? targetLookupCache,
        bool searchNested = true)
    {
        var seriesTarget = ResolveSeriesTargetInDirectory(
            Path.Combine(libraryRoot, "@Master.Series"),
            seriesName,
            targetLookupCache,
            searchNested);
        if (seriesTarget.Exists)
            return seriesTarget;

        var animeTarget = ResolveSeriesTargetInDirectory(
            Path.Combine(libraryRoot, "@Master.Anime"),
            seriesName,
            targetLookupCache,
            searchNested);
        return animeTarget.Exists ? animeTarget : seriesTarget;
    }

    private static (string TargetPath, bool Exists) ResolveSeriesTargetInDirectory(
        string seriesDirectory,
        string seriesName,
        TargetLookupCache? targetLookupCache,
        bool searchNested)
    {
        var directTarget = Path.Combine(seriesDirectory, seriesName);
        if (Directory.Exists(directTarget))
            return (directTarget, true);

        var fallbackTarget = directTarget;
        var decade = GetDecadeFolderName(seriesName);
        if (decade is not null)
        {
            var decadeTarget = Path.Combine(seriesDirectory, decade, seriesName);
            if (Directory.Exists(decadeTarget))
                return (decadeTarget, true);

            fallbackTarget = decadeTarget;
        }

        if (!searchNested)
            return (fallbackTarget, false);

        if (targetLookupCache is not null)
        {
            var nestedTarget = targetLookupCache.FindMatchingSeriesDirectory(seriesDirectory, seriesName);
            return nestedTarget is not null
                ? (nestedTarget, true)
                : (fallbackTarget, false);
        }

        try
        {
            var nestedTarget = Directory
                .EnumerateDirectories(seriesDirectory, seriesName, SearchOption.AllDirectories)
                .Where(path => string.Equals(
                    Path.GetFileName(path),
                    seriesName,
                    StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ThenBy(path => path, StringComparer.Ordinal)
                .FirstOrDefault();

            if (nestedTarget is not null)
                return (nestedTarget, true);
        }
        catch (DirectoryNotFoundException)
        {
        }
        catch (FileNotFoundException)
        {
        }

        return (fallbackTarget, false);
    }

    internal static string? GetDecadeFolderName(string name)
    {
        if (name.Length < 4 ||
            name[0] is < '0' or > '9' ||
            name[1] is < '0' or > '9' ||
            name[2] is < '0' or > '9' ||
            name[3] is < '0' or > '9' ||
            (name.Length > 4 && !char.IsWhiteSpace(name[4]) && name[4] != '-'))
        {
            return null;
        }

        var year =
            (name[0] - '0') * 1000 +
            (name[1] - '0') * 100 +
            (name[2] - '0') * 10 +
            (name[3] - '0');
        return (year / 10 * 10).ToString(CultureInfo.InvariantCulture) + "s";
    }

    private static string? FindMasterLibraryRoot(
        string startingDirectory,
        string? expectedMasterDirectory = null)
    {
        var current = Path.GetFullPath(startingDirectory);

        while (!string.IsNullOrWhiteSpace(current))
        {
            var containsExpectedMaster = expectedMasterDirectory is not null
                ? Directory.Exists(Path.Combine(current, expectedMasterDirectory))
                : Directory.Exists(Path.Combine(current, "@Master.Movies"))
                    || Directory.Exists(Path.Combine(current, "@Master.Series"))
                    || Directory.Exists(Path.Combine(current, "@Master.Anime"));
            if (containsExpectedMaster)
                return current;

            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrWhiteSpace(parent) ||
                string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
            {
                break;
            }

            current = parent;
        }

        return null;
    }

    private static string? ResolveAtPrefixRoot(string rplinkPath, string? knownLibraryRoot)
        => ResolveAtPrefixRoot(rplinkPath, knownLibraryRoot, expectedMasterDirectory: null);

    private static string? ResolveAtPrefixRoot(
        string rplinkPath,
        string? knownLibraryRoot,
        string? expectedMasterDirectory)
    {
        if (!string.IsNullOrWhiteSpace(knownLibraryRoot)
            && WebPathHelpers.IsUnderRoot(rplinkPath, knownLibraryRoot))
        {
            return FindMasterLibraryRoot(knownLibraryRoot, expectedMasterDirectory)
                ?? ResolveAtPrefixRootByMasterDirectory(rplinkPath, expectedMasterDirectory);
        }

        return ResolveAtPrefixRootByMasterDirectory(rplinkPath, expectedMasterDirectory);
    }

    private static string? ResolveAtPrefixRootByMasterDirectory(
        string rplinkPath,
        string? expectedMasterDirectory)
    {
        var fullLinkPath = Path.GetFullPath(rplinkPath);
        var linkDirectory = Path.GetDirectoryName(fullLinkPath);
        return FindMasterLibraryRoot(linkDirectory ?? string.Empty, expectedMasterDirectory)
            ?? Path.GetPathRoot(fullLinkPath);
    }

    private static string BuildErrorDetails(Exception ex) =>
        string.IsNullOrWhiteSpace(ex.Message)
            ? ex.GetType().Name
            : $"{ex.GetType().Name}: {ex.Message}";
}
