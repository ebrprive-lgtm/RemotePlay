using System;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Forms;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using RemotePlay.Helpers;
using RemotePlay.VideoPlayer.Ipc;

namespace RemotePlay.VideoPlayer;

public partial class MainWindow
{
    private void Window_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        HandlePlaybackKeyDown(e);
    }

    private void PlaybackControls_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        ShowPlaybackControls();
        HandlePlaybackKeyDown(e);
    }

    private void HandlePlaybackKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (e.Handled)
            return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        e.Handled = HandlePlayerShortcut(key, e.IsRepeat);
    }

    private void ComponentDispatcher_ThreadPreprocessMessage(ref MSG msg, ref bool handled)
    {
        if (handled
            || (msg.message != WmKeyDown && msg.message != WmSysKeyDown)
            || !IsActivePlayerMessage(msg.hwnd))
        {
            return;
        }

        var key = KeyInterop.KeyFromVirtualKey(msg.wParam.ToInt32());
        var isRepeat = (msg.lParam.ToInt64() & 0x40000000L) != 0;
        handled = HandlePlayerShortcut(key, isRepeat);
    }

    private bool IsActivePlayerMessage(nint messageWindow)
    {
        if (messageWindow == nint.Zero)
            return false;

        var foregroundWindow = GetForegroundWindow();
        if (foregroundWindow == nint.Zero)
            return false;

        _ = GetWindowThreadProcessId(messageWindow, out var messageProcessId);
        _ = GetWindowThreadProcessId(foregroundWindow, out var foregroundProcessId);
        var playerProcessId = (uint)Environment.ProcessId;
        return messageProcessId == playerProcessId && foregroundProcessId == playerProcessId;
    }

    private bool HandlePlayerShortcut(Key key, bool isRepeat)
    {
        if (Keyboard.Modifiers != ModifierKeys.None)
            return false;

        if (key == Key.Escape)
        {
            PlayerDiagnostics.Info("Escape pressed; stopping playback and returning to the QR screen");
            StopPlayback();
            HidePlaybackControls(animate: false);
            SetPlayerCursorVisible(true);
            WindowState = WindowState.Minimized;
            _ = SendMainApplicationCommandAsync(
                RemotePlayCommandPipe.FullscreenPlayerEscapeArgument,
                "return to the fullscreen QR screen");
            return true;
        }

        if (key == Key.Space)
        {
            if (IsPlaybackControlButtonFocused())
                return false;

            return isRepeat || TogglePlaybackPause();
        }

        if (VolumeSlider.IsKeyboardFocusWithin)
            return false;

        return key switch
        {
            Key.Left => SeekBySeconds(-KeyboardSeekStepSeconds),
            Key.Right => SeekBySeconds(KeyboardSeekStepSeconds),
            _ => false
        };
    }

    private bool IsPlaybackControlButtonFocused() =>
        PreviousVideoButton.IsKeyboardFocusWithin
        || PausePlaybackButton.IsKeyboardFocusWithin
        || NextVideoButton.IsKeyboardFocusWithin
        || StopPlaybackButton.IsKeyboardFocusWithin
        || MuteVolumeButton.IsKeyboardFocusWithin
        || PlaybackTimeButton.IsKeyboardFocusWithin;

    private bool TogglePlaybackPause()
    {
        if (_mediaPlayer is null || string.IsNullOrWhiteSpace(_currentFilePath))
            return false;

        SetPlaybackPaused(!_isPaused);
        return true;
    }

    private void Window_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (GetCursorPos(out var position))
            HandlePointerPosition(position);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        HidePlaybackControls();
        SetPlayerCursorVisible(true);
    }

    private void PointerTrackingTimer_Tick(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            HidePlaybackControls();
            SetPlayerCursorVisible(true);
            return;
        }

        var handle = new WindowInteropHelper(this).Handle;
        if (handle != nint.Zero
            && GetCursorPos(out var position)
            && GetWindowRect(handle, out var bounds))
        {
            HandlePointerPosition(position, bounds);
        }
    }

    private void HandlePointerPosition(NativePoint position)
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == nint.Zero || !GetWindowRect(handle, out var bounds))
            return;

        HandlePointerPosition(position, bounds);
    }

    private void HandlePointerPosition(NativePoint position, NativeRect bounds)
    {
        // VLC renders in a child HWND, so WPF mouse events alone miss some pointer movement.
        var moved = !_hasLastPointerPosition
            || position.X != _lastPointerPosition.X
            || position.Y != _lastPointerPosition.Y;
        _lastPointerPosition = position;
        _hasLastPointerPosition = true;

        var insideWindow = position.X >= bounds.Left
            && position.X < bounds.Right
            && position.Y >= bounds.Top
            && position.Y < bounds.Bottom;

        if (!insideWindow && !_isSeeking)
        {
            HidePlaybackControls();
            SetPlayerCursorVisible(true);
            return;
        }

        if (insideWindow && moved)
            ShowPlaybackControls();
    }

    private void ShowPlaybackControls()
    {
        SetPlayerCursorVisible(true);
        if (string.IsNullOrWhiteSpace(_currentFilePath) || _mediaPlayer is null)
            return;

        if (!_fullscreenControlsEnabled)
        {
            HidePlaybackControls(animate: false);
            ResetControlsAutoHideTimer();
            return;
        }

        PlaybackControlsPopup.Width = Math.Min(PlaybackControlsMaxWidth, Math.Max(0, VideoHost.ActualWidth - 64));
        VolumeSlider.Width = Math.Clamp(PlaybackControlsPopup.Width * 0.12, 100, 180);
        var wasOpen = PlaybackControlsPopup.IsOpen && PlaybackControls.Visibility == Visibility.Visible;
        var shouldFadeIn = !wasOpen || _isFadingOutControls;
        var startingOpacity = wasOpen ? PlaybackControls.Opacity : 0;
        if (shouldFadeIn)
        {
            _controlsVisibilityVersion++;
            _isFadingOutControls = false;
            PlaybackControls.BeginAnimation(UIElement.OpacityProperty, null);
            PlaybackControls.Opacity = startingOpacity;
        }

        PlaybackControls.Visibility = Visibility.Visible;
        PlaybackControlsPopup.IsOpen = true;
        if (shouldFadeIn)
        {
            PlaybackControls.BeginAnimation(
                UIElement.OpacityProperty,
                new DoubleAnimation(startingOpacity, 1, TimeSpan.FromMilliseconds(180)));
        }

        UpdateVolumeControls();
        UpdatePlaybackControlsProgress();
        ResetControlsAutoHideTimer();
    }

    private void ResetControlsAutoHideTimer()
    {
        _controlsAutoHideTimer.Stop();
        if (!_isSeeking)
            _controlsAutoHideTimer.Start();
    }

    private void HidePlaybackControls(bool animate = true)
    {
        _controlsAutoHideTimer.Stop();
        if (PlaybackControls.IsKeyboardFocusWithin)
            Keyboard.ClearFocus();

        if (!animate)
        {
            _controlsVisibilityVersion++;
            _isFadingOutControls = false;
            PlaybackControls.BeginAnimation(UIElement.OpacityProperty, null);
            PlaybackControls.Opacity = 1;
            PlaybackControlsPopup.IsOpen = false;
            PlaybackControls.Visibility = Visibility.Collapsed;
            return;
        }

        if (!PlaybackControlsPopup.IsOpen || _isFadingOutControls)
            return;

        _isFadingOutControls = true;
        var transitionVersion = ++_controlsVisibilityVersion;
        var fadeOut = new DoubleAnimation(
            PlaybackControls.Opacity,
            0,
            TimeSpan.FromMilliseconds(180));
        fadeOut.Completed += (_, _) =>
        {
            if (transitionVersion != _controlsVisibilityVersion)
                return;

            _isFadingOutControls = false;
            PlaybackControlsPopup.IsOpen = false;
            PlaybackControls.Visibility = Visibility.Collapsed;
            PlaybackControls.BeginAnimation(UIElement.OpacityProperty, null);
            PlaybackControls.Opacity = 1;
        };
        PlaybackControls.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    private void ControlsAutoHideTimer_Tick(object? sender, EventArgs e)
    {
        if (_isSeeking)
        {
            _controlsAutoHideTimer.Start();
            return;
        }

        HidePlaybackControls();
        SetPlayerCursorVisible(WindowState == WindowState.Minimized || !IsPointerInsideWindow());
    }

    private bool IsPointerInsideWindow()
    {
        var handle = new WindowInteropHelper(this).Handle;
        return handle != nint.Zero
            && GetCursorPos(out var position)
            && GetWindowRect(handle, out var bounds)
            && position.X >= bounds.Left
            && position.X < bounds.Right
            && position.Y >= bounds.Top
            && position.Y < bounds.Bottom;
    }

    private void SetPlayerCursorVisible(bool visible)
    {
        Cursor = visible
            ? System.Windows.Input.Cursors.Arrow
            : System.Windows.Input.Cursors.None;
        if (_videoView is not null)
            _videoView.Cursor = Cursor;
    }

    private void PlaybackProgressTimer_Tick(object? sender, EventArgs e) =>
        UpdatePlaybackControlsProgress();

    private void UpdatePlaybackControlsProgress()
    {
        var duration = GetDurationSeconds();
        if (duration <= 0)
        {
            SeekSlider.IsEnabled = false;
            SeekSlider.Maximum = 1;
            if (!_isSeeking)
                SeekSlider.Value = 0;
            PlaybackTimeText.Text = FormatPlaybackTimePair(0, duration);
            UpdatePlaybackToggleButton();
            return;
        }

        SeekSlider.Maximum = duration;
        SeekSlider.IsEnabled = !string.IsNullOrWhiteSpace(_currentFilePath);

        var position = Math.Clamp(GetPositionSeconds(), 0, duration);
        var displayPosition = position;
        if (!_isSeeking && _pendingSeekSeconds is double pendingSeek)
        {
            var now = Environment.TickCount64;
            var expectedPosition = pendingSeek;
            if (!_isPaused && _mediaPlayer?.IsPlaying == true)
            {
                var elapsedSinceSeekSeconds = Math.Max(0, now - _pendingSeekStartedAt) / 1000.0;
                expectedPosition = Math.Clamp(
                    pendingSeek + elapsedSinceSeekSeconds * _playbackSpeed,
                    0,
                    duration);
            }

            var positionIsNearExpected = Math.Abs(position - expectedPosition) <= 1.5;
            if (now < _pendingSeekConfirmAfter || !positionIsNearExpected)
            {
                _pendingSeekConfirmSamples = 0;
                _pendingSeekLastConfirmSampleAt = 0;
            }
            else if (now - _pendingSeekLastConfirmSampleAt >= 150)
            {
                _pendingSeekConfirmSamples++;
                _pendingSeekLastConfirmSampleAt = now;
            }

            var seekReached = _pendingSeekConfirmSamples >= 2;
            var seekTimedOut = now >= _pendingSeekExpiresAt;
            if (seekReached || seekTimedOut)
            {
                if (seekReached)
                    PlayerDiagnostics.Info($"Seek confirmed at {position:0.##}s for target {pendingSeek:0.##}s");
                else
                    PlayerDiagnostics.Info($"Seek to {pendingSeek:0.##}s was not confirmed; player remains at {position:0.##}s");
                _pendingSeekSeconds = null;
                _pendingSeekStartedAt = 0;
                _pendingSeekPositionFallbackAttempted = false;
                _pendingSeekConfirmSamples = 0;
                _pendingSeekLastConfirmSampleAt = 0;
            }
            else
            {
                if (!_pendingSeekPositionFallbackAttempted
                    && now >= _pendingSeekFallbackAt
                    && !positionIsNearExpected)
                {
                    _pendingSeekPositionFallbackAttempted = true;
                    _pendingSeekStartedAt = now;
                    _pendingSeekConfirmAfter = now + 600;
                    _pendingSeekConfirmSamples = 0;
                    _pendingSeekLastConfirmSampleAt = 0;
                    if (_mediaPlayer is not null)
                    {
                        try
                        {
                            _mediaPlayer.Position = (float)Math.Clamp(pendingSeek / duration, 0, 1);
                            PlayerDiagnostics.Info(
                                $"Retrying seek to {pendingSeek:0.##}s through LibVLC normalized position; observed={position:0.##}s, expected={expectedPosition:0.##}s");
                        }
                        catch (Exception ex)
                        {
                            PlayerDiagnostics.Error("Normalized-position seek failed", ex);
                        }
                    }
                }

                displayPosition = pendingSeek;
            }
        }

        if (!_isSeeking)
            SeekSlider.Value = displayPosition;

        PlaybackTimeText.Text = FormatPlaybackTimePair(_isSeeking ? SeekSlider.Value : displayPosition, duration);
        UpdatePlaybackToggleButton();
    }

    private static string FormatPlaybackTime(double seconds)
    {
        var totalSeconds = Math.Max(0, (long)Math.Floor(seconds));
        var hours = totalSeconds / 3600;
        return hours > 0
            ? $"{hours}:{totalSeconds % 3600 / 60:00}:{totalSeconds % 60:00}"
            : $"{totalSeconds / 60:00}:{totalSeconds % 60:00}";
    }

    private string FormatPlaybackTimePair(double position, double duration)
    {
        if (duration <= 0)
            return "00:00 / --:--";

        var clampedPosition = Math.Clamp(position, 0, duration);
        var otherTime = _showRemainingTime
            ? $"-{FormatPlaybackTime(Math.Max(0, duration - clampedPosition))}"
            : FormatPlaybackTime(duration);
        return $"{FormatPlaybackTime(clampedPosition)} / {otherTime}";
    }

    private void PlaybackTimeButton_Click(object sender, RoutedEventArgs e)
    {
        _showRemainingTime = !_showRemainingTime;
        PlaybackTimeButton.ToolTip = _showRemainingTime
            ? "Click to show total duration"
            : "Click to show time remaining";
        AutomationProperties.SetName(
            PlaybackTimeButton,
            _showRemainingTime ? "Show total duration" : "Show time remaining");
        UpdatePlaybackControlsProgress();
        ShowPlaybackControls();
    }

    private void SeekSlider_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (GetDurationSeconds() <= 0 || string.IsNullOrWhiteSpace(_currentFilePath))
            return;

        _isSeeking = true;
        _controlsAutoHideTimer.Stop();

        _isTrackClickSeek = false;
        if (SeekSlider.Template.FindName("PART_Track", SeekSlider) is Track track
            && track.Thumb is { IsMouseOver: false })
        {
            var point = e.GetPosition(track);
            var thumbWidth = track.Thumb.ActualWidth;
            var usableWidth = track.ActualWidth - thumbWidth;
            var fraction = usableWidth > 0
                ? (point.X - thumbWidth / 2) / usableWidth
                : 0;
            if (track.IsDirectionReversed)
                fraction = 1 - fraction;
            fraction = Math.Clamp(fraction, 0, 1);
            SeekSlider.Value = SeekSlider.Minimum + fraction * (SeekSlider.Maximum - SeekSlider.Minimum);
            _isTrackClickSeek = true;
            PlayerDiagnostics.Info($"Seek track click: x={point.X:0.##}/{track.ActualWidth:0.##}, thumb={thumbWidth:0.##}, fraction={fraction:0.####}, value={SeekSlider.Value:0.##}s");
            e.Handled = true;
            QueueSeekCommit();
        }

        ShowPlaybackControls();
    }

    private void SeekSlider_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isSeeking)
            return;

        QueueSeekCommit();
    }

    private void QueueSeekCommit()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isSeeking)
                return;

            var targetSeconds = SeekSlider.Value;
            var source = _isTrackClickSeek ? "track click" : "thumb drag";
            CommitSeek(targetSeconds, source);
        }, DispatcherPriority.Input);
    }

    private bool SeekBySeconds(double offsetSeconds)
    {
        var duration = GetDurationSeconds();
        if (duration <= 0 || string.IsNullOrWhiteSpace(_currentFilePath))
            return false;

        var currentPosition = _pendingSeekSeconds ?? GetPositionSeconds();
        CommitSeek(Math.Clamp(currentPosition + offsetSeconds, 0, duration), "keyboard");
        return true;
    }

    private void CommitSeek(double targetSeconds, string source)
    {
        var duration = GetDurationSeconds();
        if (duration <= 0 || string.IsNullOrWhiteSpace(_currentFilePath))
            return;

        targetSeconds = Math.Clamp(targetSeconds, 0, duration);
        _isSeeking = false;
        PlayerDiagnostics.Info($"Committing {source} seek at {targetSeconds:0.##}s");
        _isTrackClickSeek = false;
        _pendingSeekSeconds = targetSeconds;
        var now = Environment.TickCount64;
        _pendingSeekStartedAt = now;
        _pendingSeekFallbackAt = now + 750;
        _pendingSeekConfirmAfter = now + 600;
        _pendingSeekExpiresAt = now + 7000;
        _pendingSeekConfirmSamples = 0;
        _pendingSeekLastConfirmSampleAt = 0;
        _pendingSeekPositionFallbackAttempted = false;
        SeekToSeconds(targetSeconds);
        UpdatePlaybackControlsProgress();
        ShowPlaybackControls();
    }

    private void SeekSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isSeeking)
            PlaybackTimeText.Text = FormatPlaybackTimePair(SeekSlider.Value, GetDurationSeconds());
    }

    private void PausePlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePlaybackPause();
    }

    private async void PreviousVideoButton_Click(object sender, RoutedEventArgs e)
    {
        await RequestAdjacentVideoAsync(RemotePlayCommandPipe.FullscreenPlayerPreviousArgument);
    }

    private async void NextVideoButton_Click(object sender, RoutedEventArgs e)
    {
        await RequestAdjacentVideoAsync(RemotePlayCommandPipe.FullscreenPlayerNextArgument);
    }

    private Task RequestAdjacentVideoAsync(string commandArgument)
    {
        ShowPlaybackControls();
        return SendMainApplicationCommandAsync(commandArgument, "adjacent video playback");
    }

    private async Task SendMainApplicationCommandAsync(string commandArgument, string requestDescription)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                RemotePlayCommandPipe.Name,
                PipeDirection.Out,
                PipeOptions.Asynchronous);
            await client.ConnectAsync(1000);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true
            };
            await writer.WriteLineAsync(commandArgument);
        }
        catch (Exception ex) when (
            ex is IOException
            or TimeoutException
            or UnauthorizedAccessException
            or InvalidOperationException)
        {
            PlayerDiagnostics.Error($"Could not request {requestDescription} from the main app", ex);
        }
    }

    private void UpdateAdjacentVideoButtons(string? previousTitle, string? nextTitle)
    {
        UpdatePlaybackControlsVisibility();

        _previousVideoTitle = string.IsNullOrWhiteSpace(previousTitle) ? null : previousTitle;
        _nextVideoTitle = string.IsNullOrWhiteSpace(nextTitle) ? null : nextTitle;

        PreviousVideoButton.IsEnabled = _previousVideoTitle is not null;
        PreviousVideoButton.ToolTip = _previousVideoTitle ?? "No previous title";
        AutomationProperties.SetName(
            PreviousVideoButton,
            _previousVideoTitle is null ? "Previous video" : $"Previous video: {_previousVideoTitle}");

        NextVideoButton.IsEnabled = _nextVideoTitle is not null;
        NextVideoButton.ToolTip = _nextVideoTitle ?? "No next title";
        AutomationProperties.SetName(
            NextVideoButton,
            _nextVideoTitle is null ? "Next video" : $"Next video: {_nextVideoTitle}");
    }

    private void UpdatePlaybackControlsVisibility()
    {
        var visibility = _activePlayCommand?.IsLiveTv == true
            ? System.Windows.Visibility.Collapsed
            : System.Windows.Visibility.Visible;

        SeekSlider.Visibility = visibility;
        PlaybackTimeText.Visibility = visibility;
        PlaybackTimeButton.Visibility = visibility;
        PreviousVideoButton.Visibility = visibility;
        NextVideoButton.Visibility = visibility;
    }

    private void SetPlaybackPaused(bool paused)
    {
        if (_mediaPlayer is null || string.IsNullOrWhiteSpace(_currentFilePath))
            return;

        if (_isPaused == paused)
        {
            UpdatePlaybackToggleButton();
            return;
        }

        try
        {
            if (paused)
                _mediaPlayer.Pause();
            else
                _mediaPlayer.Play();

            _isPaused = paused;
            PlayerDiagnostics.Info(paused ? "Playback paused from controls" : "Playback resumed from controls");
            UpdatePlaybackToggleButton();
            ShowPlaybackControls();
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error(paused ? "Playback pause failed" : "Playback resume failed", ex);
        }
    }

    private void UpdatePlaybackToggleButton()
    {
        if (!_controlsInitialized)
            return;

        PausePlaybackButton.IsEnabled = _mediaPlayer is not null && !string.IsNullOrWhiteSpace(_currentFilePath);
        PausePlaybackButton.Content = _isPaused ? "\uE768" : "\uE769";
        PausePlaybackButton.ToolTip = _isPaused ? "Resume playback (Space)" : "Pause playback (Space)";
        AutomationProperties.SetName(PausePlaybackButton, _isPaused ? "Resume playback" : "Pause playback");
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isUpdatingVolumeSlider)
            SetPlaybackVolume(e.NewValue);
    }

    private void MuteVolumeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_volume <= 0)
            SetPlaybackVolume(_lastNonZeroVolume > 0 ? _lastNonZeroVolume : 1);
        else
            SetPlaybackVolume(0);

        ShowPlaybackControls();
    }

    private void SetPlaybackVolume(double volume)
    {
        _volume = volume;
        if (_volume > 0)
            _lastNonZeroVolume = _volume;

        try
        {
            ApplyAudioLevel();
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Setting playback volume failed", ex);
        }

        UpdateVolumeControls();
    }

    private void UpdateVolumeControls()
    {
        if (!_controlsInitialized)
            return;

        _isUpdatingVolumeSlider = true;
        try
        {
            VolumeSlider.Value = Math.Clamp(_volume, VolumeSlider.Minimum, VolumeSlider.Maximum);
            var isMuted = _volume <= 0;
            MuteVolumeButton.Content = isMuted ? "\uE74F" : "\uE767";
            MuteVolumeButton.ToolTip = isMuted ? "Unmute audio" : "Mute audio";
            AutomationProperties.SetName(MuteVolumeButton, isMuted ? "Unmute audio" : "Mute audio");
        }
        finally
        {
            _isUpdatingVolumeSlider = false;
        }
    }

    private void StopPlaybackButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            StopPlayback();
            WindowState = WindowState.Minimized;
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Stop button failed", ex);
        }
    }


}
