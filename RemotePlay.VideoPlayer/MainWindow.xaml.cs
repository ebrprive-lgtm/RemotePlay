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
using LibVLCSharp.Shared.Structures;
using LibVLCSharp.WPF;
using RemotePlay.Helpers;
using RemotePlay.VideoPlayer.Ipc;

namespace RemotePlay.VideoPlayer;

/// <summary>
/// Fullscreen video player window that runs in isolation from the main RemotePlay app
/// </summary>
public partial class MainWindow : Window
{
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpFrameChanged = 0x0020;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const double KeyboardSeekStepSeconds = 10;
    private const double PlaybackControlsMaxWidth = 1400;
    private static readonly nint HwndTopmost = new(-1);

    private readonly string _instanceId;
    private readonly int? _startupDisplayIndex;
    private IpcServer? _ipcServer;
    private LibVLC? _libVlc;
    private MediaPlayer? _mediaPlayer;
    private VideoView? _videoView;           // created in code to avoid XAML parse-time VLC crash
    private PlayCommand? _pendingPlayCommand;
    private PlayCommand? _activePlayCommand;
    private bool _isPaused;
    private bool _playbackStopRequested;
    private string? _currentFilePath;
    private string _lastPlaybackError = string.Empty;
    private string _lastVlcErrorMessage = string.Empty;
    private string? _previousVideoTitle;
    private string? _nextVideoTitle;
    private double _volume = 1.0;
    private double _lastNonZeroVolume = 1.0;
    private double _brightness = 0.5;
    private double _contrast = 1.0;
    private double _gamma = 1.0;
    private double _saturation = 1.0;
    private double _sharpness;
    private double _zoom = 1.0;
    private string _videoFraming = VideoFramingMapper.Fit;
    private double _videoSourceWidth;
    private double _videoSourceHeight;
    private double _audioBoost = 1.0;
    private double _playbackSpeed = 1.0;
    private bool _subtitlesEnabled = true;
    private int? _lastSubtitleTrackId;
    private int? _lastAudioTrackId;
    private bool _hasSubtitles;
    private bool _isSeeking;
    private double? _pendingSeekSeconds;
    private long _pendingSeekStartedAt;
    private long _pendingSeekExpiresAt;
    private long _pendingSeekFallbackAt;
    private long _pendingSeekConfirmAfter;
    private long _pendingSeekLastConfirmSampleAt;
    private int _pendingSeekConfirmSamples;
    private bool _pendingSeekPositionFallbackAttempted;
    private bool _isTrackClickSeek;
    private bool _isUpdatingVolumeSlider;
    private bool _showRemainingTime = true;
    private bool _fullscreenControlsEnabled = FullscreenControlsSettings.EnabledByDefault;
    private double _fullscreenControlsAutoHideDelaySeconds = FullscreenControlsSettings.DefaultAutoHideDelaySeconds;
    private bool _isFadingOutControls;
    private bool _controlsInitialized;
    private int _controlsVisibilityVersion;
    private bool _hasLastPointerPosition;
    private NativePoint _lastPointerPosition;
    private readonly DispatcherTimer _pointerTrackingTimer;
    private readonly DispatcherTimer _controlsAutoHideTimer;
    private readonly DispatcherTimer _playbackProgressTimer;

    public MainWindow()
    {
        InitializeComponent();
        _controlsInitialized = true;
        PlaybackControlsPopup.PlacementTarget = VideoHost;
        PlaybackControlsPopup.CustomPopupPlacementCallback = PlacePlaybackControlsPopup;
        PlaybackControls.PreviewKeyDown += PlaybackControls_PreviewKeyDown;
        ComponentDispatcher.ThreadPreprocessMessage += ComponentDispatcher_ThreadPreprocessMessage;
        SeekSlider.AddHandler(
            UIElement.PreviewMouseLeftButtonDownEvent,
            new MouseButtonEventHandler(SeekSlider_PreviewMouseLeftButtonDown),
            handledEventsToo: true);
        SeekSlider.AddHandler(
            UIElement.PreviewMouseLeftButtonUpEvent,
            new MouseButtonEventHandler(SeekSlider_PreviewMouseLeftButtonUp),
            handledEventsToo: true);
        UpdateVolumeControls();
        UpdatePlaybackToggleButton();

        _pointerTrackingTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _pointerTrackingTimer.Tick += PointerTrackingTimer_Tick;
        _controlsAutoHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(_fullscreenControlsAutoHideDelaySeconds)
        };
        _controlsAutoHideTimer.Tick += ControlsAutoHideTimer_Tick;
        _playbackProgressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _playbackProgressTimer.Tick += PlaybackProgressTimer_Tick;

        // Get instance ID from command line arguments
        var args = Environment.GetCommandLineArgs();
        _instanceId = args.Length > 1 ? args[1] : Guid.NewGuid().ToString();
        _startupDisplayIndex = args.Length > 2 && int.TryParse(args[2], out var displayIndex)
            ? displayIndex
            : null;
        SourceInitialized += Window_SourceInitialized;

