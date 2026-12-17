using System.IO;
using System.Text;

namespace RemotePlay;

internal enum BrokenLinkAutoFixOutcome
{
    RenamedEmptyLink,
    RenamedImdbLink,
    RenamedSeriesLink,
    RetargetedStoredPath,
    AlreadyResolved,
    LinkMissing,
    LinkOutsideLibrary,
    NotMovieTarget,
    InvalidMovieName,
    NoAdjacentYearMatch,
    AmbiguousMatches,
    LinkNameCollision,
    InaccessibleMovieDirectory,
    Failed,
}

internal sealed record BrokenLinkAutoFixResult(
    string OriginalLinkPath,
    BrokenLinkAutoFixOutcome Outcome,
    string? NewLinkPath = null,
    string? TargetPath = null,
    bool IsImdbTaggedTarget = false,
    bool IsSeriesFolderTarget = false,
    string? Details = null)
{
    internal bool Changed =>
        Outcome is BrokenLinkAutoFixOutcome.RenamedEmptyLink
            or BrokenLinkAutoFixOutcome.RenamedImdbLink
            or BrokenLinkAutoFixOutcome.RenamedSeriesLink
            or BrokenLinkAutoFixOutcome.RetargetedStoredPath;
}

internal sealed class BrokenLinkAutoFixer
{
    private readonly string[] _libraryRoots;
    private readonly HashSet<string> _videoExtensions;
    private readonly Dictionary<string, MovieDirectoryLookup> _movieDirectoryLookups =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SeriesDirectoryLookup> _seriesDirectoryLookups =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly RplinkHelper.TargetLookupCache _targetLookupCache = new();

    internal BrokenLinkAutoFixer(IEnumerable<string> libraryRoots, IEnumerable<string> videoExtensions)
    {
        _libraryRoots = libraryRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(NormalizeLibraryRoot)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        _videoExtensions = videoExtensions
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Select(extension => extension.StartsWith('.') ? extension : "." + extension)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal BrokenLinkAutoFixResult TryFix(string linkFile)
    {
        var fullLinkPath = Path.GetFullPath(linkFile);
        if (!File.Exists(fullLinkPath))
            return new(fullLinkPath, BrokenLinkAutoFixOutcome.LinkMissing);

        try
        {
            var libraryRoot = FindLibraryRoot(fullLinkPath);
            if (libraryRoot is null)
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.LinkOutsideLibrary);

            var seriesLinkFix = TryFixSeriesLinkByTitle(fullLinkPath, libraryRoot);
            if (seriesLinkFix is not null)
                return seriesLinkFix;

            var linkName = Path.GetFileNameWithoutExtension(fullLinkPath);
            var linkMediaExtension = Path.GetExtension(linkName);
            if (_videoExtensions.Contains(linkMediaExtension))
                linkName = Path.GetFileNameWithoutExtension(linkName);
            else
                linkMediaExtension = string.Empty;

            var cleanLinkName = StripNonImdbBracketAnnotations(linkName);
            var hasNonImdbLinkAnnotations = !string.Equals(
                NormalizeWhitespace(linkName),
                cleanLinkName,
                StringComparison.Ordinal);
            linkName = cleanLinkName;

            var isEmptyLink = new FileInfo(fullLinkPath).Length == 0;
            var inspection = RplinkHelper.InspectTarget(fullLinkPath, _targetLookupCache, libraryRoot);
            if (inspection.Status == RplinkHelper.RplinkTargetStatus.Resolved)
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.AlreadyResolved);
            if (inspection.Status != RplinkHelper.RplinkTargetStatus.Missing
                || string.IsNullOrWhiteSpace(inspection.ResolvedTarget))
            {
                return new(
                    fullLinkPath,
                    inspection.Status == RplinkHelper.RplinkTargetStatus.InaccessibleTarget
                        ? BrokenLinkAutoFixOutcome.InaccessibleMovieDirectory
                        : BrokenLinkAutoFixOutcome.Failed,
                    Details: inspection.Details);
            }

            if (HasPathSegment(inspection.ResolvedTarget, "@Master.Series")
                || HasPathSegment(inspection.ResolvedTarget, "@Master.Anime"))
            {
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.NotMovieTarget);
            }

