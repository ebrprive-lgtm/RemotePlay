using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    [Fact]
    public void ReusedIsolatedPlayerRestartsHealthMonitoring()
    {
        var source = ReadProjectFile("UI", "Windows", "MainWindow.VideoPlayerIsolated.cs");
        var methodStart = source.IndexOf("private async void PlayMovieIsolated(", StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "Expected the isolated playback-start method.");

        var methodEnd = source.IndexOf("\n    private ", methodStart + 1, StringComparison.Ordinal);
        var method = source[methodStart..(methodEnd < 0 ? source.Length : methodEnd)];
        var reuseIndex = method.IndexOf("Reusing existing VideoPlayer process", StringComparison.Ordinal);
        var monitorIndex = method.IndexOf("StartVideoPlayerHealthMonitoring();", StringComparison.Ordinal);
        var playCommandIndex = method.IndexOf("SendPlayCommandAsync(playCmd)", StringComparison.Ordinal);

        Assert.True(
            reuseIndex >= 0 && monitorIndex > reuseIndex && playCommandIndex > monitorIndex,
            "Health monitoring must be restarted for reused players before sending a play command.");
    }

    [Fact]
    public void IsolatedPlayerRecyclesBeforeReplacingAnActiveHttpStream()
    {
        var source = ReadProjectFile("UI", "Windows", "MainWindow.VideoPlayerIsolated.cs");
        var methodStart = source.IndexOf("private async void PlayMovieIsolated(", StringComparison.Ordinal);
        Assert.True(methodStart >= 0, "Expected the isolated playback-start method.");

        var methodEnd = source.IndexOf("\n    private ", methodStart + 1, StringComparison.Ordinal);
        var method = source[methodStart..(methodEnd < 0 ? source.Length : methodEnd)];
        var recycleIndex = method.IndexOf("ShouldRecycleForHttpStreamSwitch(_currentFilePath, filePath)", StringComparison.Ordinal);
        var disposeIndex = method.IndexOf("await Task.Run(previousManager.Dispose);", StringComparison.Ordinal);
        var playCommandIndex = method.IndexOf("SendPlayCommandAsync(playCmd)", StringComparison.Ordinal);

        Assert.True(
            recycleIndex >= 0 && disposeIndex > recycleIndex && playCommandIndex > disposeIndex,
            "The isolated player must be recycled before a replacement HTTP stream is sent.");
    }

    [Fact]
    public void IsolatedPlayerHealthPingRequiresResponsiveUiAndBoundedIpc()
    {
        var managerSource = ReadProjectFile("Services", "VideoPlayerProcessManager.cs");
        var playerSource = ReadProjectFile("RemotePlay.VideoPlayer", "MainWindow.xaml.cs");
        var monitorSource = ReadProjectFile("UI", "Windows", "MainWindow.VideoPlayerMonitoring.cs");

        var pingStart = playerSource.IndexOf("if (message is PingCommand ping)", StringComparison.Ordinal);
        var responseSwitch = pingStart < 0
            ? -1
            : playerSource.IndexOf("IpcMessage response = message switch", pingStart, StringComparison.Ordinal);
        Assert.True(pingStart >= 0 && responseSwitch > pingStart, "Expected the isolated-player ping handler.");
        var pingHandler = playerSource[pingStart..responseSwitch];
        var dispatcherCheck = pingHandler.IndexOf("await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Send)", StringComparison.Ordinal);
        var pongResponse = pingHandler.IndexOf("return new PongResponse", StringComparison.Ordinal);
        Assert.True(
            dispatcherCheck >= 0 && pongResponse > dispatcherCheck,
            "A ping should only be answered after the WPF dispatcher processes work.");

        AssertContainsAll(
            managerSource,
            "private static readonly TimeSpan CommandResponseTimeout = TimeSpan.FromSeconds(5);",
            "private static readonly TimeSpan PingResponseTimeout = TimeSpan.FromSeconds(5);",
            "pipeWriter = _pipeWriter;",
            "pipeReader = _pipeReader;",
            "pipeClient = _pipeClient;",
            "Task.WhenAny(responseTask, timeoutTask)",
            "DisposePipeResources(pipeWriter, pipeReader, pipeClient);",
            "return ConnectIpc(ct, ReconnectTimeoutMs);",
            "CanResumePlaybackPath(lastFilePath)");
        AssertContainsAll(
            monitorSource,
            "Volatile.Read(ref _isRestarting) != 0",
            "await _videoPlaybackStartLock.WaitAsync();",
            "if (!ReferenceEquals(_videoPlayerManager, manager))",
            "await manager.RestartAndResumeAsync();");
    }

    [Fact]
    public void IsolatedPlayerVlcErrorsAreLoggedAndExposedInPlaybackStatus()
    {
        var playerSource = ReadProjectFile("RemotePlay.VideoPlayer", "MainWindow.xaml.cs");
        var contractSource = ReadProjectFile("RemotePlay.VideoPlayer", "Ipc", "IpcContracts.cs");
        var playbackSource = ReadProjectFile("UI", "Windows", "MainWindow.Playback.cs");

        AssertContainsAll(
            playerSource,
            "vlc.Log += OnLibVlcLog;",
            "private void OnLibVlcLog(object? sender, LogEventArgs e)",
            "PlayerDiagnostics.Error(detail);",
            "LastError = System.Threading.Volatile.Read(ref _lastPlaybackError)");
        AssertContainsAll(contractSource, "public string LastError { get; init; } = string.Empty;");
        AssertContainsAll(playbackSource, "LastError = isolatedVideoActive", "isolatedStatus!.LastError");
    }

    [Fact]
    public void IsolatedPlayerStopClearsAndSuppressesLatePlaybackErrors()
    {
        var playerSource = ReadProjectFile("RemotePlay.VideoPlayer", "MainWindow.xaml.cs");
        var playbackSource = ReadProjectFile("UI", "Windows", "MainWindow.Playback.cs");
        var isolatedPlaybackSource = ReadProjectFile("UI", "Windows", "MainWindow.VideoPlayerIsolated.cs");

        AssertContainsAll(
            playerSource,
            "private bool _playbackStopRequested;",
            "System.Threading.Volatile.Write(ref _playbackStopRequested, true);",
            "System.Threading.Volatile.Write(ref _lastPlaybackError, string.Empty);",
            "if (!System.Threading.Volatile.Read(ref _playbackStopRequested))",
            "Ignoring playback error reported after an explicit stop");

        var resetStart = playbackSource.IndexOf("private void ResetPlaybackState()", StringComparison.Ordinal);
        Assert.True(resetStart >= 0, "Expected the common playback reset method.");
        var resetEnd = playbackSource.IndexOf("\n    private ", resetStart + 1, StringComparison.Ordinal);
        var resetMethod = playbackSource[resetStart..(resetEnd < 0 ? playbackSource.Length : resetEnd)];
        AssertContainsAll(resetMethod, "_lastPlaybackError = string.Empty;");

        var stopStart = isolatedPlaybackSource.IndexOf("private async Task StopVideoIsolatedAsync()", StringComparison.Ordinal);
        Assert.True(stopStart >= 0, "Expected the isolated player stop method.");
        var stopEnd = isolatedPlaybackSource.IndexOf("\n    private ", stopStart + 1, StringComparison.Ordinal);
        var stopMethod = isolatedPlaybackSource[stopStart..(stopEnd < 0 ? isolatedPlaybackSource.Length : stopEnd)];
        AssertContainsAll(stopMethod, "_currentFilePath = null;", "_lastPlaybackError = string.Empty;");

        var logStart = playerSource.IndexOf("private void OnLibVlcLog(", StringComparison.Ordinal);
        Assert.True(logStart >= 0, "Expected to find the isolated player VLC log handler.");
        var logEnd = playerSource.IndexOf("\n    private void OnMediaPlaying(", logStart, StringComparison.Ordinal);
        Assert.True(logEnd > logStart, "Expected the isolated player VLC log handler to end before OnMediaPlaying.");
        Assert.DoesNotContain(
            "System.Threading.Volatile.Write(ref _lastPlaybackError, detail);",
            playerSource[logStart..logEnd],
            StringComparison.Ordinal);
    }
}