        PlayerDiagnostics.Info($"Main window created for instance {_instanceId}");
        Console.WriteLine($"[VideoPlayer] Starting with instance ID: {_instanceId}");
    }

    private static CustomPopupPlacement[] PlacePlaybackControlsPopup(
        System.Windows.Size popupSize,
        System.Windows.Size targetSize,
        System.Windows.Point offset)
    {
        var x = Math.Max(0, (targetSize.Width - popupSize.Width) / 2);
        var y = Math.Max(0, targetSize.Height - popupSize.Height - 64);
        return new[]
        {
            new CustomPopupPlacement(new System.Windows.Point(x, y), PopupPrimaryAxis.None)
        };
    }

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        if (_startupDisplayIndex is not { } displayIndex)
        {
            Console.WriteLine("[VideoPlayer] [1/7] No display arg — using default position");
            return;
        }

        Console.WriteLine($"[VideoPlayer] [1/7] Positioning on display {displayIndex} before first presentation");
        PositionOnDisplay(displayIndex);
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        try
        {
            if (GetCursorPos(out var initialPointerPosition))
            {
                _lastPointerPosition = initialPointerPosition;
                _hasLastPointerPosition = true;
            }
            _pointerTrackingTimer.Start();

            PlayerDiagnostics.Info("Window loaded; starting IPC server and LibVLC initialization");
            Console.WriteLine($"[VideoPlayer] [2/7] Window_Loaded — instance: {_instanceId}");

            // Start the IPC server FIRST so the main app can connect while LibVLC loads.
            Console.WriteLine("[VideoPlayer] [3/7] Starting IPC server...");
            _ipcServer = new IpcServer(_instanceId, HandleIpcMessageAsync);
            _ipcServer.Start();
            PlayerDiagnostics.Info($"IPC server started: {_ipcServer.PipeName}");
            Console.WriteLine($"[VideoPlayer] [3/7] IPC server listening on pipe: {_ipcServer.PipeName}");

            // Initialize LibVLC off the UI thread — loading native VLC DLLs can take
            // several seconds and would freeze the window if done synchronously.
            Console.WriteLine("[VideoPlayer] [4/7] Starting LibVLC init on background thread...");
            var (libVlc, mediaPlayer) = await Task.Run(() =>
            {
                Console.WriteLine("[VideoPlayer] [4a] Core.Initialize()...");
                Core.Initialize();
                Console.WriteLine("[VideoPlayer] [4b] new LibVLC()...");
                var vlc = new LibVLC();
                vlc.Log += OnLibVlcLog;
                PlayerDiagnostics.Info($"LibVLC created. Version: {vlc.Version}");
                Console.WriteLine($"[VideoPlayer] [4c] LibVLC created — version: {vlc.Version}");
                var mp = new MediaPlayer(vlc);
                Console.WriteLine("[VideoPlayer] [4d] MediaPlayer created — background init complete");
                return (vlc, mp);
            });

            Console.WriteLine("[VideoPlayer] [5/7] Back on UI thread — creating VideoView...");
            _libVlc      = libVlc;
            _mediaPlayer = mediaPlayer;

            // Add to visual tree first, then assign MediaPlayer so the HWND exists when VLC attaches.
            _videoView = new VideoView
            {
                Background = System.Windows.Media.Brushes.Black,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                VerticalAlignment = System.Windows.VerticalAlignment.Stretch
            };
            Console.WriteLine("[VideoPlayer] [5/7] Adding VideoView to visual tree...");
            VideoHost.Children.Add(_videoView);
            _videoView.SizeChanged += (_, _) => ApplyVideoZoom();
            Console.WriteLine("[VideoPlayer] [5/7] Assigning MediaPlayer to VideoView...");
            _videoView.MediaPlayer = _mediaPlayer;
            PlayerDiagnostics.Info($"VideoView ready. IsLoaded={_videoView.IsLoaded}");
            Console.WriteLine("[VideoPlayer] [5/7] VideoView ready");

            // Hook up VLC events
            Console.WriteLine("[VideoPlayer] [6/7] Hooking VLC events...");
            _mediaPlayer.Playing          += OnMediaPlaying;
            _mediaPlayer.EndReached       += OnMediaEnded;
            _mediaPlayer.EncounteredError += OnMediaFailed;
            _mediaPlayer.LengthChanged    += OnMediaLengthChanged;
            _mediaPlayer.TimeChanged      += OnMediaTimeChanged;
            _mediaPlayer.ESAdded          += OnESAdded;
            _mediaPlayer.Opening          += (_, _) => PlayerDiagnostics.Info("LibVLC event: Opening");
            _mediaPlayer.Buffering        += (_, e) => Console.WriteLine($"[VideoPlayer] VLC state: Buffering {e.Cache:0}%");
            _mediaPlayer.Stopped          += (_, _) => PlayerDiagnostics.Info("LibVLC event: Stopped");
            _mediaPlayer.Paused           += OnMediaPaused;

            PlayerDiagnostics.Info($"Player initialization complete. Pending playback={_pendingPlayCommand is not null}");
            Console.WriteLine($"[VideoPlayer] [7/7] Fully initialized and ready (pendingPlay={_pendingPlayCommand?.FilePath ?? "none"})");

            // If a PlayCommand arrived before LibVLC was ready, execute it now.
            // Use DispatcherPriority.Loaded (6) so the call is deferred until AFTER the
            // Render pass (priority 7) has created the VideoView's native HWND.
            // Calling ExecutePlay synchronously here (or at Normal priority) would race the
            // layout pass and leave VLC with no rendering surface, causing a black screen.
            if (_pendingPlayCommand is not null)
            {
                var pending = _pendingPlayCommand;
                _pendingPlayCommand = null;
                Console.WriteLine($"[VideoPlayer] Scheduling buffered PlayCommand (after HWND ready): {pending.FilePath}");
                QueuePlayCommand(pending);
            }
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Player initialization failed", ex);
            Console.WriteLine($"[VideoPlayer] INIT FAILED: {ex.GetType().Name}: {ex.Message}");
            Console.WriteLine($"[VideoPlayer] Stack trace: {ex.StackTrace}");
            if (ex.InnerException is not null)
                Console.WriteLine($"[VideoPlayer] Inner: {ex.InnerException.GetType().Name}: {ex.InnerException.Message}");
            System.Windows.Application.Current.Shutdown(1);
        }
    }

    private void PositionOnDisplay(int displayIndex)
    {
        try
        {
            var screens = Screen.AllScreens;
            if (screens.Length == 0)
                throw new InvalidOperationException("No display detected.");

            var targetIndex = displayIndex;
            if (targetIndex < 0 || targetIndex >= screens.Length)
            {
                var primaryDeviceName = Screen.PrimaryScreen?.DeviceName;
                targetIndex = Array.FindIndex(screens, screen =>
                    string.Equals(screen.DeviceName, primaryDeviceName, StringComparison.OrdinalIgnoreCase));
                if (targetIndex < 0)
                    targetIndex = 0;
                PlayerDiagnostics.Info($"Requested display {displayIndex} is unavailable; using display {targetIndex}");
            }

            var bounds = screens[targetIndex].Bounds;
            WindowStartupLocation = WindowStartupLocation.Manual;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            Topmost = true;
            WindowState = WindowState.Normal;

            if (!SetWindowPos(
                    new WindowInteropHelper(this).Handle,
                    HwndTopmost,
                    bounds.Left,
                    bounds.Top,
                    bounds.Width,
                    bounds.Height,
                    SwpNoActivate | SwpFrameChanged))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            PlayerDiagnostics.Info($"Positioned fullscreen on display {targetIndex}: {bounds}");
            Console.WriteLine($"[VideoPlayer] Positioned on display {targetIndex}: {bounds}");
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Failed to position fullscreen player window", ex);
            Console.WriteLine($"[VideoPlayer] Failed to position on display: {ex.Message}");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out NativeRect rect);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        nint hWnd,
        nint hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    private void StopPlayback()
    {
        System.Threading.Volatile.Write(ref _playbackStopRequested, true);
        System.Threading.Volatile.Write(ref _lastPlaybackError, string.Empty);
        System.Threading.Volatile.Write(ref _lastVlcErrorMessage, string.Empty);
        _mediaPlayer?.Stop();
        _currentFilePath = null;
        _activePlayCommand = null;
        _pendingPlayCommand = null;
        _isPaused = false;
        UpdateAdjacentVideoButtons(null, null);
        _hasSubtitles = false;
        _isSeeking = false;
        _pendingSeekSeconds = null;
        _pendingSeekStartedAt = 0;
        _pendingSeekPositionFallbackAttempted = false;
        _pendingSeekConfirmSamples = 0;
        _pendingSeekLastConfirmSampleAt = 0;
        _playbackProgressTimer.Stop();
        HidePlaybackControls(animate: false);
        SetPlayerCursorVisible(true);
        UpdatePlaybackControlsProgress();
    }

    private void RestoreWindowForPlayback()
    {
        if (WindowState != WindowState.Minimized)
            return;

        PlayerDiagnostics.Info("Restoring minimized player window for playback");
        WindowState = WindowState.Maximized;
        Activate();
    }

    private void QueuePlayCommand(PlayCommand cmd)
    {
        Dispatcher.BeginInvoke(() =>
        {
            RestoreWindowForPlayback();
            PositionOnDisplay(cmd.TargetDisplayIndex);
            UpdateLayout();
            VideoHost.UpdateLayout();
            _videoView?.UpdateLayout();
            UpdateVolumeControls();
            UpdatePlaybackToggleButton();
            ExecutePlay(cmd);
        }, DispatcherPriority.ApplicationIdle);
    }

    private async Task<StatusResponse> BuildStatusResponseAsync(StatusRequestCommand request)
    {
        return await Dispatcher.InvokeAsync(() =>
        {
            var player = _mediaPlayer;
            var hasActiveMedia = player is not null
                && player.Media is not null
                && player.State is not VLCState.Stopped
                                    and not VLCState.NothingSpecial
                                    and not VLCState.Ended
                                    and not VLCState.Error;
            var audioTracks = hasActiveMedia
                ? BuildStatusTrackOptions(player!.AudioTrackDescription, includeOffTrack: false)
                : [];
            var subtitleTracks = hasActiveMedia
                ? BuildStatusTrackOptions(player!.SpuDescription, includeOffTrack: true)
                : [];
            var currentAudioTrack = hasActiveMedia ? player!.AudioTrack : _lastAudioTrackId;
            var currentSubtitleTrack = hasActiveMedia ? player!.Spu : _lastSubtitleTrackId;
            if (currentAudioTrack is >= 0)
                _lastAudioTrackId = currentAudioTrack;
            if (currentSubtitleTrack is >= 0)
                _lastSubtitleTrackId = currentSubtitleTrack;

            return new StatusResponse
            {
                MessageType = nameof(StatusResponse),
                RequestId = request.MessageId,
                IsPlaying = player?.IsPlaying ?? false,
                IsPaused = _isPaused,
                IsLiveTv = _activePlayCommand?.IsLiveTv == true,
                PositionSeconds = GetPositionSeconds(),
                DurationSeconds = GetDurationSeconds(),
                CurrentFilePath = _currentFilePath,
                HasSubtitles = _hasSubtitles || subtitleTracks.Any(track => track.Id >= 0),
                CurrentAudioTrack = currentAudioTrack,
                CurrentSubtitleTrack = currentSubtitleTrack,
                AudioTracks = audioTracks,
                SubtitleTracks = subtitleTracks,
                PlayerState = player?.State.ToString() ?? "Unknown",
                LastError = System.Threading.Volatile.Read(ref _lastPlaybackError)
            };
        }, DispatcherPriority.Send).Task.ConfigureAwait(false);
    }

    private static PlayerTrackOption[] BuildStatusTrackOptions(
        System.Collections.Generic.IEnumerable<TrackDescription>? tracks,
        bool includeOffTrack)
    {
        if (tracks is null)
            return includeOffTrack ? [new PlayerTrackOption(-1, "Off")] : [];

        var options = tracks
            .Where(track => includeOffTrack || track.Id >= 0)
            .Select(track => new PlayerTrackOption(
                track.Id,
                includeOffTrack && track.Id == -1
                    ? "Off"
                    : string.IsNullOrWhiteSpace(track.Name) ? $"Track {track.Id}" : track.Name))
            .GroupBy(track => track.Id)
            .Select(group => group.First())
            .OrderBy(track => track.Id)
            .ToList();

        if (includeOffTrack && options.All(track => track.Id != -1))
            options.Insert(0, new PlayerTrackOption(-1, "Off"));

        return options.ToArray();
    }

    private async Task<AcknowledgmentResponse> ApplySubtitleTrackCommandAsync(SetSubtitleTrackCommand command)
    {
        try
        {
            await Dispatcher.InvokeAsync(() =>
            {
                var player = _mediaPlayer;
                if (player?.Media is null)
                    throw new InvalidOperationException("Cannot select a subtitle track when no media is loaded.");
                if (command.TrackId < -1)
                    throw new ArgumentOutOfRangeException(nameof(command.TrackId), command.TrackId, "Invalid subtitle track ID.");

                var tracks = player.SpuDescription;
                if (command.TrackId >= 0 && (tracks is null || !tracks.Any(track => track.Id == command.TrackId)))
                    throw new ArgumentOutOfRangeException(nameof(command.TrackId), command.TrackId, "The subtitle track is not available.");
                if (!player.SetSpu(command.TrackId))
                    throw new InvalidOperationException($"LibVLC rejected subtitle track {command.TrackId}.");

                _lastSubtitleTrackId = command.TrackId;
                _subtitlesEnabled = command.TrackId != -1;
            }, DispatcherPriority.Send).Task.ConfigureAwait(false);

            return new AcknowledgmentResponse
            {
                MessageType = nameof(AcknowledgmentResponse),
                RequestId = command.MessageId,
                Success = true
            };
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Failed to apply subtitle track", ex);
            return new AcknowledgmentResponse
            {
                MessageType = nameof(AcknowledgmentResponse),
                RequestId = command.MessageId,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    private async Task<IpcMessage?> HandleIpcMessageAsync(IpcMessage message)
    {
        try
        {
            PlayerDiagnostics.Info($"IPC received {message.MessageType} ({message.MessageId})");
            Console.WriteLine($"[VideoPlayer] Received: {message.MessageType}");

            if (message is PingCommand ping)
            {
                await Dispatcher.InvokeAsync(static () => { }, DispatcherPriority.Send).Task.ConfigureAwait(false);
                return new PongResponse
                {
                    MessageType = nameof(PongResponse),
                    RequestId = ping.MessageId
                };
            }

            // Status reads the current playback fields; playback commands dispatch work to the
            // UI thread via BeginInvoke and return an ACK immediately so the pipe loop stays unblocked.
            IpcMessage response = message switch
            {
                StatusRequestCommand status => await BuildStatusResponseAsync(status),

                PlayCommand play => DispatchPlay(play),
                BringToFrontCommand bring => DispatchAction(() =>
                {
                    RestoreWindowForPlayback();
                    PositionOnDisplay(bring.TargetDisplayIndex);
                    Activate();
                }, message.MessageId),
                PauseCommand => DispatchAction(() => SetPlaybackPaused(true), message.MessageId),
                ResumeCommand => DispatchAction(() => SetPlaybackPaused(false), message.MessageId),
                StopCommand => DispatchAction(StopPlayback, message.MessageId),
                SeekCommand seek => DispatchAction(() => ApplySeek(seek), message.MessageId),
                SetVolumeCommand vol => DispatchAction(() => SetPlaybackVolume(vol.Volume), message.MessageId),
                SetFullscreenControlsSettingsCommand controls => DispatchFullscreenControlsSettings(controls),
                SetAdjacentVideoTitlesCommand titles => DispatchAdjacentVideoTitles(titles),
                SetBrightnessCommand bright => DispatchAction(() => { _brightness = bright.Brightness; ApplyVideoAdjustments(); }, message.MessageId),
                SetContrastCommand contrast => DispatchAction(() => { _contrast = contrast.Contrast; ApplyVideoAdjustments(); }, message.MessageId),
                SetGammaCommand gamma => DispatchAction(() => { _gamma = gamma.Gamma; ApplyVideoAdjustments(); }, message.MessageId),
                SetSaturationCommand sat => DispatchAction(() => { _saturation = sat.Saturation; ApplyVideoAdjustments(); }, message.MessageId),
                SetSharpnessCommand sharp => DispatchAction(() =>
                {
                    _sharpness = sharp.Sharpness;
                    ReloadCurrentMediaForSharpness();
                }, message.MessageId),
                SetZoomCommand zoom => DispatchAction(() => { _zoom = zoom.Zoom; ApplyVideoZoom(); }, message.MessageId),
                SetVideoFramingCommand framing => DispatchAction(() =>
                {
                    if (VideoFramingMapper.TryNormalize(framing.VideoFraming, out var normalizedFraming))
                    {
                        _videoFraming = normalizedFraming;
                        ApplyVideoZoom();
                    }
                }, message.MessageId),
                SetAudioBoostCommand boost => DispatchAction(() => { _audioBoost = boost.AudioBoost; ApplyAudioLevel(); }, message.MessageId),
                SetPlaybackSpeedCommand speed => DispatchAction(() => { _playbackSpeed = speed.PlaybackSpeed; _mediaPlayer?.SetRate((float)_playbackSpeed); }, message.MessageId),
                SetSubtitlesEnabledCommand subs => DispatchAction(() => { _subtitlesEnabled = subs.Enabled; _mediaPlayer?.SetSpu(subs.Enabled ? 0 : -1); }, message.MessageId),
                SetAudioTrackCommand audio => DispatchAction(() => { _lastAudioTrackId = audio.TrackId; _mediaPlayer?.SetAudioTrack(audio.TrackId); }, message.MessageId),
                SetSubtitleTrackCommand subtitle => await ApplySubtitleTrackCommandAsync(subtitle),
                ShutdownCommand => DispatchAction(() => System.Windows.Application.Current.Shutdown(), message.MessageId),

                _ => new AcknowledgmentResponse
                {
                    MessageType = nameof(AcknowledgmentResponse),
                    RequestId = message.MessageId,
                    Success = false,
                    ErrorMessage = $"Unknown command: {message.MessageType}"
                }
            };

            return response;
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error($"IPC command {message.MessageType} failed", ex);
            Console.WriteLine($"[VideoPlayer] Command error: {ex}");
            return new AcknowledgmentResponse
            {
                MessageType = nameof(AcknowledgmentResponse),
                RequestId = message.MessageId,
                Success = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Queues an action on the UI thread (fire-and-forget) and returns an ACK immediately.
    /// This keeps the IPC pipe loop responsive and prevents Dispatcher deadlocks.
    /// </summary>
    private AcknowledgmentResponse DispatchAction(Action action, Guid requestId = default)
    {
        Dispatcher.BeginInvoke(action);
        return new AcknowledgmentResponse
        {
            MessageType = nameof(AcknowledgmentResponse),
            RequestId = requestId,
            Success = true
        };
    }

    private AcknowledgmentResponse DispatchFullscreenControlsSettings(SetFullscreenControlsSettingsCommand command)
    {
        if (!FullscreenControlsSettings.IsValidAutoHideDelaySeconds(command.AutoHideDelaySeconds))
        {
            var errorMessage =
                $"Fullscreen controls auto-hide delay must be between {FullscreenControlsSettings.MinimumAutoHideDelaySeconds} and {FullscreenControlsSettings.MaximumAutoHideDelaySeconds} seconds.";
            PlayerDiagnostics.Error(
                "Rejected fullscreen controls settings",
                new ArgumentOutOfRangeException(nameof(command.AutoHideDelaySeconds), command.AutoHideDelaySeconds, errorMessage));
            return new AcknowledgmentResponse
            {
                MessageType = nameof(AcknowledgmentResponse),
                RequestId = command.MessageId,
                Success = false,
                ErrorMessage = errorMessage
            };
        }

        return DispatchAction(
            () => ApplyFullscreenControlsSettings(command.Enabled, command.AutoHideDelaySeconds),
            command.MessageId);
    }

    private AcknowledgmentResponse DispatchAdjacentVideoTitles(SetAdjacentVideoTitlesCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.FilePath))
        {
            const string errorMessage = "Adjacent video titles require the current file path.";
            PlayerDiagnostics.Error(errorMessage, new ArgumentException(errorMessage, nameof(command.FilePath)));
            return new AcknowledgmentResponse
            {
                MessageType = nameof(AcknowledgmentResponse),
                RequestId = command.MessageId,
                Success = false,
                ErrorMessage = errorMessage
            };
        }

        return DispatchAction(() =>
        {
            if (!string.Equals(_currentFilePath, command.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                PlayerDiagnostics.Info($"Ignored stale adjacent video titles for {command.FilePath}");
                return;
            }

            UpdateAdjacentVideoButtons(command.PreviousTitle, command.NextTitle);
        }, command.MessageId);
    }

    private void ApplyFullscreenControlsSettings(bool enabled, double autoHideDelaySeconds)
    {
        _fullscreenControlsEnabled = enabled;
        _fullscreenControlsAutoHideDelaySeconds = autoHideDelaySeconds;
        _controlsAutoHideTimer.Interval = TimeSpan.FromSeconds(autoHideDelaySeconds);
        PlayerDiagnostics.Info(
            $"Fullscreen controls settings updated: enabled={enabled}; autoHide={autoHideDelaySeconds:0.##}s");

        if (_mediaPlayer is not null && !string.IsNullOrWhiteSpace(_currentFilePath))
            ShowPlaybackControls();
        else if (!enabled)
            HidePlaybackControls(animate: false);
    }

    private AcknowledgmentResponse DispatchPlay(PlayCommand cmd)
    {
        PlayerDiagnostics.Info($"Play requested: {cmd.FilePath}; fileExists={File.Exists(cmd.FilePath)}; mediaPlayerReady={_mediaPlayer is not null}");
        Console.WriteLine($"[VideoPlayer] DispatchPlay: {Path.GetFileName(cmd.FilePath)}; mediaPlayerReady={_mediaPlayer is not null}");

        // Store state fields immediately (thread-safe value types / strings)
        System.Threading.Volatile.Write(ref _playbackStopRequested, false);
        _currentFilePath = cmd.FilePath;
        _activePlayCommand = cmd;
        System.Threading.Volatile.Write(ref _lastPlaybackError, string.Empty);
        System.Threading.Volatile.Write(ref _lastVlcErrorMessage, string.Empty);
        Dispatcher.BeginInvoke(
            () => UpdateAdjacentVideoButtons(null, null),
            DispatcherPriority.Send);
        _volume = cmd.Volume;
        if (_volume > 0)
            _lastNonZeroVolume = _volume;
        _brightness = cmd.Brightness;
        _contrast = cmd.Contrast;
        _gamma = cmd.Gamma;
        _saturation = cmd.Saturation;
        _sharpness = cmd.Sharpness;
        _zoom = cmd.Zoom;
        _videoFraming = VideoFramingMapper.TryNormalize(cmd.VideoFraming, out var normalizedFraming)
            ? normalizedFraming
            : VideoFramingMapper.Fit;
        _videoSourceWidth = 0;
        _videoSourceHeight = 0;
        _audioBoost = cmd.AudioBoost;
        _playbackSpeed = cmd.PlaybackSpeed;
        _subtitlesEnabled = cmd.SubtitlesEnabled;
        _lastAudioTrackId = cmd.PreferredAudioTrack;
        _lastSubtitleTrackId = cmd.PreferredSubtitleTrack;
        _isPaused = false;
        _pendingSeekSeconds = null;
        _pendingSeekStartedAt = 0;
        _pendingSeekPositionFallbackAttempted = false;
        _pendingSeekConfirmSamples = 0;
        _pendingSeekLastConfirmSampleAt = 0;

        // All LibVLC operations must run on the UI thread.
        // BeginInvoke = fire-and-forget; ACK is returned to the main app immediately.
        // If LibVLC isn't ready yet (still initializing), buffer the command — it will
        // be executed by Window_Loaded once initialization completes.
        if (_mediaPlayer is null)
        {
            PlayerDiagnostics.Info("Play request buffered while LibVLC initializes");
            Console.WriteLine("[VideoPlayer] LibVLC not ready yet — buffering PlayCommand");
            _pendingPlayCommand = cmd;
        }
        else
        {
            PlayerDiagnostics.Info("Play request queued to the UI dispatcher");
            // Defer to DispatcherPriority.Loaded (6) so the call runs AFTER the Render pass
            // (priority 7) has created the VideoView HWND. Normal priority (9) would race it.
            Console.WriteLine($"[VideoPlayer] Dispatching ExecutePlay (HWND-safe): {Path.GetFileName(cmd.FilePath)}");
            QueuePlayCommand(cmd);
        }

        return new AcknowledgmentResponse
        {
            MessageType = nameof(AcknowledgmentResponse),
            RequestId = cmd.MessageId,
            Success = true
        };
    }

    private void ReloadCurrentMediaForSharpness()
    {
        if (_activePlayCommand is not { } command)
            return;

        var restartCommand = command with
        {
            Sharpness = _sharpness,
            StartPositionSeconds = GetPositionSeconds()
        };

        _activePlayCommand = restartCommand;
        ExecutePlay(restartCommand);
    }

    private void ExecutePlay(PlayCommand cmd)
    {
        if (System.Threading.Volatile.Read(ref _playbackStopRequested))
        {
            PlayerDiagnostics.Info("Ignoring queued playback after an explicit stop");
            return;
        }

        try
        {
            PlayerDiagnostics.Info($"Executing play: {cmd.FilePath}; fileExists={File.Exists(cmd.FilePath)}; videoViewLoaded={_videoView?.IsLoaded}");
            Console.WriteLine($"[VideoPlayer] ExecutePlay: {Path.GetFileName(cmd.FilePath)} pos={cmd.StartPositionSeconds:0.#}s");
            Console.WriteLine($"[VideoPlayer] VideoView HWND ready: {_videoView?.IsLoaded}");

            System.Threading.Volatile.Write(ref _lastPlaybackError, string.Empty);
            System.Threading.Volatile.Write(ref _lastVlcErrorMessage, string.Empty);
            var mediaPlayer = _mediaPlayer ?? throw new InvalidOperationException("LibVLC MediaPlayer is not initialized.");
            var libVlc = _libVlc ?? throw new InvalidOperationException("LibVLC is not initialized.");
            PlayerDiagnostics.Info("Stopping previous media before playback");
            mediaPlayer.Stop();
            PlayerDiagnostics.Info("Previous media stopped");

            using var media = new Media(libVlc, new Uri(cmd.FilePath, UriKind.Absolute));
            media.AddOption(":avcodec-hw=none");

            var sharpness = VideoSharpnessMapper.Map(_sharpness);
            if (sharpness.Enabled)
            {
                media.AddOption($":video-filter={VideoSharpnessMapper.FilterChain}");
                media.AddOption($":sharpen-sigma={sharpness.Sigma.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
            }

            if (cmd.ForceSwAudio)
            {
                media.AddOption(":audio-resampler=soxr");
                media.AddOption(":no-spdif");
            }

            if (!string.IsNullOrEmpty(cmd.SubtitleFilePath) && File.Exists(cmd.SubtitleFilePath))
            {
                media.AddOption($":sub-file={cmd.SubtitleFilePath}");
                media.AddOption(_subtitlesEnabled ? ":sub-track=0" : ":sub-track=-1");
                _hasSubtitles = true;
            }
            else
            {
                _hasSubtitles = TryAttachSubtitle(media, cmd.FilePath);
            }

            // Set scale before VLC renders its first frame to avoid a native-size top-left flash.
            ApplyVideoZoom();
            PlayerDiagnostics.Info("Calling LibVLC Play");
            if (!mediaPlayer.Play(media))
                throw new InvalidOperationException("LibVLC rejected the media for playback.");
            _playbackProgressTimer.Start();
            _controlsAutoHideTimer.Stop();
            _controlsAutoHideTimer.Start();
            PlayerDiagnostics.Info("LibVLC Play call completed; awaiting playback events");
            _mediaPlayer?.SetRate((float)_playbackSpeed);
            ApplyAudioLevel();
            ApplyVideoAdjustments();

            if (cmd.StartPositionSeconds > 0)
                _ = RestorePlaybackPositionAsync(cmd);

            Console.WriteLine($"[VideoPlayer] Playing: {Path.GetFileName(cmd.FilePath)}");
        }
        catch (Exception ex)
        {
            var detail = $"Playback start failed ({ex.GetType().Name}): {ex.Message}";
            System.Threading.Volatile.Write(ref _lastPlaybackError, detail);
            PlayerDiagnostics.Error($"Play execution failed for {cmd.FilePath}", ex);
            Console.WriteLine($"[VideoPlayer] ExecutePlay error: {detail}");
        }
    }

    private async Task RestorePlaybackPositionAsync(PlayCommand command)
    {
        const int pollingIntervalMilliseconds = 200;
        const int timeoutMilliseconds = 30_000;
        var deadline = Environment.TickCount64 + timeoutMilliseconds;

        try
        {
            while (Environment.TickCount64 < deadline)
            {
                await Task.Delay(pollingIntervalMilliseconds);

                if (!ReferenceEquals(_activePlayCommand, command)
                    || System.Threading.Volatile.Read(ref _playbackStopRequested)
                    || _mediaPlayer is null)
                {
                    return;
                }

                if (_mediaPlayer.State != VLCState.Playing
                    || !_mediaPlayer.IsSeekable
                    || GetDurationSeconds() <= 0)
                {
                    continue;
                }

                CommitSeek(command.StartPositionSeconds, "playback position restore");
                return;
            }

            if (ReferenceEquals(_activePlayCommand, command)
                && !System.Threading.Volatile.Read(ref _playbackStopRequested))
            {
                PlayerDiagnostics.Error(
                    $"Could not restore playback position {command.StartPositionSeconds:0.##}s after media opened");
            }
        }
        catch (Exception ex)
        {
            PlayerDiagnostics.Error("Playback position restore failed", ex);
        }
    }

    private void ApplySeek(SeekCommand cmd)
    {
        SeekToSeconds(cmd.PositionSeconds);
    }

    private void SeekToSeconds(double positionSeconds)
    {
        var duration = GetDurationSeconds();
        if (_mediaPlayer is not null && duration > 0 && double.IsFinite(positionSeconds))
        {
            var targetMilliseconds = (long)(Math.Clamp(positionSeconds, 0, duration) * 1000);
            PlayerDiagnostics.Info($"Seek request: target={targetMilliseconds}ms, current={_mediaPlayer.Time}ms, duration={_mediaPlayer.Length}ms, seekable={_mediaPlayer.IsSeekable}");
            try
            {
                _mediaPlayer.Time = targetMilliseconds;
            }
            catch (Exception ex)
            {
                PlayerDiagnostics.Error("Timestamp seek failed", ex);
            }
        }
    }

    private bool TryAttachSubtitle(Media media, string videoPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(videoPath);
            if (string.IsNullOrEmpty(dir))
                return false;

            var nameWithoutExt = Path.GetFileNameWithoutExtension(videoPath);
            var subtitleExtensions = new[] { ".srt", ".ass", ".ssa", ".vtt", ".sub" };

            foreach (var ext in subtitleExtensions)
            {
                var subtitlePath = Path.Combine(dir, nameWithoutExt + ext);
                if (File.Exists(subtitlePath))
                {
                    media.AddOption($":sub-file={subtitlePath}");
                    media.AddOption(_subtitlesEnabled ? ":sub-track=0" : ":sub-track=-1");
                    Console.WriteLine($"[VideoPlayer] Attached subtitle: {Path.GetFileName(subtitlePath)}");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VideoPlayer] Subtitle attach error: {ex.Message}");
        }

        return false;
    }

    private void ApplyAudioLevel()
    {
        if (_mediaPlayer is null)
            return;

        var finalVolume = Math.Clamp(_volume * _audioBoost, 0, 2);
        _mediaPlayer.Volume = (int)(finalVolume * 100);
    }

    private void ApplyVideoAdjustments()
    {
        if (_mediaPlayer is null)
            return;

        var adjustments = VideoAdjustmentMapper.Map(_brightness, _saturation, _contrast, _gamma);
        var requiresAdjustment = VideoAdjustmentMapper.RequiresAdjustment(adjustments);
        _mediaPlayer.SetAdjustInt(VideoAdjustOption.Enable, requiresAdjustment ? 1 : 0);
        if (!requiresAdjustment)
            return;

        _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Brightness, adjustments.Brightness);
        _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Contrast, adjustments.Contrast);
        _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Gamma, adjustments.Gamma);
        _mediaPlayer.SetAdjustFloat(VideoAdjustOption.Saturation, adjustments.Saturation);
    }

    private void ApplyVideoZoom()
    {
        if (_mediaPlayer is null)
            return;

        if (_videoFraming == VideoFramingMapper.Fit && Math.Abs(_zoom - 1) < 0.0001)
        {
            _mediaPlayer.Scale = 0;
            return;
        }

        var viewportWidth = _videoView?.ActualWidth ?? 0;
        var viewportHeight = _videoView?.ActualHeight ?? 0;
        if (_videoSourceWidth <= 0 || _videoSourceHeight <= 0 || viewportWidth <= 0 || viewportHeight <= 0)
        {
            _mediaPlayer.Scale = (float)_zoom;
            return;
        }

        var fitScale = Math.Min(viewportWidth / _videoSourceWidth, viewportHeight / _videoSourceHeight);
        var framingScale = VideoFramingMapper.GetScale(
            _videoFraming,
            _videoSourceWidth,
            _videoSourceHeight,
            viewportWidth,
            viewportHeight);
        _mediaPlayer.Scale = (float)(fitScale * framingScale * _zoom);
    }

    private void UpdateVideoSourceDimensions()
    {
        try
        {
            var videoTrack = _mediaPlayer?.Media?.Tracks.FirstOrDefault(track => track.TrackType == TrackType.Video);
            _videoSourceWidth = videoTrack?.Data.Video.Width ?? 0;
            _videoSourceHeight = videoTrack?.Data.Video.Height ?? 0;
        }
        catch (Exception ex)
        {
            _videoSourceWidth = 0;
            _videoSourceHeight = 0;
            PlayerDiagnostics.Error("Could not read video dimensions for framing", ex);
        }
    }

    private double GetPositionSeconds()
    {
        if (_mediaPlayer is null)
            return 0;

        var time = _mediaPlayer.Time;
        return time >= 0 ? time / 1000.0 : 0;
    }

    private double GetDurationSeconds()
    {
        if (_mediaPlayer is null)
            return 0;

        var length = _mediaPlayer.Length;
        return length >= 0 ? length / 1000.0 : 0;
    }

    // ═══════════════════════════════════════════════════════════════════════════
    // LibVLC Event Handlers
    // ═══════════════════════════════════════════════════════════════════════════

    private void OnLibVlcLog(object? sender, LogEventArgs e)
    {
        if (e.Level != LogLevel.Error) return;

        var message = e.Message?.Trim();
        if (string.IsNullOrWhiteSpace(message)) return;

        var module = string.IsNullOrWhiteSpace(e.Module) ? "unknown" : e.Module.Trim();
        var detail = $"LibVLC [{module}]: {message}";
        if (!System.Threading.Volatile.Read(ref _playbackStopRequested))
            System.Threading.Volatile.Write(ref _lastVlcErrorMessage, detail);
        PlayerDiagnostics.Error(detail);
        Console.WriteLine($"[VideoPlayer] {detail}");
    }

    private void OnMediaPlaying(object? sender, EventArgs e)
    {
        if (System.Threading.Volatile.Read(ref _playbackStopRequested))
        {
            PlayerDiagnostics.Info("Ignoring late Playing event after an explicit stop");
            return;
        }

        System.Threading.Volatile.Write(ref _lastPlaybackError, string.Empty);
        System.Threading.Volatile.Write(ref _lastVlcErrorMessage, string.Empty);
        PlayerDiagnostics.Info("LibVLC event: Playing");
        Console.WriteLine("[VideoPlayer] Media playing");
        Dispatcher.BeginInvoke(() =>
        {
            _isPaused = false;
            UpdatePlaybackToggleButton();
            if (_activePlayCommand is { } command)
                PositionOnDisplay(command.TargetDisplayIndex);
            UpdateVideoSourceDimensions();
            ApplyVideoAdjustments();
            ApplyVideoZoom();
            UpdatePlaybackControlsProgress();
        }, System.Windows.Threading.DispatcherPriority.Render);
    }

    private void OnMediaEnded(object? sender, EventArgs e)
    {
        PlayerDiagnostics.Info("LibVLC event: EndReached");
        Console.WriteLine("[VideoPlayer] Media ended");
        Dispatcher.BeginInvoke(() =>
        {
            _isPaused = true;
            _playbackProgressTimer.Stop();
            UpdatePlaybackToggleButton();
            HidePlaybackControls();
            SetPlayerCursorVisible(true);
        });
    }

    private void OnMediaFailed(object? sender, EventArgs e)
    {
        if (System.Threading.Volatile.Read(ref _playbackStopRequested))
        {
            PlayerDiagnostics.Info("Ignoring playback error reported after an explicit stop");
            return;
        }

        var detail = System.Threading.Volatile.Read(ref _lastVlcErrorMessage);
        if (string.IsNullOrWhiteSpace(detail))
            detail = $"LibVLC reported EncounteredError (state={_mediaPlayer?.State}); no native error detail was emitted.";

        System.Threading.Volatile.Write(ref _lastPlaybackError, detail);
        PlayerDiagnostics.Error($"Media playback failed: {detail}");
        Console.WriteLine($"[VideoPlayer] Media FAILED: {detail}");
        Dispatcher.BeginInvoke(() =>
        {
            _isPaused = true;
            _playbackProgressTimer.Stop();
            UpdatePlaybackToggleButton();
            HidePlaybackControls();
            SetPlayerCursorVisible(true);
        });
    }

    private void OnMediaPaused(object? sender, EventArgs e)
    {
        PlayerDiagnostics.Info("LibVLC event: Paused");
        Dispatcher.BeginInvoke(() =>
        {
            _isPaused = true;
            UpdatePlaybackToggleButton();
        });
    }

    private void OnMediaLengthChanged(object? sender, MediaPlayerLengthChangedEventArgs e)
    {
        PlayerDiagnostics.Info($"LibVLC event: LengthChanged; duration={e.Length / 1000.0:0.##}s");
        Console.WriteLine($"[VideoPlayer] Duration: {e.Length / 1000.0:0.##}s");
    }

    private void OnMediaTimeChanged(object? sender, MediaPlayerTimeChangedEventArgs e)
    {
        // Silent - too frequent
    }

    private void OnESAdded(object? sender, MediaPlayerESAddedEventArgs e)
    {
        if (e.Type == TrackType.Text)
        {
            _hasSubtitles = true;
            PlayerDiagnostics.Info("LibVLC event: text subtitle track detected");
            Console.WriteLine("[VideoPlayer] Subtitles detected");
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Console.WriteLine("[VideoPlayer] OnClosed triggered");
        Console.WriteLine($"[VideoPlayer] OnClosed stack trace:\n{Environment.StackTrace}");

        ComponentDispatcher.ThreadPreprocessMessage -= ComponentDispatcher_ThreadPreprocessMessage;
        _pointerTrackingTimer.Stop();
        _controlsAutoHideTimer.Stop();
        _playbackProgressTimer.Stop();
        base.OnClosed(e);

        _ipcServer?.Dispose();
        _mediaPlayer?.Dispose();
        _videoView?.Dispose();
        _libVlc?.Dispose();

        Console.WriteLine("[VideoPlayer] Shutdown complete");
    }
}