            if (!HasPathSegment(inspection.ResolvedTarget, "@Master.Movies"))
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.NotMovieTarget);

            var movieName = isEmptyLink || hasNonImdbLinkAnnotations
                ? linkName
                : StripNonImdbBracketAnnotations(
                    Path.GetFileNameWithoutExtension(inspection.ResolvedTarget));
            if (!TryParseYearPrefix(movieName, out var year, out var titleSuffix))
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.InvalidMovieName);

            var matches = FindMovieMatches(libraryRoot, year, titleSuffix, out var lookupError);
            if (lookupError is not null)
            {
                return new(
                    fullLinkPath,
                    BrokenLinkAutoFixOutcome.InaccessibleMovieDirectory,
                    Details: lookupError);
            }

            if (matches.Length == 0)
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.NoAdjacentYearMatch);
            if (matches.Length > 1)
            {
                return new(
                    fullLinkPath,
                    BrokenLinkAutoFixOutcome.AmbiguousMatches,
                    Details: string.Join(Environment.NewLine, matches.Select(match => match.Path)));
            }

            var match = matches[0];
            var targetPath = match.Path;
            if (!File.Exists(targetPath))
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.NoAdjacentYearMatch);

            var shouldAppendImdbSuffix = match.HasImdbSuffix;
            var shouldRenameLink = isEmptyLink
                || shouldAppendImdbSuffix
                || hasNonImdbLinkAnnotations;
            var desiredLinkName = match.ExpectedName
                + (match.ImdbSuffix is { } imdbSuffix
                    ? imdbSuffix
                    : linkMediaExtension);
            var newLinkPath = shouldRenameLink
                ? Path.Combine(
                    Path.GetDirectoryName(fullLinkPath) ?? string.Empty,
                    desiredLinkName + RplinkHelper.Extension)
                : fullLinkPath;
            var linkPathChanges = !string.Equals(
                newLinkPath,
                fullLinkPath,
                StringComparison.OrdinalIgnoreCase);
            if (linkPathChanges && (File.Exists(newLinkPath) || Directory.Exists(newLinkPath)))
                return new(fullLinkPath, BrokenLinkAutoFixOutcome.LinkNameCollision, TargetPath: targetPath);

            var newStoredTarget = match.HasImdbSuffix
                ? BuildAnchoredTarget(libraryRoot, targetPath)
                : RplinkHelper.MakeRelativeIfPossible(newLinkPath, targetPath);
            if (linkPathChanges)
                File.Move(fullLinkPath, newLinkPath);
            try
            {
                RplinkHelper.Create(newLinkPath, newStoredTarget);
            }
            catch
            {
                if (linkPathChanges)
                    File.Move(newLinkPath, fullLinkPath);
                throw;
            }

            var outcome = linkPathChanges
                ? match.HasImdbSuffix
                    ? BrokenLinkAutoFixOutcome.RenamedImdbLink
                    : BrokenLinkAutoFixOutcome.RenamedEmptyLink
                : BrokenLinkAutoFixOutcome.RetargetedStoredPath;
            return new(
                fullLinkPath,
                outcome,
                NewLinkPath: linkPathChanges ? newLinkPath : null,
                TargetPath: targetPath,
                IsImdbTaggedTarget: match.HasImdbSuffix);
        }
        catch (UnauthorizedAccessException ex)
        {
            return new(fullLinkPath, BrokenLinkAutoFixOutcome.Failed, Details: ex.Message);
        }
        catch (IOException ex)
        {
            return new(fullLinkPath, BrokenLinkAutoFixOutcome.Failed, Details: ex.Message);
        }
        catch (ArgumentException ex)
        {
            return new(fullLinkPath, BrokenLinkAutoFixOutcome.Failed, Details: ex.Message);
        }
    }

    private BrokenLinkAutoFixResult? TryFixSeriesLinkByTitle(
        string linkPath,
        string libraryRoot)
    {
        var linkName = Path.GetFileNameWithoutExtension(linkPath);
        var shouldRemoveBracketSuffix =
            TryStripNonImdbBracketAnnotations(linkName, out var canonicalLinkName);
        var nameForMatching = shouldRemoveBracketSuffix ? canonicalLinkName : linkName;
        if (!TryGetSeriesTitleKey(nameForMatching, out var year, out var titleKey))
        {
            return null;
        }

        var decade = (year / 10 * 10)
            .ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "s";
        var decadeDirectory = Path.Combine(
            libraryRoot,
            "@Master.Series",
            decade);
        var lookup = GetSeriesDirectoryLookup(decadeDirectory);
        if (lookup.Error is not null)
        {
            return new(
                linkPath,
                BrokenLinkAutoFixOutcome.InaccessibleMovieDirectory,
                Details: lookup.Error);
        }

        var matches = new List<SeriesEntry>();
        foreach (var entry in lookup.Entries)
        {
            if (!TryGetSeriesTitleKey(entry.Name, out _, out var candidateTitle)
                || !string.Equals(titleKey, candidateTitle, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (entry.IsLinkFile)
            {
                var inspection = RplinkHelper.InspectTarget(entry.Path, _targetLookupCache, libraryRoot);
                if (inspection.Status != RplinkHelper.RplinkTargetStatus.Resolved
                    || inspection.ResolvedTarget is not { } resolvedTarget
                    || !Directory.Exists(resolvedTarget))
                {
                    continue;
                }
            }
            else if (!Directory.Exists(entry.Path))
            {
                continue;
            }

            matches.Add(entry);
        }

        if (matches.Count == 0)
            return null;

        if (matches.Count > 1)
        {
            return new(
                linkPath,
                BrokenLinkAutoFixOutcome.AmbiguousMatches,
                Details: string.Join(Environment.NewLine, matches.Select(match => match.Path)),
                IsSeriesFolderTarget: true);
        }

        var match = matches[0];
        var newLinkPath = shouldRemoveBracketSuffix
            ? Path.Combine(
                Path.GetDirectoryName(linkPath) ?? string.Empty,
                canonicalLinkName + RplinkHelper.Extension)
            : linkPath;
        var linkPathChanges = !string.Equals(newLinkPath, linkPath, StringComparison.OrdinalIgnoreCase);
        if (linkPathChanges && (File.Exists(newLinkPath) || Directory.Exists(newLinkPath)))
        {
            return new(
                linkPath,
                BrokenLinkAutoFixOutcome.LinkNameCollision,
                TargetPath: match.Path,
                IsSeriesFolderTarget: true);
        }

        if (linkPathChanges)
            File.Move(linkPath, newLinkPath);
        try
        {
            RplinkHelper.Create(newLinkPath, BuildAnchoredTarget(libraryRoot, match.Path));
        }
        catch
        {
            if (linkPathChanges)
                File.Move(newLinkPath, linkPath);
            throw;
        }

        var outcome = linkPathChanges
            ? BrokenLinkAutoFixOutcome.RenamedSeriesLink
            : BrokenLinkAutoFixOutcome.RetargetedStoredPath;
        return new(
            linkPath,
            outcome,
            NewLinkPath: linkPathChanges ? newLinkPath : null,
            TargetPath: match.Path,
            IsSeriesFolderTarget: true);
    }

    private SeriesDirectoryLookup GetSeriesDirectoryLookup(string directory)
    {
        if (_seriesDirectoryLookups.TryGetValue(directory, out var cached))
            return cached;

        if (!Directory.Exists(directory))
        {
            var missing = new SeriesDirectoryLookup([]);
            _seriesDirectoryLookups.Add(directory, missing);
            return missing;
        }

        try
        {
            var entries = Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly)
                .Select(path => new SeriesEntry(path, Path.GetFileName(path), IsLinkFile: false))
                .Concat(Directory.EnumerateFiles(
                    directory,
                    "*" + RplinkHelper.Extension,
                    SearchOption.TopDirectoryOnly)
                    .Select(path => new SeriesEntry(
                        path,
                        Path.GetFileNameWithoutExtension(path),
                        IsLinkFile: true)))
                .ToArray();
            var lookup = new SeriesDirectoryLookup(entries);
            _seriesDirectoryLookups.Add(directory, lookup);
            return lookup;
        }
        catch (DirectoryNotFoundException)
        {
            var missing = new SeriesDirectoryLookup([]);
            _seriesDirectoryLookups.Add(directory, missing);
            return missing;
        }
        catch (FileNotFoundException)
        {
            var missing = new SeriesDirectoryLookup([]);
            _seriesDirectoryLookups.Add(directory, missing);
            return missing;
        }
        catch (UnauthorizedAccessException ex)
        {
            var inaccessible = new SeriesDirectoryLookup([], ex.Message);
            _seriesDirectoryLookups.Add(directory, inaccessible);
            return inaccessible;
        }
        catch (IOException ex)
        {
            var inaccessible = new SeriesDirectoryLookup([], ex.Message);
            _seriesDirectoryLookups.Add(directory, inaccessible);
            return inaccessible;
        }
    }

    private MovieMatch[] FindMovieMatches(
        string libraryRoot,
        int year,
        string titleSuffix,
        out string? error)
    {
        error = null;
        var matches = new Dictionary<string, MovieMatch>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidateYear in new[] { year, year - 1, year + 1 })
        {
            if (candidateYear is < 1000 or > 9999)
                continue;

            var decade = (candidateYear / 10 * 10)
                .ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + "s";
            var decadeDirectory = Path.Combine(libraryRoot, "@Master.Movies", decade);
            var directoryLookup = GetMovieDirectoryLookup(decadeDirectory);
            if (directoryLookup.Error is not null)
            {
                error = directoryLookup.Error;
                return [];
            }

            var expectedName = candidateYear.ToString("D4", System.Globalization.CultureInfo.InvariantCulture) + titleSuffix;
            var normalizedExpectedName = NormalizeWhitespace(expectedName);
            foreach (var candidatePath in directoryLookup.Files)
            {
                var actualName = NormalizeWhitespace(Path.GetFileNameWithoutExtension(candidatePath));
                var imdbSuffix = GetImdbSuffix(actualName, normalizedExpectedName);
                if (imdbSuffix is not null
                    || string.Equals(actualName, normalizedExpectedName, StringComparison.OrdinalIgnoreCase))
                {
                    matches[candidatePath] = new MovieMatch(candidatePath, expectedName, imdbSuffix);
                }
            }
        }

        return matches.Values
            .OrderBy(match => match.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private MovieDirectoryLookup GetMovieDirectoryLookup(string directory)
    {
        if (_movieDirectoryLookups.TryGetValue(directory, out var cached))
            return cached;

        if (!Directory.Exists(directory))
        {
            var missing = new MovieDirectoryLookup([]);
            _movieDirectoryLookups.Add(directory, missing);
            return missing;
        }

        try
        {
            var files = Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly)
                .Where(path => _videoExtensions.Contains(Path.GetExtension(path)))
                .ToArray();
            var lookup = new MovieDirectoryLookup(files);
            _movieDirectoryLookups.Add(directory, lookup);
            return lookup;
        }
        catch (DirectoryNotFoundException)
        {
            var missing = new MovieDirectoryLookup([]);
            _movieDirectoryLookups.Add(directory, missing);
            return missing;
        }
        catch (FileNotFoundException)
        {
            var missing = new MovieDirectoryLookup([]);
            _movieDirectoryLookups.Add(directory, missing);
            return missing;
        }
        catch (UnauthorizedAccessException ex)
        {
            var inaccessible = new MovieDirectoryLookup([], ex.Message);
            _movieDirectoryLookups.Add(directory, inaccessible);
            return inaccessible;
        }
        catch (IOException ex)
        {
            var inaccessible = new MovieDirectoryLookup([], ex.Message);
            _movieDirectoryLookups.Add(directory, inaccessible);
            return inaccessible;
        }
    }

    private string? FindLibraryRoot(string linkPath) =>
        _libraryRoots
            .Where(root => IsUnderRoot(linkPath, root))
            .OrderByDescending(root => root.Length)
            .FirstOrDefault(root => Directory.Exists(Path.Combine(root, "@Master.Movies")));

    private static string NormalizeLibraryRoot(string root)
    {
        var fullPath = Path.GetFullPath(root);
        var rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(fullPath));
        if (string.Equals(rootName, "Genres", StringComparison.OrdinalIgnoreCase)
            || string.Equals(rootName, "Actors", StringComparison.OrdinalIgnoreCase))
        {
            return Directory.GetParent(fullPath)?.FullName ?? fullPath;
        }

        return fullPath;
    }

    private static bool IsUnderRoot(string path, string root)
    {
        var fullPath = Path.GetFullPath(path);
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return string.Equals(fullPath, fullRoot, StringComparison.OrdinalIgnoreCase)
            || fullPath.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasPathSegment(string path, string expectedSegment) =>
        Path.GetFullPath(path)
            .Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => string.Equals(segment, expectedSegment, StringComparison.OrdinalIgnoreCase));

    private static bool TryParseYearPrefix(string name, out int year, out string suffix)
    {
        year = 0;
        suffix = string.Empty;
        if (name.Length < 6
            || name[0] is < '0' or > '9'
            || name[1] is < '0' or > '9'
            || name[2] is < '0' or > '9'
            || name[3] is < '0' or > '9'
            || name[4] is not (' ' or '-' or '_'))
        {
            return false;
        }

        if (!int.TryParse(name.AsSpan(0, 4), out year))
            return false;

        suffix = name[4..];
        return suffix.Any(character => !char.IsWhiteSpace(character) && character != '-' && character != '_');
    }

    private static bool TryGetSeriesTitleKey(string name, out int year, out string titleKey)
    {
        titleKey = string.Empty;
        if (!TryParseYearPrefix(name, out year, out var titleSuffix))
            return false;

        var title = StripNonImdbBracketAnnotations(titleSuffix.TrimStart(' ', '-', '_'));
        if (TryStripBracketSuffix(title, out var titleWithoutTag))
            title = titleWithoutTag;

        titleKey = NormalizeWhitespace(title);
        return titleKey.Length > 0;
    }

    private static string? GetImdbSuffix(string actualName, string expectedName)
    {
        if (!actualName.StartsWith(expectedName, StringComparison.OrdinalIgnoreCase))
            return null;

        var suffix = actualName[expectedName.Length..];
        var isParenthesized = suffix.StartsWith(" (tt", StringComparison.OrdinalIgnoreCase)
            && suffix.EndsWith(')');
        var isBracketed = suffix.StartsWith(" [tt", StringComparison.OrdinalIgnoreCase)
            && suffix.EndsWith(']');
        if (suffix.Length < 6 || (!isParenthesized && !isBracketed))
            return null;

        var digits = suffix.AsSpan(4, suffix.Length - 5);
        return !digits.IsEmpty && digits.ToString().All(char.IsAsciiDigit)
            ? suffix
            : null;
    }

    private static bool TryStripNonImdbBracketAnnotations(string name, out string canonicalName)
    {
        canonicalName = StripNonImdbBracketAnnotations(name);
        return !string.Equals(
            NormalizeWhitespace(name),
            canonicalName,
            StringComparison.Ordinal);
    }

    private static string StripNonImdbBracketAnnotations(string name)
    {
        var result = new StringBuilder(name.Length);
        for (var index = 0; index < name.Length;)
        {
            var closingBracket = name[index] switch
            {
                '(' => ')',
                '[' => ']',
                _ => '\0'
            };
            if (closingBracket != '\0')
            {
                var closingIndex = name.IndexOf(closingBracket, index + 1);
                if (closingIndex > index + 1)
                {
                    var bracketContent = name.AsSpan(index + 1, closingIndex - index - 1).Trim();
                    if (IsImdbTag(bracketContent))
                        result.Append(name, index, closingIndex - index + 1);

                    index = closingIndex + 1;
                    continue;
                }
            }

            result.Append(name[index]);
            index++;
        }

        return NormalizeWhitespace(result.ToString());
    }

    private static string NormalizeWhitespace(string value) =>
        string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static bool TryStripBracketSuffix(string name, out string canonicalName)
    {
        canonicalName = string.Empty;
        var openingBracket = name.EndsWith(')')
            ? '('
            : name.EndsWith(']')
                ? '['
                : '\0';
        if (openingBracket == '\0')
            return false;

        var openingIndex = name.LastIndexOf(openingBracket);
        if (openingIndex <= 0 || name[openingIndex - 1] != ' ')
            return false;

        var suffix = name.AsSpan(openingIndex + 1, name.Length - openingIndex - 2).Trim();
        if (suffix.IsEmpty)
            return false;

        canonicalName = name[..openingIndex].TrimEnd();
        return canonicalName.Length > 0;
    }

    private static bool IsImdbTag(ReadOnlySpan<char> suffix) =>
        suffix.StartsWith("tt", StringComparison.OrdinalIgnoreCase)
        && suffix.Length > 2
        && suffix[2..].ToString().All(char.IsAsciiDigit);

    private static string BuildAnchoredTarget(string libraryRoot, string targetPath) =>
        "@\\" + Path.GetRelativePath(libraryRoot, targetPath);

    private sealed record MovieDirectoryLookup(string[] Files, string? Error = null);
    private sealed record SeriesDirectoryLookup(SeriesEntry[] Entries, string? Error = null);
    private sealed record SeriesEntry(string Path, string Name, bool IsLinkFile);
    private sealed record MovieMatch(string Path, string ExpectedName, string? ImdbSuffix)
    {
        public bool HasImdbSuffix => ImdbSuffix is not null;
    }
}
