using Xunit;

namespace RemotePlay.Tests;

public sealed class WebAssetPlaybackProfileTests
{
    [Fact]
    public void PlaybackProfilesSaveVolumeAndEqualizerAndRestoreThem()
    {
        var repositoryRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        var playbackScript = File.ReadAllText(Path.Combine(repositoryRoot, "WebAssets", "app-playback.js"));
        var settingsStart = playbackScript.IndexOf("function _currentSettings() {", StringComparison.Ordinal);
        var settingsEnd = playbackScript.IndexOf("\nfunction profilePointerDown", settingsStart, StringComparison.Ordinal);
        var applyStart = playbackScript.IndexOf("async function applyProfile(n) {", StringComparison.Ordinal);
        var applyEnd = playbackScript.IndexOf("\nasync function applyPlaybackProfile", applyStart, StringComparison.Ordinal);

        Assert.True(settingsStart >= 0 && settingsEnd > settingsStart);
        Assert.True(applyStart >= 0 && applyEnd > applyStart);

        var currentSettings = playbackScript[settingsStart..settingsEnd];
        var applyProfile = playbackScript[applyStart..applyEnd];
        Assert.Contains("const volume = Math.min(1, combined);", currentSettings, StringComparison.Ordinal);
        Assert.Contains("const boost  = combined > 1.0", currentSettings, StringComparison.Ordinal);
        Assert.Contains("eqPreset: Number.isInteger(_lastEqPreset) ? _lastEqPreset : -1,", currentSettings, StringComparison.Ordinal);
        Assert.Contains("await setVolume(profile.volume);", applyProfile, StringComparison.Ordinal);
        Assert.Contains("await setVideoCombinedSlider(combined);", applyProfile, StringComparison.Ordinal);
        Assert.Contains("if (typeof storedProfile.eqPreset === 'number') await setEqPreset(profile.eqPreset);", applyProfile, StringComparison.Ordinal);
    }
}
