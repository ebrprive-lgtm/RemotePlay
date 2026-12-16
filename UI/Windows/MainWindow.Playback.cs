using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using RemotePlay.Helpers;
using RemotePlay.Models;
using RemotePlay.Services;
using System.Diagnostics.CodeAnalysis;

namespace RemotePlay;

public partial class MainWindow
{
    // -- Playback -------------------------------------------------------------

    private bool _isQuietRestartInProgress;
    private string? _adjacentVideoCacheCurrentPath;
    private string? _previousAdjacentVideoPath;
    private string? _nextAdjacentVideoPath;
    private int _adjacentVideoCacheRefreshInProgress;

    private void PlayNextQueuedMovie()
    {
        string? nextPath = null;
        Dispatcher.Invoke(() =>
        {
            if (_playbackQueue.Count == 0)
                return;

            nextPath = _playbackQueue[0];
            _playbackQueue.RemoveAt(0);
            UpdateIsolatedPlayerNavigationTitles();
        });

        if (!string.IsNullOrWhiteSpace(nextPath))
            PlayMovie(nextPath);
    }

    private void EnqueueMovie(string filePath)
    {
        if (!File.Exists(filePath))
            return;

        Dispatcher.Invoke(() =>
        {
            if (_playbackQueue.Any(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase)))
                return;

            _playbackQueue.Add(filePath);
            AppendLog($"Queued: {Path.GetFileName(filePath)}");
            UpdateIsolatedPlayerNavigationTitles();
        });
    }

    private void ClearPlaybackQueue()
    {
        Dispatcher.Invoke(() =>
        {
            _playbackQueue.Clear();
            AppendLog("Playback queue cleared");
            UpdateIsolatedPlayerNavigationTitles();
        });
    }

    private void RemoveFromPlaybackQueue(string filePath)
    {
        Dispatcher.Invoke(() =>
        {
            var index = _playbackQueue.FindIndex(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return;

            _playbackQueue.RemoveAt(index);
            AppendLog($"Removed from queue: {Path.GetFileName(filePath)}");
            UpdateIsolatedPlayerNavigationTitles();
        });
    }

    private void MovePlaybackQueueItem(string filePath, int direction)
    {
        Dispatcher.Invoke(() =>
        {
            var index = _playbackQueue.FindIndex(path => string.Equals(path, filePath, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                return;

            var targetIndex = index + Math.Sign(direction);
            if (targetIndex < 0 || targetIndex >= _playbackQueue.Count)
                return;

            (_playbackQueue[index], _playbackQueue[targetIndex]) = (_playbackQueue[targetIndex], _playbackQueue[index]);
            AppendLog($"Moved queue item: {Path.GetFileName(filePath)}");
            UpdateIsolatedPlayerNavigationTitles();
        });
    }

    private PlaybackQueueItem[] GetPlaybackQueue()
    {
        PlaybackQueueItem[] result = [];
        Dispatcher.Invoke(() =>
        {
            result = _playbackQueue
                .Select(path => new PlaybackQueueItem(WebPathHelpers.EncodePath(path), Path.GetFileNameWithoutExtension(path)))
                .ToArray();
        });

        return result;
    }

    private void PlayMovie(string filePath)
    {
        PlayMovie(filePath, 0);
    }

    private void PlayMovie(string filePath, double startPositionSeconds, bool isLiveTv = false)
    {
        // Always marshal to the UI thread — callers may come from background threads
        // (web server callbacks, queue timers, VLC event handlers, etc.)
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => PlayMovie(filePath, startPositionSeconds, isLiveTv));
            return;
        }

        // Use isolated video player process to prevent crashes
        PlayMovieIsolated(
            filePath,
            double.IsFinite(startPositionSeconds) ? Math.Max(0, startPositionSeconds) : 0,
            isLiveTv);
    }

    // Legacy direct VLC playback (kept for reference, not used)
    private void PlayMovieLegacy(string filePath)
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                StopCompetingPlaybackBeforeVideoStart();
                RestoreWindowForPlayback();
                _isPaused = false;
                _lastPlaybackError = string.Empty;
                _currentFilePath = filePath;
                _pendingResumePosition = null;
                _smartResumeApplied = false;
                _duration = TimeSpan.Zero;
                _positionMs = 0;
                _positionBaseMs = 0;
                _positionClockStartedUtc = null;
                _lastSubtitleTrackId = null;
                _lastAudioTrackId = null;
                _preferredSubtitleApplied = false;
                _zoom = 1;
                _forceSwAudio = false;
                ApplyStoredMoviePreferences(filePath);
                BeginVideoTransition();
                VideoPlayer.Visibility = Visibility.Visible;
                _mediaPlayer.Stop();
                using var media = new Media(_libVlc, new Uri(filePath, UriKind.Absolute));
                media.AddOption(":avcodec-hw=none");
                ApplySharpnessMediaOptions(media);
                if (_forceSwAudio)
                {
                    media.AddOption(":audio-resampler=soxr");
                    media.AddOption(":no-spdif");
                    AppendLog("[Audio] Software audio decode forced for this file.");
                }
                _hasSubtitles = TryAttachSubtitle(media, filePath);
                _mediaPlayer.Play(media);
                StopPositionClock(0);
                _mediaPlayer.SetRate((float)_playbackSpeed);
                ApplyAudioLevel();
                ApplyVideoZoom();
                _historyTimer.Start();
                AppendLog($"Playing: {Path.GetFileName(filePath)}");
                Logger.Info($"Playing: {filePath}");

                // Auto-switch to video mode when a movie starts.
                // If we are already in video mode, self-heal bounds in case the
                // window drifted away from full monitor size on this machine.
                if (!_isVideoMode)
                    OnToggleView(this, new RoutedEventArgs());
                else
                    EnsureFullscreenWindowBounds();

                // Banner will be shown from OnMediaPlaying when playback actually starts
            }
            catch (Exception ex)
            {
                Logger.Error("Error starting playback", ex);
                AppendLog($"ERROR playing: {ex.Message}");
            }
        });
    }

    private void StopCompetingPlaybackBeforeVideoStart()
    {
        try
        {
            var musicStatus = _musicPlayer.GetStatus();
            if (musicStatus.IsPlaying || musicStatus.IsPaused)
            {
                _musicPlayer.Stop();
                AppendLog("[Playback] Stopped music before video start.");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to stop music before video start", ex);
        }

        try
        {
            var radioStatus = _radioPlayer.GetStatus();
            if (radioStatus.IsPlaying || !string.IsNullOrWhiteSpace(radioStatus.StationUrl))
            {
                _radioPlayer.Stop();
                AppendLog("[Playback] Stopped radio before video start.");
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to stop radio before video start", ex);
        }

        _webServer?.SetBrowserLocalPlaying(false);
    }

    /// <summary>
    /// Re-opens the currently playing media with updated VLC options (e.g. reverb preset)
    /// without any UI transition � no loading overlay, no banner flash, no preference re-apply.
    /// Seeks back to the position that was active before the restart.
    /// Must be called on the dispatcher thread.
    /// </summary>
    private void RestartMediaQuietly()
    {
        var filePath = _currentFilePath;
        if (string.IsNullOrWhiteSpace(filePath)) return;
        try
        {
            _isQuietRestartInProgress = true;
            var posMs = Interlocked.Read(ref _positionMs);
            var shouldPauseAfterRestart = _isPaused;
            _pendingResumePosition = posMs > 0 ? TimeSpan.FromMilliseconds(posMs) : null;

            if (_isVideoMode)
            {
                EnsureFullscreenWindowBounds(force: true);
                VideoPlayer.Visibility = Visibility.Visible;
            }

            _mediaPlayer.Stop();
            using var media = new Media(_libVlc, new Uri(filePath, UriKind.Absolute));
            media.AddOption(":avcodec-hw=none");
            ApplySharpnessMediaOptions(media);
            if (_forceSwAudio)
            {
                media.AddOption(":audio-resampler=soxr");
                media.AddOption(":no-spdif");
            }
            _hasSubtitles = TryAttachSubtitle(media, filePath);
            _mediaPlayer.Play(media);
            _mediaPlayer.SetRate((float)_playbackSpeed);
            // Re-apply equalizer � it is lost when media is re-opened.
            if (_currentEqPreset >= 0)
            {
                try
                {
                    using var eq = new Equalizer((uint)_currentEqPreset);
                    _mediaPlayer.SetEqualizer(eq);
                }
                catch (Exception eqEx) { Logger.Error("Re-apply EQ after quiet restart failed", eqEx); }
            }
            ApplyAudioLevel();
            ApplyVideoZoom();

            if (_isVideoMode)
                EnsureFullscreenWindowBounds(force: true);

            if (posMs > 500 || shouldPauseAfterRestart)
            {
                var restoreTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
                restoreTimer.Tick += (_, _) =>
                {
                    restoreTimer.Stop();

                    if (posMs > 500)
                    {
                        _mediaPlayer.Time = posMs;
                        Interlocked.Exchange(ref _positionMs, posMs);
                        StartPositionClock(posMs);
                        _pendingResumePosition = null;
                    }

                    if (shouldPauseAfterRestart && !_isPaused)
                        TogglePause();

                    _isQuietRestartInProgress = false;
                };
                restoreTimer.Start();
            }
            else
            {
                _isQuietRestartInProgress = false;
            }
        }
        catch (Exception ex)
        {
            _isQuietRestartInProgress = false;
            Logger.Error("Error restarting media for reverb change", ex);
            AppendLog($"ERROR restarting media: {ex.Message}");
        }
    }

    private void RestoreWindowForPlayback()
    {
        if (!IsVisible || WindowState == WindowState.Minimized)
        {
            ShowFromTray();
            return;
        }

        ShowInTaskbar = true;
        Activate();
    }

    private void ApplyStoredMoviePreferences(string filePath)
    {
        var preferences = _playbackHistory.GetPreferences(filePath);
        if (preferences is null)
            return;

        _isApplyingMoviePreferences = true;
        try
        {
            _brightness = Math.Clamp(preferences.Brightness, 0, 1);
            _sharpness = Math.Clamp(preferences.Sharpness, 0, 1);
            _saturation = Math.Clamp(preferences.Saturation, 0, 2);
            _zoom = Math.Clamp(preferences.Zoom, 0.5, 2);
            _forceSwAudio = preferences.ForceSwAudio;
        }
        finally
        {
            _isApplyingMoviePreferences = false;
        }
    }

    /// <summary>Runs <paramref name="apply"/> on the UI thread, guarded by a media-null check and a try/catch.</summary>
    private void SetTrackSafe(string label, Action apply)
    {
        Dispatcher.Invoke(() =>
        {
            if (_mediaPlayer.Media is null)
                return;
            try { apply(); }
            catch (Exception ex) { Logger.Error($"Could not set {label}", ex); }
        });
    }

    private void SetAudioTrack(int trackId) =>
        SetTrackSafe("audio track", () =>
        {
            _mediaPlayer.SetAudioTrack(trackId);
            _lastAudioTrackId = trackId;
        });

    private void SetSubtitleTrack(int trackId)
    {
        if (IsIsolatedVideoActive && _videoPlayerManager is { IsConnected: true } manager)
        {
            _ = SetIsolatedSubtitleTrackAsync(manager, trackId);
            return;
        }

        SetTrackSafe("subtitle track", () =>
        {
            _mediaPlayer.SetSpu(trackId);
            _subtitlesEnabled = trackId != -1;
            if (trackId >= 0)
                _lastSubtitleTrackId = trackId;
            _preferredSubtitleApplied = true;
            SavePlaybackPreferences();
        });
    }

    private async Task SetIsolatedSubtitleTrackAsync(VideoPlayerProcessManager manager, int trackId)
    {
        try
        {
            if (!await manager.SendSetSubtitleTrackAsync(trackId).ConfigureAwait(false))
            {
                Logger.Error("[Video] Isolated player did not acknowledge subtitle track selection.");
                return;
            }

            var status = await manager.GetStatusAsync().ConfigureAwait(false);
            if (status?.CurrentSubtitleTrack != trackId)
            {
                Logger.Error($"[Video] Isolated player did not select subtitle track {trackId}.");
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_videoPlayerManager, manager))
                    return;

                _subtitlesEnabled = trackId != -1;
                if (trackId >= 0)
                    _lastSubtitleTrackId = trackId;
                _preferredSubtitleApplied = true;
                SavePlaybackPreferences();
            }, DispatcherPriority.Send).Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Logger.Error("[Video] Subtitle track update error", ex);
        }
    }

    private void SeekToChapter(int chapterId)
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                _mediaPlayer.Chapter = chapterId;
            }
            catch (Exception ex) { Logger.Error("SeekToChapter failed", ex); }
        });
    }

    private void SetEqPreset(int presetId)
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                if (presetId < 0)
                {
                    // Negative = flat (no EQ)
                    _mediaPlayer.UnsetEqualizer();
                    _currentEqPreset = -1;
                }
                else
                {
                    using var eq = new Equalizer((uint)presetId);
                    _mediaPlayer.SetEqualizer(eq);
                    _currentEqPreset = presetId;
                }
            }
            catch (Exception ex) { Logger.Error("SetEqPreset failed", ex); }
        });
    }

    private void SetReverbPreset(int presetId)
    {
        Dispatcher.Invoke(() =>
        {
            _currentReverbPreset = Math.Clamp(presetId, 0, Services.Audio.ReverbSampleProvider.PresetNames.Length - 1);
            AppendLog(_currentReverbPreset == 0
                ? "Video room effect disabled."
                : "Video room effect unavailable with the current VLC audio output; audio left unchanged.");
        });
    }

    /// <summary>Resets all in-flight playback state. Must be called on the UI thread.</summary>
    private void ResetPlaybackState()
    {
        _historyTimer.Stop();
        _miniPreviewTimer.Stop();
        MiniPreviewBorder.Visibility = Visibility.Collapsed;
        _currentFilePath = null;
        _lastPlaybackError = string.Empty;
        _pendingResumePosition = null;
        _smartResumeApplied = false;
        _isPaused = false;
        _duration = TimeSpan.Zero;
        _positionMs = 0;
        _positionBaseMs = 0;
        _positionClockStartedUtc = null;
        _hasSubtitles = false;
        ShowIdleOverlay();
        HideBanner();
    }

    private void StopMovie()
    {
        Dispatcher.InvokeAsync(() =>
        {
            try
            {
                // Check if isolated video player is running
                if (_videoPlayerManager is not null && _videoPlayerManager.IsProcessRunning)
                {
                    SaveCurrentPlaybackPosition();
                    _ = StopVideoIsolatedAndResetPlaybackStateAsync();
                    return;
                }

                // Legacy VLC player
                var isActive = _mediaPlayer.Media is not null
                    && _mediaPlayer.State is not LibVLCSharp.Shared.VLCState.Stopped
                                         and not LibVLCSharp.Shared.VLCState.NothingSpecial
                                         and not LibVLCSharp.Shared.VLCState.Ended;

                SaveCurrentPlaybackPosition();
                _mediaPlayer.Stop();
                ResetPlaybackState();

                if (isActive)
                {
                    AppendLog("Playback stopped");
                    Logger.Info("Playback stopped");
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Error stopping playback", ex);
                AppendLog($"ERROR stopping: {ex.Message}");
            }
        });
    }

    private void TogglePause()
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                // Check if isolated video player is running
                if (_videoPlayerManager is not null && _videoPlayerManager.IsProcessRunning)
                {
                    if (_isPaused)
                    {
                        ResumeVideoIsolated();
                        StartPositionClock(GetCurrentVideoPositionMilliseconds());
                        ShowBanner();
                    }
                    else
                    {
                        StopPositionClock(GetCurrentVideoPositionMilliseconds());
                        PauseVideoIsolated();
                        ShowBanner();
                        _bannerTimer.Stop();
                    }
                    AppendLog(_isPaused ? "Resumed" : "Paused");
                    return;
                }

                // Legacy VLC player
                if (_isPaused)
                {
                    _mediaPlayer.Play();
                    _isPaused = false;
                    StartPositionClock(GetCurrentVideoPositionMilliseconds());
                    ShowBanner();
                }
                else
                {
                    StopPositionClock(GetCurrentVideoPositionMilliseconds());
                    _mediaPlayer.Pause();
                    _isPaused = true;
                    ShowBanner();
                    _bannerTimer.Stop();
                }
                AppendLog(_isPaused ? "Paused" : "Resumed");
            }
            catch (Exception ex)
            {
                Logger.Error("Error toggling pause", ex);
                AppendLog($"ERROR pause/resume: {ex.Message}");
            }
        });
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_isQuietRestartInProgress)
            {
                Logger.Info("[Playback] Ignoring EndReached during quiet restart.");
                return;
            }

            var hasQueuedMovie = _playbackQueue.Count > 0;
            var endedFilePath = _currentFilePath;
            var shouldPlayNext = _config.PlaybackEndBehavior == PlaybackEndMode.PlayNext;
            if (!string.IsNullOrWhiteSpace(_currentFilePath))
                _playbackHistory.Clear(_currentFilePath);

            ResetPlaybackState();
            AppendLog("Playback finished");
            Logger.Info("Playback finished");

            if (hasQueuedMovie)
            {
                Dispatcher.InvokeAsync(PlayNextQueuedMovie);
            }
            else if (shouldPlayNext)
            {
                var nextPath = GetAdjacentVideoPath(endedFilePath, 1);
                if (!string.IsNullOrWhiteSpace(nextPath))
                    Dispatcher.InvokeAsync(() => PlayMovie(nextPath));
            }
        });
    }

    /// <summary>
    /// Resolves the preferred subtitle track and applies it to the player.
    /// Sets <c>_preferredSubtitleApplied</c> on success. Must be called on the UI thread.
    /// </summary>
    /// <param name="caller">Label used in log messages to identify the call site.</param>
    private void ApplySubtitleSelection(string caller)
    {
        Logger.Info($"[Subtitle] {caller}: attempting subtitle selection");
        var trackId = GetPreferredSubtitleTrackId();
        if (trackId is not int id)
        {
            Logger.Info($"[Subtitle] {caller}: no track selected � will retry via ESAdded");
            return;
        }

        _hasSubtitles = true;
        _mediaPlayer.SetSpu(_subtitlesEnabled || id >= 0 ? id : -1);
        _lastSubtitleTrackId = id;
        _subtitlesEnabled = id >= 0;
        _preferredSubtitleApplied = true;
        Logger.Info($"[Subtitle] {caller}: applied track id={id}");
    }

    private void OnMediaPlaying(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (!_isPaused)
                StartPositionClock(GetCurrentVideoPositionMilliseconds());

            // Ensure the transition is completed even if Playing fires before
            // video mode toggle has finished (race condition when starting playback).
            VideoPlayer.Visibility = Visibility.Visible;
            _ = CompleteVideoTransitionAsync();

            if (_isVideoMode)
            {
                // Show banner now that we're in video mode and media is playing
                ShowBanner();
            }

            if (!_isVideoMode)
                _miniPreviewTimer.Start();
            ApplyVideoZoom();

            // Capture codec/track info while media is active and tracks are populated.
            _codecInfo = CaptureCodecInfo();

            ApplySubtitleSelection("OnMediaPlaying");

            if (string.IsNullOrWhiteSpace(_currentFilePath) || _duration <= TimeSpan.Zero)
                return;

            var resumePosition = _playbackHistory.GetResumePosition(_currentFilePath, _duration);
            if (resumePosition is null)
                return;

            _pendingResumePosition = resumePosition;
            AppendLog($"Resume available from {resumePosition.Value:mm\\:ss}");
        });
    }

    private void OnMediaLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        Dispatcher.InvokeAsync(() => _duration = TimeSpan.FromMilliseconds(Math.Max(0, e.Length)));
    }

    private void OnMediaTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        var timeMs = Math.Max(0, e.Time);
        Interlocked.Exchange(ref _positionMs, timeMs);

        if (timeMs <= 0)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            if (!_isPaused)
                StartPositionClock(timeMs);

            // Fallback: some streams/codecs can advance time without firing Playing reliably.
            // Ensure fullscreen video is revealed when we see actual media time progression.
            if (_isVideoMode && (IdleOverlay.Visibility == Visibility.Visible || VideoPanel.Visibility != Visibility.Visible))
            {
                VideoPlayer.Visibility = Visibility.Visible;
                _ = CompleteVideoTransitionAsync();
            }
        });
    }

    private void OnESAdded(object? sender, MediaPlayerESAddedEventArgs e)
    {
        Logger.Info($"[Subtitle] ESAdded: type={e.Type} id={e.Id}");
        if (e.Type != TrackType.Text)
            return;

        Dispatcher.InvokeAsync(() =>
        {
            Logger.Info($"[Subtitle] ESAdded (Text track id={e.Id}): preferredSubtitleApplied={_preferredSubtitleApplied}");
            if (_preferredSubtitleApplied)
                return;

            ApplySubtitleSelection("ESAdded");
        });
    }

    private void OnMediaFailed(object? sender, EventArgs e)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _lastPlaybackError = "VLC playback failed";
            _historyTimer.Stop();
            Logger.Error("Media playback failed");
            ShowIdleOverlay();
            AppendLog("MEDIA ERROR: VLC playback failed");
            ShowDiag("Playback error � VLC could not play this file");
        });
    }

    private void OnMediaOpening(object? sender, EventArgs e)
    {
        Logger.Info("[Playback] Media opening");
    }

    private void OnMediaBuffering(object? sender, MediaPlayerBufferingEventArgs e)
    {
        Logger.Info($"[Playback] Buffering {e.Cache:0.#}%");
    }

    private void OnMediaPaused(object? sender, EventArgs e)
    {
        Logger.Info("[Playback] Media paused event");
    }

    private void HideIdleOverlay()
    {
        StopKaraokeSession();
        IdleOverlay.Visibility = Visibility.Collapsed;
        IdleOverlay.IsHitTestVisible = false;

        // VideoPanel was pre-created Hidden (HWND exists at correct size, just SW_HIDE).
        // Switching to Visible is SW_SHOW only � no resize, no WM_PAINT white flash.
        VideoPanel.Visibility = Visibility.Visible;

        if (VideoPanel.FindName("VideoBrightnessOverlay") is UIElement brightnessOverlay)
            brightnessOverlay.Visibility = Visibility.Visible;

        ApplyBrightnessOverlay();
    }

    private void BeginVideoTransition()
    {
        _videoTransitionCts?.Cancel();
        _videoTransitionCts?.Dispose();
        _videoTransitionCts = new CancellationTokenSource();

        VideoTransitionOverlay.Visibility = Visibility.Visible;
        VideoTransitionOverlay.Opacity = 1;
        VideoTransitionOverlay.IsHitTestVisible = false;

        if (VideoPanel.FindName("VideoBrightnessOverlay") is UIElement brightnessOverlay)
        {
            brightnessOverlay.Opacity = 0;
            brightnessOverlay.Visibility = Visibility.Visible;
        }

        Logger.Info($"[VideoTransition] Begin: VideoPlayer={VideoPlayer.Visibility}, IdleOverlay={IdleOverlay.Visibility}, Brightness={VideoBrightnessOverlay.Opacity:0.###}");
    }

    private async Task CompleteVideoTransitionAsync()
    {
        var transitionCts = _videoTransitionCts;
        if (transitionCts is null)
        {
            // The transition was cancelled mid-flight (e.g. ShowIdleOverlay was called
            // during EnterFullscreenCleanAsync while BeginVideoTransition was already
            // pending). Media is now playing so we still need to reveal the video panel.
            await Dispatcher.InvokeAsync(() =>
            {
                HideIdleOverlay();
                VideoTransitionOverlay.Visibility = Visibility.Collapsed;
                VideoTransitionOverlay.Opacity = 0;
                ApplyBrightnessOverlay();
                Logger.Info("[VideoTransition] Complete (no-CTS fallback): video panel revealed");
            });
            return;
        }

        try
        {
            await Task.Delay(180, transitionCts.Token).ConfigureAwait(false);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_videoTransitionCts, transitionCts) || transitionCts.IsCancellationRequested)
                    return;

                HideIdleOverlay();
                VideoTransitionOverlay.Visibility = Visibility.Collapsed;
                VideoTransitionOverlay.Opacity = 0;
                ApplyBrightnessOverlay();
                Logger.Info($"[VideoTransition] Complete: VideoPlayer={VideoPlayer.Visibility}, IdleOverlay={IdleOverlay.Visibility}, Brightness={VideoBrightnessOverlay.Opacity:0.###}");
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelVideoTransition()
    {
        _videoTransitionCts?.Cancel();
        _videoTransitionCts?.Dispose();
        _videoTransitionCts = null;
        VideoTransitionOverlay.Visibility = Visibility.Collapsed;
        VideoTransitionOverlay.Opacity = 0;
    }

    private void ShowIdleOverlay()
    {
        CancelVideoTransition();

        // In audio-only mode (radio or music playing server-side, OR browser local playback active)
        // the fullscreen overlay is a plain black screen � no QR, no text, nothing distracting.
        // For radio we also treat "connecting" (URL set but stream not yet open) as active
        // because the background connection task is async and IsPlaying flips true only after
        // the MediaFoundationReader opens � typically 5-30 s after Play() is called.
        var radioStatus = _radioPlayer.GetStatus();
        var isolatedVideoActive = IsIsolatedVideoActive;
        var audioOnly = (radioStatus.IsPlaying || !string.IsNullOrEmpty(radioStatus.StationUrl))
                     || _musicPlayer.GetStatus().IsPlaying
                     || (_webServer?.BrowserLocalPlaying ?? false);
        if (FindName("IdleOverlayContent") is UIElement content)
            content.Visibility = audioOnly || isolatedVideoActive ? Visibility.Collapsed : Visibility.Visible;

        // Refresh the QR image in case it wasn't loaded yet when UpdateServerUrlDisplay ran.
        if (!audioOnly
            && !isolatedVideoActive
            && _serverUrl is not null
            && FindName("FullscreenQrImage") is System.Windows.Controls.Image qrImage
            && qrImage.Source is null)
        {
            try { qrImage.Source = CreateQrBitmapSource(_serverUrl); }
            catch (Exception ex) { Logger.Error("Failed to refresh idle overlay QR", ex); }
        }

        // IdleOverlay is the fullscreen idle/QR screen � only relevant in video mode.
        // In windowed mode the regular UI is visible, so the overlay must stay hidden
        // to avoid covering and blocking the window.
        if (_isVideoMode)
        {
            IdleOverlay.Visibility = isolatedVideoActive ? Visibility.Collapsed : Visibility.Visible;
            IdleOverlay.IsHitTestVisible = !isolatedVideoActive;
        }

        // Start karaoke lyric overlay when music is playing in fullscreen
        if (_isVideoMode && audioOnly)
        {
            var ms = _musicPlayer.GetStatus();
            if (ms.IsPlaying || ms.IsPaused)
                StartKaraokeSession();
            else
                StopKaraokeSession();
        }
        else
        {
            StopKaraokeSession();
        }

        // Collapse VideoPanel only when not in video mode. When in video mode keep
        // it Hidden so the HWND stays at the correct size and SW_SHOW later won't
        // cause a resize/repaint white flash.
        if (!_isVideoMode)
            VideoPanel.Visibility = Visibility.Collapsed;
        else if (VideoPanel.Visibility == Visibility.Visible)
            VideoPanel.Visibility = Visibility.Hidden;

        // Keep idle screen dark even when brightness overlay had been raised during playback.
        if (VideoPanel.FindName("VideoBrightnessOverlay") is UIElement brightnessOverlay)
        {
            brightnessOverlay.Opacity = 0;
            brightnessOverlay.Visibility = Visibility.Visible;
        }
    }

    private void ShowBanner()
    {
        _bannerTimer.Stop();

        if (_videoOverlay != null && _isVideoMode)
        {
            // Ensure overlay window is visible
            _videoOverlay.Show();

            // Get the text with play/pause indicator
            var icon = _isPaused ? "⏸" : "🎬";
            var displayName = string.IsNullOrWhiteSpace(_currentPlaybackDisplayName)
                ? Path.GetFileNameWithoutExtension(_currentFilePath ?? "")
                : _currentPlaybackDisplayName;
            var text = icon + "  " + displayName;
            _videoOverlay.UpdatePosition(this);
            _videoOverlay.ShowText(text);
        }

        // Auto-hide after 4 seconds if not paused
        if (!_isPaused)
            _bannerTimer.Start();
    }

    private void HideBanner()
    {
        _bannerTimer.Stop();
        _videoOverlay?.HideText();
    }

    // Returns current playback state for the web interface
    private PlaybackStatus GetPlaybackStatus()
    {
        var result = new PlaybackStatus();
        Dispatcher.Invoke(() =>
        {
            var hasSubtitles = _hasSubtitles;
            var subtitlesEnabled = _subtitlesEnabled;
            var audioTracks = Array.Empty<TrackOption>();
            var subtitleTracks = Array.Empty<TrackOption>();
            var currentAudioTrackId = -1;
            var currentSubtitleTrackId = -1;
            var chapters = Array.Empty<ChapterInfo>();
            var currentChapter = -1;
            try
            {
                // Guard: AudioTrackDescription and SpuDescription call into native
                // LibVLC memory. Accessing them after Stop/Dispose causes an
                // AccessViolationException. Only call when media is loaded and active.
                var isActive = _mediaPlayer.Media is not null
                    && _mediaPlayer.State is not VLCState.Stopped
                                          and not VLCState.NothingSpecial
                                          and not VLCState.Ended
                                          and not VLCState.Error;
                if (isActive)
                {
                    audioTracks = BuildTrackOptions(_mediaPlayer.AudioTrackDescription, includeOffTrack: false);
                    currentAudioTrackId = _mediaPlayer.AudioTrack;
                    if (currentAudioTrackId >= 0)
                        _lastAudioTrackId = currentAudioTrackId;

                    subtitleTracks = BuildTrackOptions(_mediaPlayer.SpuDescription, includeOffTrack: true);
                    if (subtitleTracks.Any(t => t.Id >= 0))
                        hasSubtitles = true;

                    var currentSpu = _mediaPlayer.Spu;
                    currentSubtitleTrackId = currentSpu;
                    subtitlesEnabled = currentSpu != -1;
                    if (currentSpu >= 0)
                        _lastSubtitleTrackId = currentSpu;

                    // Chapter navigation
                    var chapterCount = _mediaPlayer.ChapterCount;
                    if (chapterCount > 1)
                    {
                        currentChapter = _mediaPlayer.Chapter;
                        try
                        {
                            var descs = _mediaPlayer.FullChapterDescriptions(-1);
                            chapters = descs.Select((d, i) => new ChapterInfo(
                                i,
                                string.IsNullOrWhiteSpace(d.Name) ? $"Chapter {i + 1}" : d.Name,
                                d.TimeOffset / 1000d,
                                d.Duration / 1000d)).ToArray();
                        }
                        catch
                        {
                            chapters = Enumerable.Range(0, chapterCount)
                                .Select(i => new ChapterInfo(i, $"Chapter {i + 1}", 0, 0))
                                .ToArray();
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Could not inspect subtitle tracks", ex);
            }

            var vlcActive = _mediaPlayer.Media is not null
                && _mediaPlayer.State is not VLCState.Stopped
                                       and not VLCState.NothingSpecial
                                       and not VLCState.Ended;
            var isolatedStatus = _videoPlayerManager?.LastStatus;
            var isolatedVideoActive = _videoPlayerManager is { IsProcessRunning: true, IsConnected: true }
                && !string.IsNullOrEmpty(_currentFilePath);
            var activeVideoPath = isolatedStatus?.CurrentFilePath ?? _currentFilePath;
            var isolatedIsPlaying = isolatedStatus?.IsPlaying ?? !_isPaused;
            var videoActive = vlcActive || isolatedVideoActive;
            var statusAudioTracks = isolatedVideoActive && isolatedStatus is not null
                ? isolatedStatus.AudioTracks
                    .Select(track => new TrackOption(
                        track.Id,
                        track.Name,
                        GuessTrackLanguage(track.Name),
                        TrackNameContains(track.Name, "forced"),
                        TrackNameContains(track.Name, "default")))
                    .ToArray()
                : audioTracks;
            var statusSubtitleTracks = isolatedVideoActive && isolatedStatus is not null
                ? isolatedStatus.SubtitleTracks
                    .Select(track => new TrackOption(
                        track.Id,
                        track.Name,
                        GuessTrackLanguage(track.Name),
                        TrackNameContains(track.Name, "forced"),
                        TrackNameContains(track.Name, "default")))
                    .ToArray()
                : subtitleTracks;

            // When VLC is idle, fall back to the music player so that sync can
            // read IsPlaying / FilePath / position during music-only playback.
            var musicStatus = videoActive ? null : _musicPlayer.GetStatus();

            var positionSeconds = vlcActive
                ? GetCurrentVideoPositionSeconds()
                : isolatedVideoActive
                    ? Math.Max(0, isolatedStatus?.PositionSeconds ?? _positionMs / 1000d)
                    : Math.Max(0, musicStatus?.Position ?? 0);
            var durationSeconds = vlcActive
                ? GetCurrentVideoDurationSeconds()
                : isolatedVideoActive
                    ? Math.Max(0, isolatedStatus?.DurationSeconds ?? _duration.TotalSeconds)
                    : Math.Max(0, musicStatus?.Duration ?? 0);
            var webUiNavigateId = _pendingWebUiNavigateId;
            var webUiNavigateFolder = _pendingWebUiNavigateFolder ?? string.Empty;
            _pendingWebUiNavigateId = 0;
            _pendingWebUiNavigateFolder = null;

            result = new PlaybackStatus
            {
                IsPlaying = vlcActive || (isolatedVideoActive ? isolatedIsPlaying : (musicStatus?.IsPlaying ?? false)),
                IsPaused = vlcActive
                    ? _isPaused
                    : isolatedVideoActive
                        ? (isolatedStatus?.IsPaused ?? _isPaused)
                        : (musicStatus?.IsPaused ?? false),
                PositionSeconds = positionSeconds,
                DurationSeconds = durationSeconds,
                Title = activeVideoPath != null ? Path.GetFileNameWithoutExtension(activeVideoPath) : "",
                Volume = _volume,
                IsMuted = _mediaPlayer.Mute,
                LastError = isolatedVideoActive && !string.IsNullOrWhiteSpace(isolatedStatus?.LastError)
                    ? isolatedStatus!.LastError
                    : _lastPlaybackError,
                CanResume = _pendingResumePosition is not null,
                ResumePositionSeconds = Math.Max(0, _pendingResumePosition?.TotalSeconds ?? 0),
                SmartResumeApplied = _smartResumeApplied,
                Brightness = _brightness,
                Sharpness = _sharpness,
                Saturation = _saturation,
                AudioBoost = _audioBoost,
                PlaybackSpeed = _playbackSpeed,
                Zoom = _zoom,
                SubtitlesEnabled = subtitlesEnabled,
                HasSubtitles = isolatedVideoActive ? isolatedStatus?.HasSubtitles ?? hasSubtitles : hasSubtitles,
                AudioTracks = statusAudioTracks,
                SubtitleTracks = statusSubtitleTracks,
                CurrentAudioTrackId = isolatedVideoActive ? isolatedStatus?.CurrentAudioTrack ?? currentAudioTrackId : currentAudioTrackId,
                CurrentSubtitleTrackId = isolatedVideoActive ? isolatedStatus?.CurrentSubtitleTrack ?? currentSubtitleTrackId : currentSubtitleTrackId,
                PreviousTitle = GetAdjacentVideoTitle(-1),
                NextTitle = GetAdjacentVideoTitle(1),
                FilePath = videoActive ? activeVideoPath : musicStatus?.CurrentPath,
                Queue = GetPlaybackQueue(),
                QueueCount = _playbackQueue.Count,
                Chapters = chapters,
                CurrentChapter = currentChapter,
                EqPreset = videoActive ? _currentEqPreset : (musicStatus?.EqPreset ?? _currentEqPreset),
                ReverbPreset = videoActive ? _currentReverbPreset : (musicStatus?.ReverbPreset ?? _currentReverbPreset),
                WebUiNavigateId = webUiNavigateId,
                WebUiNavigateFolderPath = webUiNavigateFolder
            };
        });
        return result;
    }

    private double GetCurrentVideoPositionSeconds()
    {
        var positionMs = GetCurrentVideoPositionMilliseconds();

        return Math.Max(0, positionMs / 1000d);
    }

    private long GetCurrentVideoPositionMilliseconds()
    {
        var positionMs = Math.Max(0, Interlocked.Read(ref _positionMs));
        if (positionMs <= 0)
            positionMs = Math.Max(0, _mediaPlayer.Time);

        if (positionMs <= 0)
        {
            var fallbackDurationMs = GetCurrentVideoDurationMilliseconds();
            if (fallbackDurationMs > 0 && _mediaPlayer.Position > 0)
                positionMs = (long)Math.Round(fallbackDurationMs * _mediaPlayer.Position);
        }

        if (positionMs <= 0 || _positionClockStartedUtc is not null)
            positionMs = Math.Max(positionMs, GetPositionClockMilliseconds());

        var durationMs = GetCurrentVideoDurationMilliseconds();
        if (durationMs > 0 && positionMs > durationMs)
            positionMs = durationMs;

        return Math.Max(0, positionMs);
    }

    private long GetPositionClockMilliseconds()
    {
        if (_positionClockStartedUtc is not DateTimeOffset startedUtc)
            return Math.Max(0, _positionBaseMs);

        var elapsed = DateTimeOffset.UtcNow - startedUtc;
        var speed = Math.Max(0.1, _playbackSpeed);
        return Math.Max(0, _positionBaseMs + (long)Math.Round(elapsed.TotalMilliseconds * speed));
    }

    private void StartPositionClock(long positionMs)
    {
        _positionBaseMs = Math.Max(0, positionMs);
        _positionClockStartedUtc = DateTimeOffset.UtcNow;
        Interlocked.Exchange(ref _positionMs, _positionBaseMs);
    }

    private void StopPositionClock(long positionMs)
    {
        _positionBaseMs = Math.Max(0, positionMs);
        _positionClockStartedUtc = null;
        Interlocked.Exchange(ref _positionMs, _positionBaseMs);
    }

    private double GetCurrentVideoDurationSeconds() =>
        Math.Max(0, GetCurrentVideoDurationMilliseconds() / 1000d);

    private long GetCurrentVideoDurationMilliseconds()
    {
        var durationMs = _duration > TimeSpan.Zero
            ? (long)_duration.TotalMilliseconds
            : 0;

        if (durationMs <= 0)
            durationMs = Math.Max(0, _mediaPlayer.Length);

        return durationMs;
    }

    private void SeekTo(double seconds)
    {
        Dispatcher.Invoke(() =>
        {
            try
            {
                var ms = (long)Math.Max(0, seconds * 1000);

                // Check if isolated video player is running
                if (_videoPlayerManager is not null && _videoPlayerManager.IsProcessRunning)
                {
                    SeekVideoIsolated(seconds);
                    Interlocked.Exchange(ref _positionMs, ms);
                    StartPositionClock(ms);
                    _pendingResumePosition = null;
                    return;
                }

                // Legacy VLC player
                _mediaPlayer.Time = ms;
                Interlocked.Exchange(ref _positionMs, ms);
                StartPositionClock(ms);
                _pendingResumePosition = null;
            }
            catch (Exception ex) { Logger.Error("Seek failed", ex); }
        });
    }

    private void SkipBy(double seconds)
    {
        Dispatcher.Invoke(() =>
        {
            if (_mediaPlayer.Media is null)
                return;

            var target = TimeSpan.FromMilliseconds(Interlocked.Read(ref _positionMs)) + TimeSpan.FromSeconds(seconds);
            if (target < TimeSpan.Zero)
                target = TimeSpan.Zero;

            if (_duration > TimeSpan.Zero && target > _duration)
                target = _duration;

            var targetMs = (long)target.TotalMilliseconds;
            _mediaPlayer.Time = targetMs;
            Interlocked.Exchange(ref _positionMs, targetMs);
            StartPositionClock(targetMs);
        });
    }

    private void PlayAdjacent(int direction)
    {
        if (direction > 0 && TryPlayNextQueuedMovie())
            return;

        string? nextPath = null;
        Dispatcher.Invoke(() => nextPath = GetAdjacentVideoPath(direction));

        if (!string.IsNullOrWhiteSpace(nextPath))
            PlayMovie(nextPath);
    }

    private bool TryPlayNextQueuedMovie()
    {
        var hasQueuedMovie = false;
        Dispatcher.Invoke(() => hasQueuedMovie = _playbackQueue.Count > 0);
        if (!hasQueuedMovie)
            return false;

        PlayNextQueuedMovie();
        return true;
    }

    private string? GetAdjacentVideoPath(int direction)
    {
        return GetAdjacentVideoPath(_currentFilePath, direction);
    }

    private string? GetAdjacentVideoTitle(int direction)
    {
        var currentFilePath = _currentFilePath;
        if (!string.Equals(_adjacentVideoCacheCurrentPath, currentFilePath, StringComparison.OrdinalIgnoreCase))
        {
            RefreshAdjacentVideoCache(currentFilePath);
            return null;
        }

        var path = direction < 0 ? _previousAdjacentVideoPath : _nextAdjacentVideoPath;
        return string.IsNullOrWhiteSpace(path) ? null : Path.GetFileNameWithoutExtension(path);
    }

    private void RefreshAdjacentVideoCache(string? currentFilePath)
    {
        if (string.IsNullOrWhiteSpace(currentFilePath)
            || Interlocked.Exchange(ref _adjacentVideoCacheRefreshInProgress, 1) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            string? previousPath = null;
            string? nextPath = null;

            try
            {
                previousPath = GetAdjacentVideoPath(currentFilePath, -1);
                nextPath = GetAdjacentVideoPath(currentFilePath, 1);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
            finally
            {
                Dispatcher.BeginInvoke(() =>
                {
                    var isStillCurrentPath = string.Equals(
                        _currentFilePath,
                        currentFilePath,
                        StringComparison.OrdinalIgnoreCase);
                    if (isStillCurrentPath)
                    {
                        _adjacentVideoCacheCurrentPath = currentFilePath;
                        _previousAdjacentVideoPath = previousPath;
                        _nextAdjacentVideoPath = nextPath;
                    }

                    Interlocked.Exchange(ref _adjacentVideoCacheRefreshInProgress, 0);

                    if (isStillCurrentPath)
                        UpdateIsolatedPlayerNavigationTitles();
                    else if (!string.IsNullOrWhiteSpace(_currentFilePath))
                        RefreshAdjacentVideoCache(_currentFilePath);
                });
            }
        });
    }

    private string? GetAdjacentVideoPath(string? currentFilePath, int direction)
    {
        if (string.IsNullOrWhiteSpace(currentFilePath))
            return null;

        var directory = Path.GetDirectoryName(currentFilePath);
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return null;

        var files = Directory.EnumerateFiles(directory)
            .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (files.Length == 0)
            return null;

        var currentIndex = Array.FindIndex(files, f => string.Equals(f, currentFilePath, StringComparison.OrdinalIgnoreCase));
        if (currentIndex < 0)
            return null;

        var nextIndex = currentIndex + Math.Sign(direction);
        return nextIndex >= 0 && nextIndex < files.Length ? files[nextIndex] : null;
    }

    private void SetVolume(double volume)
    {
        Dispatcher.Invoke(() =>
        {
            _volume = Math.Clamp(volume, 0, 1);
            ApplyAudioLevel();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoVolumeIsolated();

            SavePlaybackPreferences();
        });
    }

    private void ToggleMute()
    {
        Dispatcher.Invoke(() => _mediaPlayer.Mute = !_mediaPlayer.Mute);
    }

    private void SetBrightness(double brightness)
    {
        Dispatcher.Invoke(() =>
        {
            _brightness = Math.Clamp(brightness, 0, 1);
            ApplyBrightnessOverlay();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoBrightnessIsolated();

            SaveCurrentMoviePreferences();
            SavePlaybackPreferences();
        });
    }

    private void SetAudioBoost(double audioBoost)
    {
        Dispatcher.Invoke(() =>
        {
            _audioBoost = Math.Clamp(audioBoost, 1, 2);
            ApplyAudioLevel();
            SavePlaybackPreferences();
        });
    }

    private void SetSaturation(double saturation)
    {
        Dispatcher.Invoke(() =>
        {
            _saturation = Math.Clamp(saturation, 0, 2);
            ApplyBrightnessOverlay();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoSaturationIsolated();

            SaveCurrentMoviePreferences();
            SavePlaybackPreferences();
        });
    }

    private void SetSharpness(double sharpness)
    {
        Dispatcher.Invoke(() =>
        {
            var clampedSharpness = Math.Clamp(sharpness, 0, 1);
            if (Math.Abs(_sharpness - clampedSharpness) < 0.0001)
                return;

            _sharpness = clampedSharpness;

            var filePath = _currentFilePath;
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoSharpnessIsolated();
            else if (!string.IsNullOrWhiteSpace(filePath) && _mediaPlayer.Media is not null)
            {
                RestartMediaQuietly();
            }

            SaveCurrentMoviePreferences();
            SavePlaybackPreferences();
        });
    }

    private void SetZoom(double zoom)
    {
        Dispatcher.Invoke(() =>
        {
            _zoom = Math.Clamp(zoom, 0.5, 2);
            ApplyVideoZoom();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoZoomIsolated();

            SaveCurrentMoviePreferences();
            SavePlaybackPreferences();
        });
    }

    private void SetPlaybackSpeed(double playbackSpeed)
    {
        Dispatcher.Invoke(() =>
        {
            _playbackSpeed = Math.Clamp(playbackSpeed, 0.5, 2);
            _mediaPlayer.SetRate((float)_playbackSpeed);
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoPlaybackSpeedIsolated();

            SavePlaybackPreferences();
            SaveCurrentMoviePreferences();
        });
    }

    private void ToggleSubtitles()
    {
        Dispatcher.Invoke(() =>
        {
            if (_mediaPlayer.Media is null)
            {
                _subtitlesEnabled = !_subtitlesEnabled;
                SavePlaybackPreferences();
                return;
            }

            var currentSpu = _mediaPlayer.Spu;
            var currentlyEnabled = currentSpu != -1;
            if (currentlyEnabled && currentSpu >= 0)
                _lastSubtitleTrackId = currentSpu;

            if (currentlyEnabled)
            {
                _mediaPlayer.SetSpu(-1);
                _subtitlesEnabled = false;
            }
            else
            {
                var restoreTrack = GetPreferredSubtitleTrackId();
                if (restoreTrack is null)
                {
                    _hasSubtitles = false;
                    _subtitlesEnabled = false;
                }
                else
                {
                    _mediaPlayer.SetSpu(restoreTrack.Value);
                    _lastSubtitleTrackId = restoreTrack.Value;
                    _subtitlesEnabled = true;
                }
            }

            SavePlaybackPreferences();
        });
    }

    private void SaveCurrentPlaybackPosition()
    {
        if (string.IsNullOrWhiteSpace(_currentFilePath) || _mediaPlayer.Media is null)
            return;

        _playbackHistory.SavePosition(_currentFilePath, TimeSpan.FromMilliseconds(Interlocked.Read(ref _positionMs)), _duration, _config.PlaybackHistoryLimit);
    }

    private void SaveCurrentMoviePreferences()
    {
        if (_isApplyingMoviePreferences || string.IsNullOrWhiteSpace(_currentFilePath))
            return;

        _playbackHistory.SavePreferences(_currentFilePath, new MoviePlaybackPreferences
        {
            Brightness = _brightness,
            Sharpness = _sharpness,
            Saturation = _saturation,
            Zoom = _zoom,
            ForceSwAudio = _forceSwAudio
        });
    }

    private void FixAudio()
    {
        var filePath = _currentFilePath;
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        _forceSwAudio = true;
        SaveCurrentMoviePreferences();
        AppendLog("[Audio] Software decode enabled � restarting playback...");
        PlayMovie(filePath);
    }

    private WebServer CreateWebServer(AppConfig config)
    {
        _appUpdater?.Stop();
        _appUpdater = new RemotePlay.Services.AppUpdater();
        _appUpdater.ShutdownRequested = ExitApplication;
        _appUpdater.Start(config);

        return new WebServer(config, new WebServerCallbacks
        {
            Play = path =>
            {
                _currentPlaybackDisplayName = null;
                PlayMovie(path);
            },
            PlayAtPosition = (path, position) =>
            {
                _currentPlaybackDisplayName = null;
                PlayMovie(path, position);
            },
            PlayNamed = (path, displayName) =>
            {
                _currentPlaybackDisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim();
                PlayMovie(path, 0, isLiveTv: true);
            },
            Stop = StopMovie,
            Pause = TogglePause,
            GetStatus = GetPlaybackStatus,
            Seek = SeekTo,
            Skip = SkipBy,
            SetVolume = SetVolume,
            ToggleMute = ToggleMute,
            SetBrightness = SetBrightness,
            SetSharpness = SetSharpness,
            SetSaturation = SetSaturation,
            SetZoom = SetZoom,
            SetAudioBoost = SetAudioBoost,
            SetPlaybackSpeed = SetPlaybackSpeed,
            ToggleSubtitles = ToggleSubtitles,
            SetAudioTrack = SetAudioTrack,
            SetSubtitleTrack = SetSubtitleTrack,
            SeekToChapter = SeekToChapter,
            SetEqPreset = SetEqPreset,
            SetReverbPreset = SetReverbPreset,
            PlayAdjacent = PlayAdjacent,
            Enqueue = EnqueueMovie,
            RemoveFromQueue = RemoveFromPlaybackQueue,
            MoveQueueItem = MovePlaybackQueueItem,
            ClearQueue = ClearPlaybackQueue,
            ClearPlaybackHistory = _playbackHistory.Clear,
            MarkWatchedHistory = _playbackHistory.MarkWatched,
            GetDisplayDiagnostics = GetDisplayDiagnostics,
            FixAudio = FixAudio,
            // Music � backed by WPF MediaPlayer, not VLC
            PlayMusic      = (path, pos) =>
            {
                _musicPlayer.Play(path, pos);
                if (_isVideoMode)
                    Dispatcher.InvokeAsync(ShowIdleOverlay);
            },
            PauseMusic     = _musicPlayer.Pause,
            StopMusic      = _musicPlayer.Stop,
            GetMusicStatus = _musicPlayer.GetStatus,
            SeekMusic      = _musicPlayer.Seek,
            SetMusicVolume = _musicPlayer.SetVolume,
            SetMusicBoost  = _musicPlayer.SetBoost,
            SetMusicNextTrack = _musicPlayer.SetNextTrack,
            SetMusicReverbPreset = _musicPlayer.SetReverbPreset,
            SetMusicReverbStrength = _musicPlayer.SetReverbStrength,
            SetMusicReverbDryLevel = _musicPlayer.SetReverbDryLevel,
            SetMusicReverbPreDelayMs = _musicPlayer.SetReverbPreDelayMs,
            SetMusicReverbBypass = _musicPlayer.SetReverbBypass,
            SetMusicEqPreset     = _musicPlayer.SetEqPreset,
            SetMusicVocalRemovalMode = _musicPlayer.SetVocalMode,
            // Radio � backed by RadioPlayer + RadioBrowserClient
            RadioSearch         = (q, c, t, l, o) => _radioBrowser.SearchAsync(q, c, t, l, o),
            RadioTopStations    = (l, o) => _radioBrowser.TopStationsAsync(l, o),
            RadioStationCount   = () => _radioBrowser.GetStationCountAsync(),
            RadioGetTags        = (cc) => _radioBrowser.GetTagsAsync(cc),
            RadioGetCountries   = () => _radioBrowser.GetCountriesAsync(),
            RadioPlay           = _radioPlayer.Play,
            RadioStop           = _radioPlayer.Stop,
            RadioSetVolume      = _radioPlayer.SetVolume,
            RadioSetBoost       = _radioPlayer.SetBoost,
            RadioSeek           = _radioPlayer.Seek,
            RadioGetStatus      = _radioPlayer.GetStatus,
            RadioGetFavorites   = _radioBrowser.GetFavorites,
            RadioToggleFavorite = _radioBrowser.ToggleFavorite,
            RadioIsFavorite     = _radioBrowser.IsFavorite,
            RadioIsFavoriteByUrl = _radioBrowser.IsFavoriteByUrl,
            RadioIsFavoriteByName = _radioBrowser.IsFavoriteByName,
            RadioNotifyAlive    = _radioPlayer.NotifyAudioAlive,
            RadioResolveUrl     = (uuid, fallback) => _radioBrowser.ResolveStationUrlAsync(uuid, fallback),
            RadioSetReverbPreset = _radioPlayer.SetReverbPreset,
            RadioSetEqPreset     = _radioPlayer.SetEqPreset,
            SaveExpertMode       = on =>
            {
                _config = _config with { ExpertMode = on };
                _appConfigService.Save(_config);
            },
            SaveDebugMode        = on =>
            {
                _config = _config with { DebugMode = on };
                _appConfigService.Save(_config);
            },
            SaveSettings         = updatedConfig =>
            {
                // All _config reads/writes must happen on the UI thread to avoid races with
                // SaveWindowLayout (which also reads _config and writes to disk on the UI thread).
                Dispatcher.Invoke(() =>
                {
                    _config = updatedConfig with
                    {
                        // Preserve WPF-only fields that must not be overwritten from the web UI
                        // Note: Port IS allowed through from the web UI (user tested it before saving)
                        UseHttps          = _config.UseHttps,
                        Volume            = _config.Volume,
                        Brightness        = _config.Brightness,
                        Zoom              = _config.Zoom,
                        AudioBoost        = _config.AudioBoost,
                        PlaybackSpeed     = _config.PlaybackSpeed,
                        SubtitlesEnabled  = _config.SubtitlesEnabled,
                        WindowWidth       = _config.WindowWidth,
                        WindowHeight      = _config.WindowHeight,
                        WindowLeft        = _config.WindowLeft,
                        WindowTop         = _config.WindowTop,
                        WindowMaximized   = _config.WindowMaximized,
                        BrowserColNameWidth   = _config.BrowserColNameWidth,
                        BrowserColTypeWidth   = _config.BrowserColTypeWidth,
                        BrowserColTargetWidth = _config.BrowserColTargetWidth,
                        LinkBrowserLeftDir    = _config.LinkBrowserLeftDir,
                        LinkBrowserRightDir   = _config.LinkBrowserRightDir,
                        InstanceId        = _config.InstanceId,
                    };
                    _appConfigService.Save(_config);
                    _isInitializingSettings = true;
                    try
                    {
                        ApplySettingsSideEffects();
                        PopulateSettingsFromConfig();
                    }
                    finally
                    {
                        _isInitializingSettings = false;
                    }
                });
            },
            RestartApp = () => Dispatcher.Invoke(() =>
            {
                _appConfigService.Save(_config);
                System.Windows.Application.Current.Shutdown();
                System.Diagnostics.Process.Start(System.Diagnostics.Process.GetCurrentProcess().MainModule!.FileName!);
            }),
            RestartServer = () => Dispatcher.Invoke(() =>
            {
                _appConfigService.Save(_config);
                _ = StartServerPipelineAsync(_config, isRestart: true);
            }),
        }, _broadcaster, _playbackHistory, _appUpdater, _dlna);
    }

    private void ApplyAudioLevel()
    {
        try
        {
            _mediaPlayer.Volume = (int)Math.Round(_volume * _audioBoost * 100);
        }
        catch (Exception ex)
        {
            Logger.Error("Could not apply audio level", ex);
        }
    }

    private void ApplyVideoZoom()
    {
        try
        {
            var zoom = Math.Clamp(_zoom, 0.5, 2);

            // Keep VLC in auto-fit mode and apply smooth UI zoom as a visual transform.
            _mediaPlayer.Scale = 0f;

            if (Math.Abs(zoom - 1) < 0.0001)
            {
                VideoPlayer.RenderTransform = System.Windows.Media.Transform.Identity;
                return;
            }

            var width = Math.Max(0, VideoPlayer.ActualWidth);
            var height = Math.Max(0, VideoPlayer.ActualHeight);
            var offsetX = -((zoom - 1) * width) / 2;
            var offsetY = -((zoom - 1) * height) / 2;

            var transform = new System.Windows.Media.TransformGroup();
            transform.Children.Add(new System.Windows.Media.ScaleTransform(zoom, zoom));
            transform.Children.Add(new System.Windows.Media.TranslateTransform(offsetX, offsetY));
            VideoPlayer.RenderTransformOrigin = new System.Windows.Point(0, 0);
            VideoPlayer.RenderTransform = transform;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not apply video zoom", ex);
        }
    }

    private void ApplyBrightnessOverlay()
    {
        var nativeApplied = false;

        // Native VLC brightness uses 1.0 as normal.
        // Map slider 0..1 to VLC 0..2 so 50% = normal.
        // Saturation uses 1.0 as neutral.
        try
        {
            var adjustments = VideoAdjustmentMapper.Map(_brightness, _saturation);
            var requiresAdjustment = VideoAdjustmentMapper.RequiresAdjustment(adjustments);

            _mediaPlayer.SetAdjustInt(VideoAdjustOption.Enable, requiresAdjustment ? 1 : 0);
            if (requiresAdjustment)
            {
                _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Brightness, adjustments.Brightness);
                _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Contrast, adjustments.Contrast);
                _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Gamma, adjustments.Gamma);
                _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Saturation, adjustments.Saturation);
            }

            nativeApplied = true;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not apply native VLC brightness", ex);
        }

        if (VideoPanel.FindName("VideoBrightnessOverlay") is UIElement brightnessOverlay)
        {
            // Only add extra highlight above 50% when native path is active.
            // Otherwise keep legacy overlay behavior as fallback.
            brightnessOverlay.Opacity = nativeApplied
                ? Math.Max(0, _brightness - 0.5) * 0.35
                : _brightness * 0.45;
        }
    }

    private void ApplySharpnessMediaOptions(Media media)
    {
        ArgumentNullException.ThrowIfNull(media);

        if (_sharpness <= 0.001)
            return;

        // VLC sharpen filter is configured at media start time.
        // Use a stronger non-linear mapping so mid slider values remain visible.
        var sigma = Math.Clamp(0.1 + (_sharpness * _sharpness * 9.9), 0.1, 10);
        media.AddOption(":video-filter=sharpen");
        media.AddOption($":sharpen-sigma={sigma.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
        Logger.Info($"[Video] Sharpness enabled: slider={_sharpness:0.##}, sigma={sigma:0.##}");
    }

    private void SavePlaybackPreferences()
    {
        var updatedConfig = _appConfigFactory.CreateForPlaybackPreferences(
            _config,
            _volume,
            _brightness,
            _sharpness,
            _zoom,
            _audioBoost,
            _playbackSpeed,
            _subtitlesEnabled);

        _appConfigService.Save(updatedConfig);
    }

    private bool TryAttachSubtitle(Media media, string filePath)
    {
        var subtitlePath = FindSubtitlePath(filePath);
        if (subtitlePath is null)
            return false;

        media.AddOption($":sub-file={subtitlePath}");
        media.AddOption(_subtitlesEnabled ? ":sub-track=0" : ":sub-track=-1");
        AppendLog($"Subtitle detected: {Path.GetFileName(subtitlePath)}");
        return true;
    }

    private void ApplyPreferredAudioTrack()
    {
        try
        {
            if (_mediaPlayer.Media is null || _mediaPlayer.State is VLCState.Stopped
                    or VLCState.NothingSpecial or VLCState.Ended or VLCState.Error)
                return;

            var audioTracks = _mediaPlayer.AudioTrackDescription;
            if (audioTracks is null || audioTracks.Length == 0)
                return;

            var preferredTrack = FindPreferredTrackId(audioTracks, _config.PreferredAudioLanguage);
            if (preferredTrack is not null)
            {
                _mediaPlayer.SetAudioTrack(preferredTrack.Value);
                _lastAudioTrackId = preferredTrack.Value;
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Could not apply preferred audio track", ex);
        }
    }

    private int? GetPreferredSubtitleTrackId()
    {
        try
        {
            var subtitleTracks = _mediaPlayer.SpuDescription;
            if (subtitleTracks is null || subtitleTracks.Length == 0)
            {
                Logger.Info("[Subtitle] SpuDescription is empty � no tracks available yet");
                return null;
            }

            var trackList = string.Join(", ", subtitleTracks.Select(t => $"[{t.Id}] '{t.Name}'"));
            Logger.Info($"[Subtitle] Available tracks ({subtitleTracks.Length}): {trackList}");
            Logger.Info($"[Subtitle] Config: primary='{_config.PreferredSubtitleLanguage}' secondary='{_config.SecondarySubtitleLanguage}' forced={_config.PreferForcedSubtitles}");

            var forcedTrack = _config.PreferForcedSubtitles
                ? FindForcedTrackId(subtitleTracks)
                : null;
            if (forcedTrack is not null)
            {
                Logger.Info($"[Subtitle] Selected forced track id={forcedTrack}");
                return forcedTrack;
            }

            var primaryTrack = FindPreferredTrackId(subtitleTracks, _config.PreferredSubtitleLanguage);
            if (primaryTrack is not null)
            {
                Logger.Info($"[Subtitle] Selected primary language track id={primaryTrack}");
                return primaryTrack;
            }
            Logger.Info($"[Subtitle] No match for primary language '{_config.PreferredSubtitleLanguage}'");

            var secondaryTrack = FindPreferredTrackId(subtitleTracks, _config.SecondarySubtitleLanguage);
            if (secondaryTrack is not null)
            {
                Logger.Info($"[Subtitle] Selected secondary language track id={secondaryTrack}");
                return secondaryTrack;
            }

            if (_lastSubtitleTrackId is int lastTrack && subtitleTracks.Any(t => t.Id == lastTrack))
            {
                Logger.Info($"[Subtitle] Restored last used track id={lastTrack}");
                return lastTrack;
            }

            var firstTrack = subtitleTracks
                .Where(t => t.Id >= 0)
                .OrderBy(t => t.Id)
                .Select(t => (int?)t.Id)
                .FirstOrDefault();

            if (firstTrack is int firstId)
            {
                Logger.Info($"[Subtitle] Falling back to first available track id={firstId}");
                return firstId;
            }

            Logger.Info("[Subtitle] No usable track found");
            return null;
        }
        catch (Exception ex)
        {
            Logger.Error("Could not resolve subtitle track", ex);
            return null;
        }
    }

    private static int? FindForcedTrackId(IEnumerable<TrackDescription> tracks) =>
        tracks
            .Where(t => t.Id >= 0 && IsForcedTrack(t.Name))
            .Select(t => (int?)t.Id)
            .FirstOrDefault();

    private static int? FindPreferredTrackId(IEnumerable<TrackDescription> tracks, string language)
    {
        var usableTracks = tracks.Where(t => t.Id >= 0).ToArray();
        if (usableTracks.Length == 0)
            return null;

        var normalizedLanguage = NormalizeTrackToken(language);
        if (string.IsNullOrWhiteSpace(normalizedLanguage))
            return null;

        var preferredTrack = usableTracks
            .Where(t => TrackNameMatchesLanguage(t.Name, normalizedLanguage))
            .Select(t => (int?)t.Id)
            .FirstOrDefault();
        return preferredTrack;
    }

    internal static bool TrackNameMatchesLanguage(string? trackName, string language)
    {
        if (string.IsNullOrWhiteSpace(trackName))
            return false;

        var normalizedName = NormalizeTrackToken(trackName);
        if (string.IsNullOrWhiteSpace(normalizedName))
            return false;

        var normalizedLanguage = NormalizeTrackToken(language);
        if (string.IsNullOrWhiteSpace(normalizedLanguage))
            return false;

        var aliases = GetLanguageAliases(normalizedLanguage);
        var tokens = normalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        return aliases.Any(alias => tokens.Any(token => token == alias || token.StartsWith(alias, StringComparison.OrdinalIgnoreCase)));
    }

    private static string[] GetLanguageAliases(string language) =>
        language switch
        {
            "eng" or "en" or "english" => ["eng", "en", "english"],
            "fre" or "fra" or "fr" or "french" => ["fre", "fra", "fr", "french"],
            "ger" or "deu" or "de" or "german" => ["ger", "deu", "de", "german", "deutsch"],
            "jpn" or "ja" or "japanese" => ["jpn", "ja", "japanese"],
            "spa" or "es" or "spanish" => ["spa", "es", "spanish"],
            "ita" or "it" or "italian" => ["ita", "it", "italian"],
            "por" or "pt" or "portuguese" => ["por", "pt", "portuguese"],
            "kor" or "ko" or "korean" => ["kor", "ko", "korean"],
            "chi" or "zho" or "zh" or "chinese" => ["chi", "zho", "zh", "chinese", "mandarin", "cantonese"],
            "rus" or "ru" or "russian" => ["rus", "ru", "russian"],
            "ara" or "ar" or "arabic" => ["ara", "ar", "arabic"],
            "hin" or "hi" or "hindi" => ["hin", "hi", "hindi"],
            "tur" or "tr" or "turkish" => ["tur", "tr", "turkish"],
            "pol" or "pl" or "polish" => ["pol", "pl", "polish"],
            "swe" or "sv" or "swedish" => ["swe", "sv", "swedish"],
            "nor" or "no" or "norwegian" => ["nor", "no", "norwegian", "nob", "nn"],
            "dan" or "da" or "danish" => ["dan", "da", "danish"],
            "fin" or "fi" or "finnish" => ["fin", "fi", "finnish"],
            "gre" or "ell" or "el" or "greek" => ["gre", "ell", "el", "greek"],
            "heb" or "he" or "hebrew" => ["heb", "he", "hebrew"],
            "cze" or "ces" or "cs" or "czech" => ["cze", "ces", "cs", "czech"],
            "hun" or "hu" or "hungarian" => ["hun", "hu", "hungarian"],
            "rum" or "ron" or "ro" or "romanian" => ["rum", "ron", "ro", "romanian"],
            "ukr" or "uk" or "ukrainian" => ["ukr", "uk", "ukrainian"],
            "tha" or "th" or "thai" => ["tha", "th", "thai"],
            "vie" or "vi" or "vietnamese" => ["vie", "vi", "vietnamese"],
            "ind" or "id" or "indonesian" => ["ind", "id", "indonesian"],
            "may" or "msa" or "ms" or "malay" => ["may", "msa", "ms", "malay"],
            "dut" or "nld" or "nl" or "dutch" => ["dut", "nld", "nl", "dutch", "nederlands"],
            _ => [language]
        };

    private static bool IsForcedTrack(string? trackName) =>
        !string.IsNullOrWhiteSpace(trackName)
        && trackName.Contains("forced", StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTrackToken(string? value) =>
        string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : Regex.Replace(value.Trim().ToLowerInvariant(), "[^a-z0-9]+", " ").Trim();

    private static TrackOption[] BuildTrackOptions(IEnumerable<TrackDescription>? tracks, bool includeOffTrack)
    {
        if (tracks is null)
            return includeOffTrack ? [new TrackOption(-1, "Off")] : [];

        var options = tracks
            .Where(t => includeOffTrack || t.Id >= 0)
            .Select(t => new TrackOption(
                t.Id,
                BuildTrackName(t, includeOffTrack),
                GuessTrackLanguage(t.Name),
                TrackNameContains(t.Name, "forced"),
                TrackNameContains(t.Name, "default")))
            .GroupBy(t => t.Id)
            .Select(g => g.First())
            .OrderBy(t => t.Id)
            .ToList();

        if (includeOffTrack && options.All(t => t.Id != -1))
            options.Insert(0, new TrackOption(-1, "Off"));

        return options.ToArray();
    }

    private static string BuildTrackName(TrackDescription track, bool includeOffTrack)
    {
        if (includeOffTrack && track.Id == -1)
            return "Off";

        return string.IsNullOrWhiteSpace(track.Name)
            ? $"Track {track.Id}"
            : track.Name;
    }

    private static string GuessTrackLanguage(string? name)
    {
        var normalized = NormalizeTrackToken(name);
        if (string.IsNullOrWhiteSpace(normalized))
            return string.Empty;

        foreach (var option in LanguageOptions.Skip(1))
        {
            if (TrackNameMatchesLanguage(normalized, option.Code))
                return option.Name;
        }

        return string.Empty;
    }

    private static bool TrackNameContains(string? name, string token) =>
        NormalizeTrackToken(name).Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Any(part => string.Equals(part, token, StringComparison.OrdinalIgnoreCase));

    private static string? FindSubtitlePath(string filePath)
    {
        if (Uri.TryCreate(filePath, UriKind.Absolute, out var mediaUri)
            && (mediaUri.Scheme == Uri.UriSchemeHttp || mediaUri.Scheme == Uri.UriSchemeHttps))
            return null;

        var directory = Path.GetDirectoryName(filePath);
        var fileName = Path.GetFileNameWithoutExtension(filePath);
        if (string.IsNullOrWhiteSpace(directory) || string.IsNullOrWhiteSpace(fileName))
            return null;
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory))
            return null;

        // Prefer exact name match (e.g. Movie.srt), then any file with the same stem (e.g. Movie.en.srt).
        return SubtitleExtensions
            .Select(ext => Path.Combine(directory, fileName + ext))
            .FirstOrDefault(File.Exists)
            ?? SubtitleExtensions
                .Select(ext => Directory.EnumerateFiles(directory, fileName + ".*" + ext)
                    .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault())
                .FirstOrDefault(p => p is not null);
    }

    private MediaCodecInfo? CaptureCodecInfo()
    {
        try
        {
            var media = _mediaPlayer.Media;
            if (media is null)
                return null;

            var tracks = media.Tracks;
            if (tracks is null || tracks.Length == 0)
                return null;

            // Codec fourcc ? human-readable ASCII string (e.g. "h264", "mp4a").
            static string FourCc(uint fourcc) =>
                fourcc == 0 ? "N/A" : new string([
                    (char)(fourcc & 0xFF),
                    (char)((fourcc >> 8) & 0xFF),
                    (char)((fourcc >> 16) & 0xFF),
                    (char)((fourcc >> 24) & 0xFF)
                ]).Trim('\0').Trim();

            // Well-known fourcc ? friendly display name.
            static string FourCcDesc(uint fourcc) => FourCc(fourcc) switch
            {
                "h264" or "H264" or "avc1" => "H.264 / AVC",
                "hev1" or "hvc1" or "hevc" or "H265" => "H.265 / HEVC",
                "av01" or "AV1 " => "AV1",
                "VP80" or "vp08" => "VP8",
                "VP90" or "vp09" => "VP9",
                "XVID" or "xvid" or "divx" or "DIVX" or "DX50" => "MPEG-4 / DivX",
                "mp4v" or "MP4V" => "MPEG-4 Visual",
                "mpg1" or "mpg2" or "mp2v" or "MP2V" => "MPEG-2 Video",
                "WMV3" or "wmv3" => "WMV3 / VC-1",
                "mp4a" => "AAC / MP4A",
                "a52 " or "A52 " or "ac-3" or "ac3 " => "AC-3 / Dolby Digital",
                "eac3" or "EAC3" => "E-AC-3 / Dolby Digital+",
                "dts " or "DTS " or "dtsc" or "dtsh" or "dtse" => "DTS",
                "truehd" => "Dolby TrueHD",
                "flac" or "FLAC" => "FLAC",
                "mp3 " or "MP3 " or "mpga" => "MP3",
                "aac " or "AAC " => "AAC",
                "opus" or "OPUS" => "Opus",
                "vorb" or "VORB" => "Vorbis",
                "pcm " or "PCM " or "araw" => "PCM",
                "subt" or "SUBT" => "Text / SRT",
                "ass " or "ASS " => "ASS / SSA",
                "dvbs" or "dvbt" or "DVBS" => "DVD Subtitle",
                var s => s
            };

            static string ChannelStr(uint ch) => ch switch
            {
                1 => "1.0 (Mono)",
                2 => "2.0 (Stereo)",
                6 => "5.1",
                8 => "7.1",
                _ => $"{ch} ch"
            };

            static string FpsStr(uint num, uint den) =>
                num > 0 && den > 0 ? $"{Math.Round((double)num / den, 3)} fps" : "N/A";

            static string SarStr(uint num, uint den) =>
                num > 0 && den > 0 ? $"{num}:{den}" : "N/A";

            var videoTracks = tracks
                .Where(t => t.TrackType == TrackType.Video)
                .Select(t => new VideoTrackInfo
                {
                    Id              = t.Id,
                    Codec           = FourCc(t.Codec),
                    CodecDescription = FourCcDesc(t.Codec),
                    Width           = (int)t.Data.Video.Width,
                    Height          = (int)t.Data.Video.Height,
                    FrameRate       = FpsStr(t.Data.Video.FrameRateNum, t.Data.Video.FrameRateDen),
                    AspectRatio     = SarStr(t.Data.Video.SarNum, t.Data.Video.SarDen),
                    Orientation     = t.Data.Video.Orientation.ToString(),
                    Language        = t.Language ?? string.Empty,
                    Description     = t.Description ?? string.Empty
                })
                .ToArray();

            var audioTracks = tracks
                .Where(t => t.TrackType == TrackType.Audio)
                .Select(t => new AudioTrackInfo
                {
                    Id              = t.Id,
                    Codec           = FourCc(t.Codec),
                    CodecDescription = FourCcDesc(t.Codec),
                    Channels        = (int)t.Data.Audio.Channels,
                    ChannelLayout   = ChannelStr(t.Data.Audio.Channels),
                    SampleRate      = (int)t.Data.Audio.Rate,
                    Language        = t.Language ?? string.Empty,
                    Description     = t.Description ?? string.Empty
                })
                .ToArray();

            var subtitleTracks = tracks
                .Where(t => t.TrackType == TrackType.Text)
                .Select(t => new SubtitleTrackInfo
                {
                    Id              = t.Id,
                    Codec           = FourCc(t.Codec),
                    CodecDescription = FourCcDesc(t.Codec),
                    Language        = t.Language ?? string.Empty,
                    Description     = t.Description ?? string.Empty,
                    Encoding        = t.Data.Subtitle.Encoding ?? string.Empty
                })
                .ToArray();

            return new MediaCodecInfo
            {
                FilePath        = _currentFilePath ?? string.Empty,
                FileName        = Path.GetFileName(_currentFilePath ?? string.Empty),
                ContainerFormat = Path.GetExtension(_currentFilePath ?? string.Empty).TrimStart('.').ToUpperInvariant(),
                TotalTracks     = tracks.Length,
                CapturedAtUtc   = DateTime.UtcNow.ToString("u"),
                VideoTracks     = videoTracks,
                AudioTracks     = audioTracks,
                SubtitleTracks  = subtitleTracks
            };
        }
        catch (Exception ex)
        {
            Logger.Error("Could not capture codec info", ex);
            return null;
        }
    }

}
