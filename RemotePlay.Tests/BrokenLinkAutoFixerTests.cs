using Xunit;

namespace RemotePlay.Tests;

public sealed class BrokenLinkAutoFixerTests
{
    [Fact]
    public void TryFix_EmptyLink_RenamesOnlyLinkToUniqueAdjacentYearMovie()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies", "All");
            var target = Path.Combine(root, "@Master.Movies", "1990s", "1999 - Test Movie.mkv");
            var link = Path.Combine(linkDirectory, "2000 - Test Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1, 2, 3]);
            File.WriteAllBytes(link, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(linkDirectory, "1999 - Test Movie.rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedEmptyLink, result.Outcome);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(target, RplinkHelper.TryReadTarget(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_NonEmptyLink_RewritesStoredTargetWithoutRenamingLink()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Actors", "Test Actor", "Movies");
            var missingTarget = Path.Combine(root, "@Master.Movies", "2000s", "2000 - Test Movie.mkv");
            var existingTarget = Path.Combine(root, "@Master.Movies", "2000s", "2001 - Test Movie.mkv");
            var link = Path.Combine(linkDirectory, "2000 - Test Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(existingTarget)!);
            File.WriteAllBytes(existingTarget, [1, 2, 3]);
            File.WriteAllText(link, missingTarget);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            Assert.Equal(BrokenLinkAutoFixOutcome.RetargetedStoredPath, result.Outcome);
            Assert.Null(result.NewLinkPath);
            Assert.True(File.Exists(link));
            Assert.Equal(existingTarget, RplinkHelper.TryReadTarget(link));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_ImdbTaggedMovie_RenamesLinkWithImdbTagAndWritesAnchoredTarget()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies");
            var target = Path.Combine(
                root,
                "@Master.Movies",
                "2000s",
                "2000 - Some Movie (tt123456).mkv");
            var link = Path.Combine(linkDirectory, "2000 - Some Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1, 2, 3]);
            File.WriteAllBytes(link, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(linkDirectory, "2000 - Some Movie (tt123456).rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedImdbLink, result.Outcome);
            Assert.True(result.IsImdbTaggedTarget);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(
                @"@\@Master.Movies\2000s\2000 - Some Movie (tt123456).mkv",
                File.ReadAllText(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_NonImdbBracketAnnotation_RenamesAndMatchesNormalizedTitle()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies");
            var target = Path.Combine(
                root,
                "@Master.Movies",
                "1980s",
                "1985 - A View  to a kill.mkv");
            var link = Path.Combine(linkDirectory, "1985 - A view to a kill (Roger Moore).rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1, 2, 3]);
            File.WriteAllBytes(link, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(linkDirectory, "1985 - A view to a kill.rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedEmptyLink, result.Outcome);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(target, RplinkHelper.TryReadTarget(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_ImdbTaggedMovieWithStoredTarget_RenamesLinkAndRewritesTarget()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies");
            var missingTarget = Path.Combine(root, "@Master.Movies", "2000s", "2000 - Some Movie.mkv");
            var target = Path.Combine(
                root,
                "@Master.Movies",
                "2000s",
                "2000 - Some Movie (tt123456).mkv");
            var link = Path.Combine(linkDirectory, "2000 - Some Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1, 2, 3]);
            File.WriteAllText(link, missingTarget);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(linkDirectory, "2000 - Some Movie (tt123456).rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedImdbLink, result.Outcome);
            Assert.True(result.IsImdbTaggedTarget);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(
                @"@\@Master.Movies\2000s\2000 - Some Movie (tt123456).mkv",
                File.ReadAllText(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_WorldsGreatestDad_RenamesLinkWithImdbTag()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Comedy", "Movies");
            var target = Path.Combine(
                root,
                "@Master.Movies",
                "2000s",
                "2009 - World's Greatest Dad (tt1262981).mkv");
            var link = Path.Combine(linkDirectory, "2009 - World's Greatest Dad.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1, 2, 3]);
            File.WriteAllBytes(link, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(
                linkDirectory,
                "2009 - World's Greatest Dad (tt1262981).rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedImdbLink, result.Outcome);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(target, RplinkHelper.TryReadTarget(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_NonImdbBracketedSeriesLink_RenamesAndTargetsMatchingDecadeFolder()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Drama", "Movies");
            var seriesTarget = Path.Combine(
                root,
                "@Master.Series",
                "1970s",
                "1971 - Elisabeth R");
            var link = Path.Combine(linkDirectory, "1971 - Elisabeth R (1566).rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(seriesTarget);
            File.WriteAllBytes(link, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            var renamedLink = Path.Combine(linkDirectory, "1971 - Elisabeth R.rplink");
            Assert.Equal(BrokenLinkAutoFixOutcome.RenamedSeriesLink, result.Outcome);
            Assert.True(result.IsSeriesFolderTarget);
            Assert.Equal(renamedLink, result.NewLinkPath);
            Assert.False(File.Exists(link));
            Assert.Equal(seriesTarget, RplinkHelper.TryReadTarget(renamedLink));
            Assert.Equal(
                @"@\@Master.Series\1970s\1971 - Elisabeth R",
                File.ReadAllText(renamedLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_SeriesYearMismatch_RetargetsToUniqueImdbTaggedMasterRplink()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Drama", "Movies");
            var masterSeriesDecade = Path.Combine(root, "@Master.Series", "2000s");
            var seriesFolder = Path.Combine(root, "SeriesContent", "Jericho");
            var masterSeriesLink = Path.Combine(masterSeriesDecade, "2006 - Jericho (tt0805663).rplink");
            var brokenLink = Path.Combine(linkDirectory, "2003 - Jericho.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(seriesFolder);
            Directory.CreateDirectory(masterSeriesDecade);
            File.WriteAllText(masterSeriesLink, Path.GetRelativePath(masterSeriesDecade, seriesFolder));
            File.WriteAllBytes(brokenLink, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(brokenLink);

            Assert.Equal(BrokenLinkAutoFixOutcome.RetargetedStoredPath, result.Outcome);
            Assert.True(result.IsSeriesFolderTarget);
            Assert.Null(result.NewLinkPath);
            Assert.Equal(
                @"@\@Master.Series\2000s\2006 - Jericho (tt0805663).rplink",
                File.ReadAllText(brokenLink));
            Assert.Equal(seriesFolder, RplinkHelper.TryReadTarget(brokenLink));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_LeavesLinkUnchangedWhenAdjacentYearMatchesAreAmbiguous()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies");
            var masterMovies = Path.Combine(root, "@Master.Movies");
            var link = Path.Combine(linkDirectory, "2000 - Test Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.Combine(masterMovies, "1990s"));
            Directory.CreateDirectory(Path.Combine(masterMovies, "2000s"));
            File.WriteAllBytes(link, []);
            File.WriteAllBytes(Path.Combine(masterMovies, "1990s", "1999 - Test Movie.mkv"), [1]);
            File.WriteAllBytes(Path.Combine(masterMovies, "2000s", "2001 - Test Movie.mkv"), [1]);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            Assert.Equal(BrokenLinkAutoFixOutcome.AmbiguousMatches, result.Outcome);
            Assert.True(File.Exists(link));
            Assert.Equal(0, new FileInfo(link).Length);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryFix_LeavesEmptyLinkUnchangedWhenCorrectedNameAlreadyExists()
    {
        var root = CreateRoot();
        try
        {
            var linkDirectory = Path.Combine(root, "Genres", "Action", "Movies");
            var target = Path.Combine(root, "@Master.Movies", "1990s", "1999 - Test Movie.mkv");
            var link = Path.Combine(linkDirectory, "2000 - Test Movie.rplink");
            var collision = Path.Combine(linkDirectory, "1999 - Test Movie.rplink");
            Directory.CreateDirectory(linkDirectory);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, [1]);
            File.WriteAllBytes(link, []);
            File.WriteAllBytes(collision, []);

            var result = new BrokenLinkAutoFixer([root], [".mkv"]).TryFix(link);

            Assert.Equal(BrokenLinkAutoFixOutcome.LinkNameCollision, result.Outcome);
            Assert.True(File.Exists(link));
            Assert.True(File.Exists(collision));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "RemotePlayBrokenLinkAutoFixTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "@Master.Movies"));
        return root;
    }
}
