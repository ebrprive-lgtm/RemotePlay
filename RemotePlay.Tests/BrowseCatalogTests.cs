using Xunit;

namespace RemotePlay.Tests;

public sealed class BrowseCatalogTests
{
    [Fact]
    public void TryReadDirectory_ReturnsCachedFoldersAndPagedFiles()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "RemotePlayBrowseCatalogTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var databasePath = Path.Combine(temporaryDirectory, "browse-catalog.sqlite3");
            var scope = Path.Combine(temporaryDirectory, "Genres");
            var action = Path.Combine(scope, "Action");
            var catalog = new BrowseCatalog(databasePath);
            using (var rebuild = catalog.BeginRebuild())
            {
                rebuild.ReplaceDirectory(scope,
                [
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.Folder, "Action", action),
                ]);
                rebuild.ReplaceDirectory(action,
                [
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.File, "Movie 1", Path.Combine(action, "Movie 1.mkv")),
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.File, "Movie 2", Path.Combine(action, "Movie 2.mkv"), IsLink: true),
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.File, "Movie 3", Path.Combine(action, "Movie 3.mkv")),
                ]);
                rebuild.Commit();
            }

            Assert.True(catalog.TryReadDirectory(scope, 0, 10, out var scopeSnapshot));
            Assert.NotNull(scopeSnapshot);
            Assert.Equal("Action", Assert.Single(scopeSnapshot.Folders).Name);

            Assert.True(catalog.TryReadDirectory(action, 1, 1, out var page));
            Assert.NotNull(page);
            Assert.Equal(3, page.TotalFiles);
            Assert.Equal("Movie 2", Assert.Single(page.Files).Name);
            Assert.True(page.Files[0].IsLink);
            Assert.False(catalog.TryReadDirectory(Path.Combine(scope, "Missing"), 0, 10, out _));
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }

    [Fact]
    public void Rebuild_KeepsPreviousSnapshotVisibleUntilCommit()
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "RemotePlayBrowseCatalogTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporaryDirectory);
        try
        {
            var catalog = new BrowseCatalog(Path.Combine(temporaryDirectory, "browse-catalog.sqlite3"));
            var scope = Path.Combine(temporaryDirectory, "Actors");
            var actor = Path.Combine(scope, "Actor");
            using (var initialBuild = catalog.BeginRebuild())
            {
                initialBuild.ReplaceDirectory(scope, []);
                initialBuild.ReplaceDirectory(actor,
                [
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.File, "Old movie", Path.Combine(actor, "Old movie.mkv")),
                ]);
                initialBuild.Commit();
            }

            using (var refresh = catalog.BeginRebuild())
            {
                refresh.ReplaceDirectory(scope, []);
                refresh.ReplaceDirectory(actor,
                [
                    new BrowseCatalogEntry(BrowseCatalogEntryKind.File, "New movie", Path.Combine(actor, "New movie.mkv")),
                ]);

                Assert.True(catalog.TryReadDirectory(actor, 0, 10, out var oldSnapshot));
                Assert.Equal("Old movie", Assert.Single(oldSnapshot!.Files).Name);
                refresh.Commit();
            }

            Assert.True(catalog.TryReadDirectory(actor, 0, 10, out var newSnapshot));
            Assert.Equal("New movie", Assert.Single(newSnapshot!.Files).Name);
        }
        finally
        {
            Directory.Delete(temporaryDirectory, recursive: true);
        }
    }
}
