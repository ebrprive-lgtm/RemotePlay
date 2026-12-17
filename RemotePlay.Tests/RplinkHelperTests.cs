using System.IO;
using System.Runtime.ExceptionServices;
using Xunit;
using RemotePlay;

namespace RemotePlay.Tests;

public class RplinkHelperTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());

    public RplinkHelperTests() => Directory.CreateDirectory(_tempDir);

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    // -- IsRplinkFile ---------------------------------------------------------

    [Fact]
    public void IsRplinkFile_WithRplinkExtension_ReturnsTrue()
    {
        Assert.True(RplinkHelper.IsRplinkFile("movie.rplink"));
    }

    [Fact]
    public void IsRplinkFile_WithUppercaseExtension_ReturnsTrue()
    {
        Assert.True(RplinkHelper.IsRplinkFile("movie.RPLINK"));
    }

    [Fact]
    public void IsRplinkFile_WithDifferentExtension_ReturnsFalse()
    {
        Assert.False(RplinkHelper.IsRplinkFile("movie.mp4"));
    }

    [Theory]
    [InlineData("1942 - SeriesTitle", "1940s")]
    [InlineData("1974 - MovieTitle", "1970s")]
    public void GetMasterLibraryTargetDirectory_UsesDecadeForYearPrefixedNames(
        string itemName,
        string expectedDecade)
    {
        var masterLibrary = Path.Combine(_tempDir, "@Master.Movies");

        Assert.Equal(
            Path.Combine(masterLibrary, expectedDecade),
            RplinkHelper.GetMasterLibraryTargetDirectory(masterLibrary, itemName));
    }

    [Fact]
    public void GetMasterLibraryTargetDirectory_WithoutYearKeepsOriginalLocation()
    {
        var masterLibrary = Path.Combine(_tempDir, "@Master.Movies");

        Assert.Equal(
            masterLibrary,
            RplinkHelper.GetMasterLibraryTargetDirectory(masterLibrary, "MovieTitle"));
    }

    // -- TryReadTargetRaw -----------------------------------------------------

    [Fact]
    public void TryReadTargetRaw_WithAbsolutePath_ReturnsThatPath()
    {
        var targetPath = @"C:\movies\film.mkv";
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, targetPath);

        var result = RplinkHelper.TryReadTargetRaw(linkPath);

        Assert.Equal(targetPath, result);
    }

    [Fact]
    public void TryReadTargetRaw_WithRelativePath_ReturnsAbsolutePath()
    {
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, "film.mkv");

        var result = RplinkHelper.TryReadTargetRaw(linkPath);

        Assert.Equal(Path.Combine(_tempDir, "film.mkv"), result);
    }

    [Fact]
    public void TryReadTargetRaw_WithQuotedAbsolutePath_ReturnsUnquotedPath()
    {
        var targetPath = Path.Combine(_tempDir, "quoted.mkv");
        var linkPath = Path.Combine(_tempDir, "quoted_link.rplink");
        File.WriteAllText(linkPath, $"\"{targetPath}\"");

        var result = RplinkHelper.TryReadTargetRaw(linkPath);

        Assert.Equal(targetPath, result);
    }

    [Fact]
    public void TryReadTargetRaw_WithTrailingExtraQuote_ReturnsNormalizedPath()
    {
        var targetPath = Path.Combine(_tempDir, "quoted2.mkv");
        var linkPath = Path.Combine(_tempDir, "quoted2_link.rplink");
        File.WriteAllText(linkPath, $"\"{targetPath}\"\"");

        var result = RplinkHelper.TryReadTargetRaw(linkPath);

        Assert.Equal(targetPath, result);
    }

    [Fact]
    public void TryReadTargetRaw_EmptyFileWithoutMatch_ReturnsExpectedMoviePattern()
    {
        var libraryRoot = Path.Combine(_tempDir, "EmptyLinkLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "link.rplink");
        File.WriteAllText(linkPath, "   ");

        var expectedPattern = Path.Combine(masterMovies, "link.*");
        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(expectedPattern, RplinkHelper.TryReadTargetRaw(linkPath));
        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(expectedPattern, inspection.ResolvedTarget);
    }

    [Fact]
    public void TryReadTargetRaw_NonExistentFile_ReturnsNull()
    {
        Assert.Null(RplinkHelper.TryReadTargetRaw(Path.Combine(_tempDir, "missing.rplink")));
    }

    // -- IsTargetFolder -------------------------------------------------------

    [Fact]
    public void IsTargetFolder_WhenTargetIsExistingDirectory_ReturnsTrue()
    {
        var subDir = Path.Combine(_tempDir, "subdir");
        Directory.CreateDirectory(subDir);
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, subDir);

        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void IsTargetFolder_WhenTargetIsExistingFile_ReturnsFalse()
    {
        var filePath = Path.Combine(_tempDir, "video.mkv");
        File.WriteAllText(filePath, "data");
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, filePath);

        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    // -- TryReadTarget --------------------------------------------------------

    [Fact]
    public void TryReadTarget_WhenTargetFileExists_ReturnsPath()
    {
        var filePath = Path.Combine(_tempDir, "video.mkv");
        File.WriteAllText(filePath, "data");
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, filePath);

        Assert.Equal(filePath, RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithAtPrefixedPath_ResolvesAgainstNearestMasterRoot()
    {
        var libraryRoot = Path.Combine(_tempDir, "LibraryRoot");
        var masterRoot = Path.Combine(libraryRoot, "@Master.Movies");
        var nested = Path.Combine(libraryRoot, "Genre - Comedy", "Movies");
        Directory.CreateDirectory(masterRoot);
        Directory.CreateDirectory(nested);

        var targetFile = Path.Combine(masterRoot, "1941 - Abbott And Costello Buck Privates.mp4");
        File.WriteAllText(targetFile, "data");

        var linkPath = Path.Combine(nested, "1941 - Abbott And Costello Buck Privates.rplink");
        File.WriteAllText(linkPath, "@\\@Master.Movies\\1941 - Abbott And Costello Buck Privates.mp4");

        var result = RplinkHelper.TryReadTarget(linkPath);

        Assert.Equal(targetFile, result);
    }

    [Fact]
    public void TryReadTarget_WithAtPrefixedDecadeMoviePath_ResolvesAgainstNearestMasterRoot()
    {
        var libraryRoot = Path.Combine(_tempDir, "DecadeAnchoredLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var decadeMovies = Path.Combine(masterMovies, "1940s");
        var linkDirectory = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(decadeMovies);
        Directory.CreateDirectory(linkDirectory);

        var movieName = "1942 - MovieTitle";
        var targetFile = Path.Combine(decadeMovies, movieName + ".mp4");
        File.WriteAllText(targetFile, "data");

        var linkPath = Path.Combine(linkDirectory, movieName + ".rplink");
        File.WriteAllText(linkPath, @"@\@Master.Movies\1940s\1942 - MovieTitle.mp4");

        Assert.Equal(targetFile, RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithAtPrefixedMoviePath_SkipsNearbySeriesDecoyRoot()
    {
        var libraryRoot = Path.Combine(_tempDir, "AnchoredMovieDecoyLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var decoySeries = Path.Combine(libraryRoot, "Genres", "@Master.Series");
        var linkDirectory = Path.Combine(libraryRoot, "Genres", "Action", "Movies");
        var movieName = "2000 - Some Movie (tt123456).mkv";
        var targetFile = Path.Combine(masterMovies, "2000s", movieName);
        Directory.CreateDirectory(Path.GetDirectoryName(targetFile)!);
        Directory.CreateDirectory(decoySeries);
        Directory.CreateDirectory(linkDirectory);
        File.WriteAllText(targetFile, "movie");

        var linkPath = Path.Combine(linkDirectory, "2000 - Some Movie.mkv.rplink");
        File.WriteAllText(linkPath, @"@\@Master.Movies\2000s\2000 - Some Movie (tt123456).mkv");

        Assert.Equal(targetFile, RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void InspectTarget_NestedRplinkCycle_ReturnsUnreadableLink()
    {
        var linkDirectory = Path.Combine(_tempDir, "NestedRplinkCycle");
        Directory.CreateDirectory(linkDirectory);
        var firstLink = Path.Combine(linkDirectory, "first.rplink");
        var secondLink = Path.Combine(linkDirectory, "second.rplink");
        File.WriteAllText(firstLink, Path.GetFileName(secondLink));
        File.WriteAllText(secondLink, Path.GetFileName(firstLink));

        var inspection = RplinkHelper.InspectTarget(firstLink);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.UnreadableLink, inspection.Status);
        Assert.Contains("cycle", inspection.Details, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void InspectTarget_WithLegacyFlatMoviePath_ResolvesToDecadeFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "LegacyFlatMovieLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var movieName = "1942 - MovieTitle";
        var decadeTarget = Path.Combine(masterMovies, "1940s", movieName + ".mp4");
        var linkPath = Path.Combine(libraryRoot, "Links", "movie-link.rplink");
        Directory.CreateDirectory(Path.GetDirectoryName(decadeTarget)!);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.WriteAllText(decadeTarget, "movie");
        File.WriteAllText(linkPath, Path.Combine(masterMovies, movieName + ".mp4"));

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(decadeTarget, inspection.ResolvedTarget);
        Assert.Equal(decadeTarget, RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void InspectTarget_WithLegacyFlatSeriesPath_ResolvesToDecadeFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "LegacyFlatSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var seriesName = "2019 - SeriesTitle";
        var decadeTarget = Path.Combine(masterSeries, "2010s", seriesName);
        var linkPath = Path.Combine(libraryRoot, "Links", "series-link.rplink");
        Directory.CreateDirectory(decadeTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.WriteAllText(linkPath, Path.Combine(masterSeries, seriesName));

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(decadeTarget, inspection.ResolvedTarget);
        Assert.Equal(decadeTarget, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_WithLegacyFlatAnimePath_ResolvesToDecadeFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "LegacyFlatAnimeLibrary");
        var masterAnime = Path.Combine(libraryRoot, "@Master.Anime");
        var animeName = "2019 - AnimeTitle";
        var decadeTarget = Path.Combine(masterAnime, "2010s", animeName);
        var linkPath = Path.Combine(libraryRoot, "Links", "anime-link.rplink");
        Directory.CreateDirectory(decadeTarget);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.WriteAllText(linkPath, Path.Combine(masterAnime, animeName));

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(decadeTarget, inspection.ResolvedTarget);
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_DoesNotResolveLegacyMovieNameOutsideMasterFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "UnrelatedMovieLibrary");
        var decadeTarget = Path.Combine(libraryRoot, "@Master.Movies", "1940s", "1942 - MovieTitle.mp4");
        var staleTarget = Path.Combine(libraryRoot, "OldMovies", "1942 - MovieTitle.mp4");
        var linkPath = Path.Combine(libraryRoot, "Links", "movie-link.rplink");
        Directory.CreateDirectory(Path.GetDirectoryName(decadeTarget)!);
        Directory.CreateDirectory(Path.GetDirectoryName(linkPath)!);
        File.WriteAllText(decadeTarget, "movie");
        File.WriteAllText(linkPath, staleTarget);

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Null(RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithSeriesDirective_ResolvesToFolderNamedAfterLink()
    {
        var libraryRoot = Path.Combine(_tempDir, "SeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var links = Path.Combine(libraryRoot, "Links");
        var expectedFolder = Path.Combine(masterSeries, "1970 - Whatever");
        Directory.CreateDirectory(Path.Combine(libraryRoot, "@Master.Movies"));
        Directory.CreateDirectory(links);
        Directory.CreateDirectory(expectedFolder);
        Directory.CreateDirectory(Path.Combine(masterSeries, "1970s", "1970 - Whatever"));

        var linkPath = Path.Combine(links, "1970 - Whatever.rplink");
        File.WriteAllText(linkPath, "@series");

        Assert.Equal(expectedFolder, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithSeriesDirective_FindsSeriesInDecadeFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "DecadeSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var links = Path.Combine(libraryRoot, "Genres", "Action", "Movies");
        var seriesName = "1942 - SeriesTitle";
        var seriesTarget = Path.Combine(masterSeries, "1940s", seriesName);
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, seriesName + ".rplink");
        File.WriteAllText(linkPath, "@Series");

        Assert.Equal(seriesTarget, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_WithSeriesDirective_FallsBackToAnimeLibrary()
    {
        var libraryRoot = Path.Combine(_tempDir, "AnimeSeriesLibrary");
        var animeTarget = Path.Combine(libraryRoot, "@Master.Anime", "1980s", "1984 - Anime Series");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(animeTarget);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "1984 - Anime Series.rplink");
        File.WriteAllText(linkPath, "@Series");

        var inspection = RplinkHelper.InspectTarget(linkPath, new RplinkHelper.TargetLookupCache());

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(animeTarget, inspection.ResolvedTarget);
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_WithSeriesInBothLibraries_PrefersMasterSeries()
    {
        var libraryRoot = Path.Combine(_tempDir, "SeriesPriorityLibrary");
        var seriesTarget = Path.Combine(libraryRoot, "@Master.Series", "Shared Series");
        var animeTarget = Path.Combine(libraryRoot, "@Master.Anime", "Shared Series");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(animeTarget);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "Shared Series.rplink");
        File.WriteAllText(linkPath, "@Series");

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(seriesTarget, inspection.ResolvedTarget);
    }

    [Fact]
    public void InspectTarget_WithNestedConfiguredRoot_UsesAncestorMasterLibraries()
    {
        var libraryRoot = Path.Combine(_tempDir, "NestedConfiguredRootLibrary");
        var configuredRoot = Path.Combine(libraryRoot, "Genres");
        var seriesTarget = Path.Combine(libraryRoot, "@Master.Series", "2010s", "2014 - Gotham");
        var linkDirectory = Path.Combine(configuredRoot, "Action", "Movies");
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(linkDirectory);

        var linkPath = Path.Combine(linkDirectory, "2014 - Gotham.rplink");
        File.WriteAllText(linkPath, "@Series");

        var inspection = RplinkHelper.InspectTarget(
            linkPath,
            new RplinkHelper.TargetLookupCache(),
            configuredRoot);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(seriesTarget, inspection.ResolvedTarget);
    }

    [Fact]
    public void InspectTarget_MissingSeriesPathDoesNotThrowDirectoryNotFound()
    {
        var libraryRoot = Path.Combine(_tempDir, "MissingSeriesRootLibrary");
        var configuredRoot = Path.Combine(libraryRoot, "Genres");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var linkDirectory = Path.Combine(configuredRoot, "Action", "Movies");
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(linkDirectory);

        var linkPath = Path.Combine(linkDirectory, "2022 - Naomi.rplink");
        File.WriteAllText(linkPath, "@Series");
        var missingSeriesRoot = Path.Combine(libraryRoot, "@Master.Series");
        var threwDirectoryNotFound = false;
        EventHandler<FirstChanceExceptionEventArgs> firstChanceHandler = (_, args) =>
        {
            if (args.Exception is DirectoryNotFoundException exception
                && exception.Message.Contains(missingSeriesRoot, StringComparison.OrdinalIgnoreCase))
            {
                threwDirectoryNotFound = true;
            }
        };

        RplinkHelper.RplinkTargetInspection inspection;
        AppDomain.CurrentDomain.FirstChanceException += firstChanceHandler;
        try
        {
            inspection = RplinkHelper.InspectTarget(
                linkPath,
                new RplinkHelper.TargetLookupCache(),
                configuredRoot);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= firstChanceHandler;
        }

        Assert.False(threwDirectoryNotFound);
        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(
            Path.Combine(missingSeriesRoot, "2020s", "2022 - Naomi"),
            inspection.ResolvedTarget);
    }

    [Fact]
    public void InspectTarget_WithMissingSeriesDirective_ReturnsMissingFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "MissingSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "1970 - Missing.Series.rplink");
        File.WriteAllText(linkPath, "@Series");

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(
            Path.Combine(masterSeries, "1970s", "1970 - Missing.Series"),
            inspection.ResolvedTarget);
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithMovieDirective_SelectsFirstSupportedMovieFile()
    {
        var libraryRoot = Path.Combine(_tempDir, "MovieLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var movieName = "1971 - MovieName";
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(links);
        var decadeMovies = Path.Combine(masterMovies, "1970s");
        Directory.CreateDirectory(decadeMovies);

        var expectedMovie = Path.Combine(masterMovies, movieName + ".avi");
        File.WriteAllText(Path.Combine(masterMovies, movieName + ".mp4"), "mp4");
        File.WriteAllText(Path.Combine(decadeMovies, movieName + ".mkv"), "decade mkv");
        File.WriteAllText(expectedMovie, "avi");
        File.WriteAllText(Path.Combine(masterMovies, movieName + ".nfo"), "metadata");

        var linkPath = Path.Combine(links, movieName + ".rplink");
        File.WriteAllText(linkPath, "@Movie");

        Assert.Equal(expectedMovie, RplinkHelper.TryReadTarget(linkPath));
        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithMovieDirective_FindsVideoInDecadeFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "DecadeMovieLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var movieName = "1942 - MovieTitle";
        var decadeMovies = Path.Combine(masterMovies, "1940s");
        var moviePath = Path.Combine(decadeMovies, movieName + ".mov");
        Directory.CreateDirectory(decadeMovies);
        Directory.CreateDirectory(links);
        File.WriteAllText(Path.Combine(masterMovies, movieName + ".nfo"), "metadata");
        File.WriteAllText(moviePath, "movie");

        var linkPath = Path.Combine(links, movieName + ".rplink");
        File.WriteAllText(linkPath, "@Movie");

        Assert.Equal(moviePath, RplinkHelper.TryReadTarget(linkPath));
        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_WithMissingMovieDirective_ReturnsExpectedWildcardAsMissing()
    {
        var libraryRoot = Path.Combine(_tempDir, "MissingMovieLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "1972 - MissingMovie.rplink");
        File.WriteAllText(linkPath, "@Movie");

        var expectedPattern = Path.Combine(masterMovies, "1970s", "1972 - MissingMovie.*");
        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(expectedPattern, RplinkHelper.TryReadTargetRaw(linkPath));
        Assert.Null(RplinkHelper.TryReadTarget(linkPath));
        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(expectedPattern, inspection.ResolvedTarget);
        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithEmptyLink_PrefersMatchingSeriesFolder()
    {
        var libraryRoot = Path.Combine(_tempDir, "AutoSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var seriesName = "1973 - Auto Series";
        var seriesTarget = Path.Combine(masterSeries, seriesName);
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(links);
        File.WriteAllText(Path.Combine(masterMovies, seriesName + ".mp4"), "movie");

        var linkPath = Path.Combine(links, seriesName + ".rplink");
        File.WriteAllText(linkPath, string.Empty);

        Assert.Equal(seriesTarget, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithEmptyLink_FindsDecadeSeriesBeforeMovie()
    {
        var libraryRoot = Path.Combine(_tempDir, "AutoDecadeSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var seriesName = "1942 - SeriesTitle";
        var seriesTarget = Path.Combine(masterSeries, "1940s", seriesName);
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(links);
        File.WriteAllText(Path.Combine(masterMovies, seriesName + ".mp4"), "movie");

        var linkPath = Path.Combine(links, seriesName + ".rplink");
        File.WriteAllText(linkPath, string.Empty);

        Assert.Equal(seriesTarget, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void InspectTarget_YearPrefixedMovieInMoviesFolderSkipsRecursiveSeriesLookup()
    {
        var libraryRoot = Path.Combine(_tempDir, "YearPrefixedMovieFolderLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterAnime = Path.Combine(libraryRoot, "@Master.Anime");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Genres", "Action", "Movies");
        var movieName = "1958 - The Vikings";
        var moviePath = Path.Combine(masterMovies, "1950s", movieName + ".mkv");
        var linkPath = Path.Combine(links, movieName + ".rplink");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(masterAnime);
        Directory.CreateDirectory(Path.GetDirectoryName(moviePath)!);
        Directory.CreateDirectory(links);
        File.WriteAllText(moviePath, "movie");
        File.WriteAllText(linkPath, string.Empty);

        var recursiveSeriesLookupStarted = false;
        void CaptureLookupLog(string level, string category, string line)
        {
            if (category == "RplinkLookup"
                && line.Contains("Recursive series lookup started:", StringComparison.Ordinal)
                && (line.Contains(masterSeries, StringComparison.OrdinalIgnoreCase)
                    || line.Contains(masterAnime, StringComparison.OrdinalIgnoreCase)))
            {
                recursiveSeriesLookupStarted = true;
            }
        }

        Logger.LineWritten += CaptureLookupLog;
        RplinkHelper.RplinkTargetInspection inspection;
        try
        {
            inspection = RplinkHelper.InspectTarget(linkPath, new RplinkHelper.TargetLookupCache());
        }
        finally
        {
            Logger.LineWritten -= CaptureLookupLog;
        }

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(moviePath, inspection.ResolvedTarget);
        Assert.False(recursiveSeriesLookupStarted);
    }

    [Fact]
    public void TryReadTarget_WithEmptyLink_FindsNestedSeriesBeforeMovie()
    {
        var libraryRoot = Path.Combine(_tempDir, "AutoNestedSeriesLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var seriesName = "Auto Series";
        var seriesTarget = Path.Combine(masterSeries, "Drama", "International", seriesName);
        Directory.CreateDirectory(seriesTarget);
        Directory.CreateDirectory(Path.Combine(masterMovies, "Drama"));
        Directory.CreateDirectory(links);
        File.WriteAllText(Path.Combine(masterMovies, "Drama", seriesName + ".mp4"), "movie");

        var linkPath = Path.Combine(links, seriesName + ".rplink");
        File.WriteAllText(linkPath, string.Empty);

        Assert.Equal(seriesTarget, RplinkHelper.TryReadTarget(linkPath));
        Assert.True(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithEmptyLinkAndNoSeries_ResolvesSupportedMovieExtension()
    {
        var libraryRoot = Path.Combine(_tempDir, "AutoMovieLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var movieName = "1974 - Auto Movie";
        var decadeMovies = Path.Combine(masterMovies, "1970s");
        Directory.CreateDirectory(decadeMovies);
        Directory.CreateDirectory(links);

        var moviePath = Path.Combine(decadeMovies, movieName + ".flv");
        File.WriteAllText(moviePath, "movie");
        var linkPath = Path.Combine(links, movieName + ".rplink");
        File.WriteAllText(linkPath, " \r\n");

        Assert.Equal(moviePath, RplinkHelper.TryReadTarget(linkPath));
        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WithEmptyLink_FindsNestedMovieWhenNoSeriesMatches()
    {
        var libraryRoot = Path.Combine(_tempDir, "AutoNestedMovieLibrary");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        var movieName = "Auto Movie";
        var moviePath = Path.Combine(masterMovies, "Drama", "International", movieName + ".mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(moviePath)!);
        Directory.CreateDirectory(Path.Combine(libraryRoot, "@Master.Series"));
        Directory.CreateDirectory(links);
        File.WriteAllText(moviePath, "movie");

        var linkPath = Path.Combine(links, movieName + ".rplink");
        File.WriteAllText(linkPath, string.Empty);

        Assert.Equal(moviePath, RplinkHelper.TryReadTarget(linkPath));
        Assert.False(RplinkHelper.IsTargetFolder(linkPath));
    }

    [Fact]
    public void TryReadTarget_WhenTargetDoesNotExist_ReturnsNull()
    {
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        File.WriteAllText(linkPath, Path.Combine(_tempDir, "ghost.mkv"));

        Assert.Null(RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void TryReadTarget_WhenTargetFileExistsAndPathIsQuoted_ReturnsPath()
    {
        var filePath = Path.Combine(_tempDir, "video_quoted.mkv");
        File.WriteAllText(filePath, "data");
        var linkPath = Path.Combine(_tempDir, "quoted_target_link.rplink");
        File.WriteAllText(linkPath, $"\"{filePath}\"\"");

        Assert.Equal(filePath, RplinkHelper.TryReadTarget(linkPath));
    }

    [Fact]
    public void InspectTarget_WhenTargetExists_ReturnsResolved()
    {
        var filePath = Path.Combine(_tempDir, "video2.mkv");
        File.WriteAllText(filePath, "data");
        var linkPath = Path.Combine(_tempDir, "link2.rplink");
        File.WriteAllText(linkPath, filePath);

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(filePath, inspection.ResolvedTarget);
    }

    [Fact]
    public void InspectTarget_WhenTargetMissing_ReturnsMissing()
    {
        var missingPath = Path.Combine(_tempDir, "ghost2.mkv");
        var linkPath = Path.Combine(_tempDir, "link3.rplink");
        File.WriteAllText(linkPath, missingPath);

        var firstChanceFileNotFound = false;
        EventHandler<FirstChanceExceptionEventArgs> handler = (_, args) =>
        {
            if (args.Exception is FileNotFoundException exception
                && exception.Message.Contains(missingPath, StringComparison.OrdinalIgnoreCase))
            {
                firstChanceFileNotFound = true;
            }
        };
        AppDomain.CurrentDomain.FirstChanceException += handler;
        RplinkHelper.RplinkTargetInspection inspection;
        try
        {
            inspection = RplinkHelper.InspectTarget(linkPath);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= handler;
        }

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(missingPath, inspection.ResolvedTarget);
        Assert.False(firstChanceFileNotFound);
    }

    [Fact]
    public void InspectTarget_WithCachedMovieFallback_ResolvesNestedTarget()
    {
        var libraryRoot = Path.Combine(_tempDir, "CachedMovieLibrary");
        var movieDirectory = Path.Combine(libraryRoot, "@Master.Movies");
        var nestedMovie = Path.Combine(movieDirectory, "Archive", "Cached Movie.mkv");
        var linksDirectory = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(Path.GetDirectoryName(nestedMovie)!);
        Directory.CreateDirectory(linksDirectory);
        File.WriteAllText(nestedMovie, "data");

        var linkPath = Path.Combine(linksDirectory, "Cached Movie.rplink");
        File.WriteAllText(linkPath, "@Movie");
        var cache = new RplinkHelper.TargetLookupCache();

        var inspection = RplinkHelper.InspectTarget(linkPath, cache);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(nestedMovie, inspection.ResolvedTarget);
    }

    [Fact]
    public void TargetLookupCache_ClearRefreshesWarmedMasterLibrarySnapshot()
    {
        var libraryRoot = Path.Combine(_tempDir, "WarmedMovieLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterAnime = Path.Combine(libraryRoot, "@Master.Anime");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(masterAnime);
        Directory.CreateDirectory(masterMovies);
        var cache = new RplinkHelper.TargetLookupCache();

        cache.WarmUp(libraryRoot);

        var addedMovie = Path.Combine(masterMovies, "Archive", "Added Movie.mkv");
        Directory.CreateDirectory(Path.GetDirectoryName(addedMovie)!);
        File.WriteAllText(addedMovie, "data");
        Assert.Null(cache.FindMatchingMovieFile(masterMovies, "Added Movie", out _));

        cache.Clear();

        Assert.Equal(addedMovie, cache.FindMatchingMovieFile(masterMovies, "Added Movie", out _));
    }

    [Fact]
    public void InspectTarget_WithCachedSeriesFallback_ResolvesNestedTarget()
    {
        var libraryRoot = Path.Combine(_tempDir, "CachedSeriesLibrary");
        var seriesDirectory = Path.Combine(libraryRoot, "@Master.Series");
        var nestedSeries = Path.Combine(seriesDirectory, "Archive", "Cached Series");
        var linksDirectory = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(nestedSeries);
        Directory.CreateDirectory(linksDirectory);

        var linkPath = Path.Combine(linksDirectory, "Cached Series.rplink");
        File.WriteAllText(linkPath, "@Series");
        var cache = new RplinkHelper.TargetLookupCache();

        var inspection = RplinkHelper.InspectTarget(linkPath, cache);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Resolved, inspection.Status);
        Assert.Equal(nestedSeries, inspection.ResolvedTarget);
    }

    [Fact]
    public void InspectTarget_WhenEmptyLinkHasNoMatch_ReturnsMissingMoviePattern()
    {
        var libraryRoot = Path.Combine(_tempDir, "EmptyLinkInspectionLibrary");
        var masterSeries = Path.Combine(libraryRoot, "@Master.Series");
        var masterMovies = Path.Combine(libraryRoot, "@Master.Movies");
        var links = Path.Combine(libraryRoot, "Links");
        Directory.CreateDirectory(masterSeries);
        Directory.CreateDirectory(masterMovies);
        Directory.CreateDirectory(links);

        var linkPath = Path.Combine(links, "empty.rplink");
        File.WriteAllText(linkPath, " ");
        var expectedPattern = Path.Combine(masterMovies, "empty.*");

        var inspection = RplinkHelper.InspectTarget(linkPath);

        Assert.Equal(RplinkHelper.RplinkTargetStatus.Missing, inspection.Status);
        Assert.Equal(expectedPattern, inspection.ResolvedTarget);
    }

    // -- Create ---------------------------------------------------------------

    [Fact]
    public void Create_WritesTargetPathToFile()
    {
        var linkPath = Path.Combine(_tempDir, "link.rplink");
        var targetPath = @"C:\movies\film.mkv";

        RplinkHelper.Create(linkPath, targetPath);

        Assert.Equal(targetPath, File.ReadAllText(linkPath));
    }

    [Fact]
    public void Create_WithEmptyLinkPath_Throws()
    {
        Assert.Throws<ArgumentException>(() => RplinkHelper.Create("", @"C:\target.mkv"));
    }

    // -- MakeRelativeIfPossible -----------------------------------------------

    [Fact]
    public void MakeRelativeIfPossible_SameVolume_ReturnsRelativePath()
    {
        var linkPath = Path.Combine(_tempDir, "sub", "link.rplink");
        var targetPath = Path.Combine(_tempDir, "sub", "video.mkv");

        var result = RplinkHelper.MakeRelativeIfPossible(linkPath, targetPath);

        Assert.Equal("video.mkv", result);
    }
}
