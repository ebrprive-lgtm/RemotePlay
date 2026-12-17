using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    private static readonly string RepositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
    private static readonly string WebAssetsPath = Path.Combine(RepositoryRoot, "WebAssets");

    private static string ReadWebAsset(string fileName) =>
        File.ReadAllText(Path.Combine(WebAssetsPath, fileName));

    private static string ReadProjectFile(params string[] pathParts) =>
        File.ReadAllText(Path.Combine(RepositoryRoot, Path.Combine(pathParts)));

    private static void AssertContainsAll(string source, params string[] expectedFragments)
    {
        foreach (var fragment in expectedFragments)
            Assert.Contains(fragment, source, StringComparison.Ordinal);
    }

    private static void AssertContainsAny(string source, params string[] expectedFragments)
    {
        var found = expectedFragments.Any(fragment =>
            source.Contains(fragment, StringComparison.Ordinal));

        Assert.True(found, $"Expected one of: {string.Join(", ", expectedFragments)}");
    }

    private static readonly string[] AppJsModules =
    [
        "app-sse.js",
        "app-core.js",
        "app-diagnostics.js",
        "app-playback.js",
        "app-context-menu.js",
        "app-video-library.js",
        "app-library.js",
        "app-live-tv.js",
        "app-podcasts.js",
        "app-radio.js",
        "app-globe.js",
        "app-radio-status.js",
        "app-local.js",
    ];

    private static string ReadConcatenatedAppJs()
    {
        // Mirror the concatenation logic from WebServer.cs
        return string.Join("\n", AppJsModules.Select(ReadWebAsset));
    }
}
