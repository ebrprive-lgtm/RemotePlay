using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    [Fact]
    public void ThumbnailQueueControlsUseServerEndpoints()
    {
        var appJs = ReadConcatenatedAppJs();

        Assert.Contains("/api/thumbnails/status", appJs, StringComparison.Ordinal);
        Assert.Contains("/api/thumbnails/start", appJs, StringComparison.Ordinal);
        Assert.Contains("/api/thumbnails/cancel", appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void MovieGridUsesLazyThumbnailHydration()
    {
        var appJs = ReadConcatenatedAppJs();
        var css = ReadWebAsset("styles.css");

        Assert.Contains("IntersectionObserver", appJs, StringComparison.Ordinal);
        Assert.Contains("data-thumb", appJs, StringComparison.Ordinal);
        Assert.Contains("#thumb-status", css, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoFolderRowsUseCentralYearParsingHelper()
    {
        var appJs = ReadConcatenatedAppJs();

        AssertContainsAll(
            appJs,
            "function _parseLeadingYearTitle(name)",
            "rawName.match(/^((?:19|20)\\d{2})\\s*[-–—]\\s*(.+)$/)",
            "if (!m) return { title: rawName || 'Folder', year: '' };");
    }

    [Fact]
    public void VideoFolderRowsDoNotUseBroadYearPrefixSplit()
    {
        var appJs = ReadConcatenatedAppJs();

        Assert.DoesNotContain("rawName.match(/^\\d{4}", appJs, StringComparison.Ordinal);
        Assert.DoesNotContain("rawName.split('-')", appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoFolderRowsExposeAccessibleLinkedFolderLabel()
    {
        var appJs = ReadConcatenatedAppJs();

        AssertContainsAll(
            appJs,
            "folderTypeText = f.isLink ? 'linked folder' : 'folder'",
            "aria-label=\"Open ",
            "'linked folder'",
            "'folder'");
    }

    [Fact]
    public void VideoFolderRowsKeepFoldersFirstRegardlessOfSort()
    {
        var appJs = ReadConcatenatedAppJs();

        AssertContainsAll(
            appJs,
            "// Keep folders and folder links at the top regardless of active video sort.",
            "return [..._currentFolderRows, ...sortedFiles];");
    }

    [Fact]
    public void VideoSortBreadcrumbTokensReplacePreviousSuffix()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");
        var methodStart = videoLibraryJs.IndexOf("function _videoRenderBreadcrumbTokens(", StringComparison.Ordinal);
        var methodEnd = videoLibraryJs.IndexOf("\nfunction videoClearBreadcrumbToken(", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = videoLibraryJs[methodStart..methodEnd];

        AssertContainsAll(
            method,
            "bc.querySelector('#video-breadcrumb-tokens')?.remove();",
            "tokenContainer.id = 'video-breadcrumb-tokens';",
            "bc.appendChild(tokenContainer);");
        Assert.DoesNotContain("bc.innerHTML +=", method, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoSearchBreadcrumbShowsSingleMasterLibrarySourceAndQuery()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");

        AssertContainsAll(
            videoLibraryJs,
            "function _videoSearchResultSource(data)",
            "file.path",
            "@Master\\.(?:Movies|Series|Anime)",
            "Search Results from ${esc(searchSource)} containing",
            "videoClearBreadcrumbToken('search')");
    }

    [Fact]
    public void VideoSearchBreadcrumbUsesCurrentFolderOutsideMasterLibraries()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");

        AssertContainsAll(
            videoLibraryJs,
            "function _videoSearchScopeLabel()",
            "const directory = currentDir ? _decodePath(currentDir) : null;",
            "return masterLibrary || parts[parts.length - 1] || '';",
            "return _videoSearchScopeLabel();");
    }

    [Fact]
    public void VideoRootSearchBreadcrumbUsesVideoRootAsItsSource()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");

        AssertContainsAll(
            videoLibraryJs,
            "function _videoSearchResultSource(data)",
            "if (!currentDir) return 'Video Root';",
            "Search Results from <span class=\"video-search-source\">");
    }

    [Fact]
    public void VideoSearchStylesLibrarySourceAndHidesImdbIdsOnlyFromVisibleTitles()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");
        var css = ReadWebAsset("styles.css");

        AssertContainsAll(
            videoLibraryJs,
            "class=\"video-search-source\"",
            "function _videoVisualTitle(name)",
            @"replace(/\s*\(tt\d+\)/gi, '')",
            "const visualName = _videoVisualTitle(displayName);",
            "esc(visualName)",
            "data-recent-video-title=\"' + esc(title) + '\"",
            @"name:\'' + esc(title)");
        Assert.Contains(".video-search-source{color:var(--path-link,#00d4aa)}", css, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoSearchUsesSelectedFolderAndClearsBackToIt()
    {
        var libraryJs = ReadWebAsset("app-library.js");
        var playbackJs = ReadWebAsset("app-playback.js");
        var videoLibraryJs = ReadWebAsset("app-video-library.js");

        Assert.Contains("if (currentDir) params.set('dir', currentDir);", libraryJs, StringComparison.Ordinal);
        Assert.Contains("browse(currentDir);", playbackJs, StringComparison.Ordinal);
        Assert.Contains("browse(currentDir);", videoLibraryJs, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoSearchFolderContextKeepsItsFullDirectoryForCopyPath()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");

        AssertContainsAll(
            videoLibraryJs,
            "folderDir: folder.dir || '',",
            @"_showFolderCtxMenu(event,\'' + folderDirJs + '\',\'' + searchFolderJs + '\',true)");
    }

    [Fact]
    public void VideoListSortingUsesConsistentAscendingAndDescendingDirection()
    {
        var videoLibraryJs = ReadWebAsset("app-video-library.js");
        var methodStart = videoLibraryJs.IndexOf("function _sortedFiles(files) {", StringComparison.Ordinal);
        var methodEnd = videoLibraryJs.IndexOf("\nfunction _filteredFiles(", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);
        var method = videoLibraryJs[methodStart..methodEnd];

        AssertContainsAll(
            method,
            "const direction = _videoSortDir === 'desc' ? -1 : 1;",
            "((Number(a.duration)||0) - (Number(b.duration)||0)) * direction",
            "const r = ya.localeCompare(yb) ||",
            "((Number(a.progress)||0) - (Number(b.progress)||0)) * direction",
            ".localeCompare(b.displayName||b.name||'') * direction");
        Assert.DoesNotContain("asc ? -r : r", method, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoFolderRowsWireYearColumnAndTrimmedTitle()
    {
        var appJs = ReadConcatenatedAppJs();

        AssertContainsAll(
            appJs,
            "const folderName = f.folderDisplayName || f.displayName || 'Folder';",
            "const folderYear = f.folderDisplayYear || '';",
            "<div class=\"vlc-year\">' + esc(folderYear) + '</div>");
    }

    [Fact]
    public void VideoFolderRowsHaveDedicatedListViewStyling()
    {
        var css = ReadWebAsset("styles.css");

        AssertContainsAll(
            css,
            ".movie-grid.list-view .movie-card.video-folder-row",
            ".movie-grid.list-view .movie-card.video-folder-row-link",
            ".movie-grid.list-view .movie-card.video-folder-row .vlc-cb{opacity:.4}",
            ".movie-grid.list-view .movie-card.video-folder-row .vlc-cb{pointer-events:none}");
    }
}
