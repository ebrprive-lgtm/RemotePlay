using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    [Fact]
    public void IndexReferencesExtractedStylesheet()
    {
        var html = ReadWebAsset("index.html");

        Assert.Contains("href=\"/styles.css", html, StringComparison.Ordinal);
    }

    [Fact]
    public void IndexReferencesExtractedScript()
    {
        var html = ReadWebAsset("index.html");

        Assert.Contains("src=\"/app.js", html, StringComparison.Ordinal);
    }

    [Fact]
    public void IndexLinksSettingsPage()
    {
        var html = ReadWebAsset("index.html");

        Assert.Contains("href=\"/settings\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaybackProfilesAreAvailable()
    {
        var appJs = ReadConcatenatedAppJs();

        Assert.Contains("applyPlaybackProfile", appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void AppJsModuleFilesExistBeforeConcatenation()
    {
        foreach (var module in AppJsModules)
        {
            Assert.True(
                File.Exists(Path.Combine(WebAssetsPath, module)),
                $"Expected JS module '{module}' to exist under WebAssets.");
        }
    }

    [Fact]
    public void ContextMenuCopyPathFallsBackAndReportsClipboardResult()
    {
        var contextMenuJs = ReadWebAsset("app-context-menu.js");

        AssertContainsAll(
            contextMenuJs,
            "async function copyTextToClipboard(text)",
            "navigator.clipboard.writeText(text)",
            "document.execCommand('copy')",
            "Path copied to clipboard.",
            "Could not copy path to clipboard. Check browser clipboard permissions.");
        Assert.DoesNotContain("navigator.clipboard?.writeText(raw).catch(() => {})", contextMenuJs, StringComparison.Ordinal);
    }
}
