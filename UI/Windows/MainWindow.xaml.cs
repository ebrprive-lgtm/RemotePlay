using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LibVLCSharp.Shared;
using RemotePlay.Helpers;
using RemotePlay.Models;
using RemotePlay.Services;
using RemotePlay.Services.Discovery;
using RemotePlay.UI;
using RemotePlay.VideoPlayer.Ipc;
using System.Diagnostics.CodeAnalysis;

namespace RemotePlay;

[ExcludeFromCodeCoverage]
public partial class MainWindow : Window
{
    private readonly Abstractions.Services.IAppConfigService _appConfigService;
    private readonly Abstractions.Services.IAppConfigFactory _appConfigFactory;
    private readonly Abstractions.Services.ISettingsValidationService _settingsValidationService;
    private readonly Abstractions.Services.ISettingsApplyService _settingsApplyService;
    private AppConfig _config;
    private readonly PlaybackHistory _playbackHistory = new();
    private readonly LibVLC _libVlc;
    private readonly MediaPlayer _mediaPlayer;
    private readonly RemotePlay.Services.MusicPlayer _musicPlayer;
    private readonly RemotePlay.Services.RadioPlayer _radioPlayer;
    private readonly RemotePlay.Services.RadioBrowserClient _radioBrowser;
    private WebServer? _webServer;
    private PresenceBroadcaster? _broadcaster;
    private RemotePlay.Services.Discovery.DlnaDiscovery? _dlna;
    private RemotePlay.Services.AppUpdater? _appUpdater;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private double _windowedLeft = double.NaN;
    private double _windowedTop  = double.NaN;
    private double _windowedWidth  = double.NaN;
    private double _windowedHeight = double.NaN;
    private readonly DispatcherTimer _bannerTimer;
    private readonly DispatcherTimer _overlayTimer;
    private readonly DispatcherTimer _historyTimer;
    private readonly DispatcherTimer _fullscreenWatchdogTimer;
    private readonly DispatcherTimer _statsTimer;
    private readonly DispatcherTimer _miniPreviewTimer;
    private readonly string _miniPreviewSnapshotPath =
        Path.Combine(Path.GetTempPath(), "remoteplay_preview.png");
    private VideoTextOverlay? _videoOverlay;
    private bool _isPaused;
    private int _currentEqPreset = -1; // -1 = flat / no EQ
    private int _currentReverbPreset = 0; // 0 = Off
    private bool _isVideoMode;
    private string? _currentFilePath;
    private string? _currentPlaybackDisplayName;
    private TimeSpan? _pendingResumePosition;
    private bool _smartResumeApplied;
    private string _lastPlaybackError = string.Empty;
    private double _brightness;
    private double _contrast = 1;
    private double _gamma = 1;
    private double _sharpness;
    private double _saturation;
    private double _zoom = 1;
    private string _videoFraming = VideoFramingMapper.Fit;
    private double _volume = 1;
    private double _audioBoost = 1;
    private double _playbackSpeed = 1;
    private bool _subtitlesEnabled = true;
    private int? _lastSubtitleTrackId;
    private int? _lastAudioTrackId;
    private bool _hasSubtitles;
    private bool _preferredSubtitleApplied;
    private bool _forceSwAudio;
    private bool _isInitializingSettings;
    private bool _isPersistingSettings;
    private bool _portTested;        // true once the user ran a successful Test on a new port value
    private bool _restartNeeded;
    private TimeSpan _duration = TimeSpan.Zero;
    private long _positionMs;
    private long _positionBaseMs;
    private DateTimeOffset? _positionClockStartedUtc;
    private bool _isApplyingMoviePreferences;
    private CancellationTokenSource? _videoTransitionCts;
    private MediaCodecInfo? _codecInfo;

    // Karaoke / fullscreen synced lyrics
    private readonly DispatcherTimer _lyricsTimer;
    private record LrcLine(double Time, string Text);
    private LrcLine[]? _lrcLines;
    private int _lrcLineIndex = -1;
    private double _lyricsOffset;  // per-track timing offset in seconds (from lyric-offsets.json)
    private bool _serverReady;
    private readonly List<string> _playbackQueue = [];
    private string? _serverUrl;
    private long _pendingWebUiNavigateId;
    private string? _pendingWebUiNavigateFolder;
    private static readonly LanguageOption[] LanguageOptions =
    [
        new("", "Default / none"),
        new("eng", "English"),
        new("nld", "Dutch"),
        new("fra", "French"),
        new("deu", "German"),
        new("spa", "Spanish"),
        new("ita", "Italian"),
        new("por", "Portuguese"),
        new("jpn", "Japanese"),
        new("kor", "Korean"),
        new("zho", "Chinese"),
        new("rus", "Russian"),
        new("ara", "Arabic"),
        new("hin", "Hindi"),
        new("tur", "Turkish"),
        new("pol", "Polish"),
        new("swe", "Swedish"),
        new("nor", "Norwegian"),
        new("dan", "Danish"),
        new("fin", "Finnish"),
        new("ell", "Greek"),
        new("heb", "Hebrew"),
        new("ces", "Czech"),
        new("hun", "Hungarian"),
        new("ron", "Romanian"),
        new("ukr", "Ukrainian"),
        new("tha", "Thai"),
        new("vie", "Vietnamese"),
        new("ind", "Indonesian"),
        new("msa", "Malay")
    ];
    private sealed record LanguageOption(string Code, string Name);

    private static readonly HashSet<string> VideoExtensions =
        new(StringComparer.OrdinalIgnoreCase) { ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".m4v", ".ts", ".flv" };
    private static readonly string[] SubtitleExtensions = [".srt", ".ass", ".ssa", ".vtt", ".sub"];

    internal MainWindow(
        Abstractions.Services.IAppConfigService appConfigService,
        Abstractions.Services.IAppConfigFactory appConfigFactory,
        Abstractions.Services.ISettingsValidationService settingsValidationService,
        Abstractions.Services.ISettingsApplyService settingsApplyService,
        ViewModels.MainWindowViewModel viewModel)
    {
        ArgumentNullException.ThrowIfNull(appConfigService);
        ArgumentNullException.ThrowIfNull(appConfigFactory);
        ArgumentNullException.ThrowIfNull(settingsValidationService);
        ArgumentNullException.ThrowIfNull(settingsApplyService);
        ArgumentNullException.ThrowIfNull(viewModel);

        _appConfigService = appConfigService;
        _appConfigFactory = appConfigFactory;
        _settingsValidationService = settingsValidationService;
        _settingsApplyService = settingsApplyService;

        try
        {
            Logger.Info("MainWindow constructor started");
            InitializeComponent();
            DataContext = viewModel;

            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                Logger.Error("Unhandled exception", e.ExceptionObject as Exception);
                AppendLog($"[CRASH] {e.ExceptionObject}");
            };

            _config = _appConfigService.Load();
            _volume = Math.Clamp(_config.Volume, 0, 1);
            _brightness = Math.Clamp(_config.Brightness, 0, 1);
            _contrast = Math.Clamp(_config.Contrast, 0.5, 1.5);
            _gamma = Math.Clamp(_config.Gamma, 0.5, 1.5);
            _videoFraming = VideoFramingMapper.TryNormalize(_config.VideoFraming, out var savedVideoFraming)
                ? savedVideoFraming
                : VideoFramingMapper.Fit;
            _saturation = 1;
            _zoom = Math.Clamp(_config.Zoom, 1, 2);
            _audioBoost = Math.Clamp(_config.AudioBoost, 1, 2);
            _playbackSpeed = Math.Clamp(_config.PlaybackSpeed, 0.5, 2);
            _subtitlesEnabled = _config.SubtitlesEnabled;

            Core.Initialize();
            _libVlc = new LibVLC();
            _mediaPlayer = new MediaPlayer(_libVlc);
            VideoPlayer.MediaPlayer = _mediaPlayer;
            VideoPlayer.SizeChanged += (_, _) =>
            {
                if (_mediaPlayer.Media is not null)
                    ApplyVideoZoom();
            };
            _musicPlayer = new RemotePlay.Services.MusicPlayer();
            _musicPlayer.SetDevice(_config.MusicAudioDeviceId);
            _radioPlayer  = new RemotePlay.Services.RadioPlayer();
            _radioPlayer.SetDevice(_config.MusicAudioDeviceId);
            _radioBrowser = new RemotePlay.Services.RadioBrowserClient(AppPaths.RadioFavoritesFile);
            _ = _radioBrowser.ResolveServerAsync();

            _bannerTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            _bannerTimer.Tick += (_, _) => HideBanner();

            // Initialize video overlay
            _videoOverlay = new VideoTextOverlay();
            _videoOverlay.Initialize(this);

            _overlayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _overlayTimer.Tick += (_, _) => HideVideoOverlay();

            _historyTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            _historyTimer.Tick += (_, _) => SaveCurrentPlaybackPosition();

            _fullscreenWatchdogTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _fullscreenWatchdogTimer.Tick += (_, _) => EnsureFullscreenWindowBounds();

            _statsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _statsTimer.Tick += (_, _) => RefreshStatusStats();

            _miniPreviewTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(0.1) };
            _miniPreviewTimer.Tick += (_, _) => UpdateMiniPreview();

            _lyricsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _lyricsTimer.Tick += (_, _) => TickLyricsOverlay();

            // Initialize video player health monitoring
            InitializeVideoPlayerMonitoring();

            _musicPlayer.TrackAdvanced += _ => { if (_isVideoMode) Dispatcher.InvokeAsync(ShowIdleOverlay); };
            _mediaPlayer.Playing += OnMediaPlaying;
            _mediaPlayer.EndReached += OnMediaEnded;
            _mediaPlayer.EncounteredError += OnMediaFailed;
            _mediaPlayer.LengthChanged += OnMediaLengthChanged;
            _mediaPlayer.TimeChanged += OnMediaTimeChanged;
            _mediaPlayer.ESAdded += OnESAdded;
            ApplyAudioLevel();
            ApplyBrightnessOverlay();

            Loaded += OnLoaded;
            Closing += OnClosing;
            Activated += OnWindowActivated;

            Logger.Info("MainWindow constructor completed");
        }
        catch (Exception ex)
        {
            Logger.Error("MainWindow constructor failed", ex);
            throw;
        }
    }

    private void PopulateMusicAudioDeviceCombo(string savedDeviceId)
    {
        if (FindName("MusicAudioDeviceCombo") is not System.Windows.Controls.ComboBox combo) return;
        combo.Items.Clear();
        foreach (var (num, name) in Services.MusicPlayer.EnumerateDevices())
            combo.Items.Add(new MusicAudioDevice(num, name));

        // Select saved device
        foreach (MusicAudioDevice item in combo.Items)
        {
            if (item.DeviceNumber == -1 && string.IsNullOrWhiteSpace(savedDeviceId)) { combo.SelectedItem = item; break; }
            if (!string.IsNullOrWhiteSpace(savedDeviceId) && item.Name.Contains(savedDeviceId, StringComparison.OrdinalIgnoreCase)) { combo.SelectedItem = item; break; }
        }
        if (combo.SelectedItem is null && combo.Items.Count > 0)
            combo.SelectedIndex = 0;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _isInitializingSettings = true;
        var version = System.Reflection.Assembly.GetExecutingAssembly()
            .GetName().Version;
        Title = version is not null
            ? $"RemotePlay v{version.Major}.{version.Minor}.{version.Build}"
            : "RemotePlay";

        Logger.Clear();
        // LogBox replaced by LogRichBox — cleared on demand via OnClearLog
        InitializeTrayIcon();
        ApplyWindowsAutostart(_config.StartWithWindows);

        UpdateUpdateReadiness();

        MoviesPathText.Text = _config.AllResolvedMoviesPaths.Length > 0
            ? $"Video paths: {_config.AllResolvedMoviesPaths.Length}"
            : "Video paths: (none)";

        PopulateSettingsFromConfig();
        _isInitializingSettings = false;

        AppendLog($"RemotePlay started");
        AppendLog($"Video paths: {string.Join(", ", _config.AllResolvedMoviesPaths.Take(2))}{(_config.AllResolvedMoviesPaths.Length > 2 ? ", ..." : "")}");

        // Add HTTPS certificate notice if HTTPS is enabled
        if (_config.UseHttps)
        {
            AppendLog("HTTPS is enabled. If you get a certificate warning in your browser:");
            AppendLog("  1. Click 'Advanced' → 'Proceed anyway' (or continue to site)");
            AppendLog("  2. Go to Settings → Server → Connection → 'Trust Certificate' button");
            AppendLog("  3. Follow the step-by-step instructions to install the certificate");
            AppendLog("  4. Restart your browser and the warning will be gone");
        }

        UpdateFilterButtonStyles();

        // Route all Logger writes to the live log viewer
        Logger.LineWritten += OnLoggerLineWritten;
        UpdateServerReadiness(isReady: false, "Server: starting\u2026");
        UpdateLibraryReadiness("Library: waiting for server\u2026", isReady: false, isBusy: true);
        ServerStatusText.Text = $"Server starting on {_config.Scheme}://*:{_config.Port}\u2026";

        // Keep overlay synced if window moves or resizes
        this.LocationChanged += (_, _) =>
        {
            if (_isVideoMode && _videoOverlay != null)
                _videoOverlay.UpdatePosition(this);
        };

        this.SizeChanged += (_, _) =>
        {
            if (_isVideoMode && _videoOverlay != null)
                _videoOverlay.UpdatePosition(this);
        };

        // Animate the startup indicator dot
        if (FindResource("PulseAnim") is System.Windows.Media.Animation.Storyboard pulse)
        {
            System.Windows.Media.Animation.Storyboard.SetTarget(pulse, StartupPulseDot);
            pulse.Begin();
        }

        // GetLocalIp() and all server startup work runs on a background thread to keep the UI responsive.
        _ = StartServerPipelineAsync(_config, isRestart: false);

        // Restore persisted window geometry.
        RestoreWindowLayout();

        // Handle --create-link <path> launched from Explorer context menu.
        var args = Environment.GetCommandLineArgs();
        var linkArgIndex = Array.IndexOf(args, "--create-link");
        if (linkArgIndex >= 0 && linkArgIndex + 1 < args.Length)
        {
            var targetPath = args[linkArgIndex + 1];
            NavigateToLinksTab(targetPath);
        }
    }

    private void PopulateSettingsFromConfig()
    {
        PortBox.Text = _config.Port.ToString();
        _portTested = false;
        if (FindName("PortTestResult") is System.Windows.Controls.TextBlock ptrBlock)
            ptrBlock.Visibility = Visibility.Collapsed;
        if (FindName("InstanceNameBox") is System.Windows.Controls.TextBox instanceNameBox)
            instanceNameBox.Text = _config.InstanceName;
        if (FindName("UseHttpsBox") is System.Windows.Controls.CheckBox useHttpsBox)
            useHttpsBox.IsChecked = _config.UseHttps;
        if (FindName("FullscreenControlsEnabledBox") is System.Windows.Controls.CheckBox fullscreenControlsBox)
            fullscreenControlsBox.IsChecked = _config.FullscreenControlsEnabled;
        if (FindName("FullscreenControlsAutoHideDelayBox") is System.Windows.Controls.TextBox fullscreenControlsDelayBox)
            fullscreenControlsDelayBox.Text = _config.FullscreenControlsAutoHideDelaySeconds.ToString(
                "0.##",
                System.Globalization.CultureInfo.CurrentCulture);
        PopulateLanguageCombo("PreferredAudioLangCombo", _config.PreferredAudioLanguage);
        PopulateLanguageCombo("PreferredSubtitleLangCombo", _config.PreferredSubtitleLanguage);
        PopulateLanguageCombo("SecondarySubtitleLangCombo", _config.SecondarySubtitleLanguage);
        if (FindName("PreferForcedSubtitlesBox") is System.Windows.Controls.CheckBox forcedBox)
            forcedBox.IsChecked = _config.PreferForcedSubtitles;
        if (FindName("PlaybackEndBehaviorCombo") is System.Windows.Controls.ComboBox endCombo)
        {
            foreach (System.Windows.Controls.ComboBoxItem item in endCombo.Items)
                if (item.Tag?.ToString() == _config.PlaybackEndBehavior.ToString())
                    endCombo.SelectedItem = item;
            if (endCombo.SelectedItem is null && endCombo.Items.Count > 0)
                endCombo.SelectedIndex = 0;
        }
        if (FindName("PlaybackHistoryLimitBox") is System.Windows.Controls.TextBox historyLimitBox)
            historyLimitBox.Text = _config.PlaybackHistoryLimit.ToString();
        if (FindName("AutoRescanIntervalMinutesBox") is System.Windows.Controls.TextBox rescanIntervalBox)
            rescanIntervalBox.Text = _config.LibraryRescanDelayMinutes.ToString();
        if (FindName("UpdateSourcePathBox") is System.Windows.Controls.TextBox updateSourcePathBox)
            updateSourcePathBox.Text = _config.UpdateSourcePath;
        if (FindName("AutoUpdateIntervalMinutesBox") is System.Windows.Controls.TextBox autoUpdateIntervalBox)
            autoUpdateIntervalBox.Text = _config.AutoUpdateIntervalMinutes.ToString();

        if (FindName("AdditionalMoviesPathsEditor") is Controls.PathListEditor moviesEditor)
        {
            moviesEditor.Paths.Clear();
            foreach (var p in _config.AdditionalMoviesPaths)
                moviesEditor.Paths.Add(p);
        }
        if (FindName("AdditionalMusicPathsEditor") is Controls.PathListEditor musicEditor)
        {
            musicEditor.Paths.Clear();
            foreach (var p in _config.AdditionalMusicPaths)
                musicEditor.Paths.Add(p);
        }

        if (FindName("CredentialsEditor") is Controls.NetworkCredentialsEditor credEditor)
            credEditor.LoadEntries(_config.NetworkShareCredentials);

        if (FindName("EnableThumbnailGenerationBox") is System.Windows.Controls.CheckBox thumbBox)
            thumbBox.IsChecked = _config.EnableThumbnailGeneration;
        if (FindName("LibraryPageSizeBox") is System.Windows.Controls.TextBox pageSizeBox)
            pageSizeBox.Text = _config.LibraryPageSize.ToString();
        if (FindName("IgnoredLibraryFoldersBox") is System.Windows.Controls.TextBox ignoredBox)
            ignoredBox.Text = string.Join(", ", _config.IgnoredLibraryFolders);
        if (FindName("VideoFileExtensionsBox") is System.Windows.Controls.TextBox videoExtBox)
            videoExtBox.Text = string.Join(", ", _config.VideoFileExtensions);
        if (FindName("MusicFileExtensionsBox") is System.Windows.Controls.TextBox musicExtBox)
            musicExtBox.Text = string.Join(", ", _config.MusicFileExtensions);
        if (FindName("MaxRequestsPerIpBox") is System.Windows.Controls.TextBox maxReqBox)
            maxReqBox.Text = _config.MaxRequestsPerIpPerWindow.ToString();
        if (FindName("RateLimitWindowSecondsBox") is System.Windows.Controls.TextBox rateLimitBox)
            rateLimitBox.Text = _config.RateLimitWindowSeconds.ToString();
        if (FindName("ExpertModeBox") is System.Windows.Controls.CheckBox expertModeBox)
            expertModeBox.IsChecked = _config.ExpertMode;
        if (FindName("DebugModeBox") is System.Windows.Controls.CheckBox debugModeBox)
            debugModeBox.IsChecked = _config.DebugMode;
        PopulateMusicAudioDeviceCombo(_config.MusicAudioDeviceId);
    }

    private void RestoreWindowLayout()
    {
        // Restore window geometry only when values look sane (non-default / on-screen).
        if (_config.WindowWidth > 100 && _config.WindowHeight > 100)
        {
            Width  = _config.WindowWidth;
            Height = _config.WindowHeight;

            // Only restore position when it falls within a visible screen area.
            var screenBounds = System.Windows.Forms.Screen.AllScreens
                .Select(s => s.WorkingArea)
                .ToArray();
            var windowRect = new System.Drawing.Rectangle(
                (int)_config.WindowLeft, (int)_config.WindowTop,
                (int)_config.WindowWidth, (int)_config.WindowHeight);
            if (screenBounds.Any(b => b.IntersectsWith(windowRect)))
            {
                Left = _config.WindowLeft;
                Top  = _config.WindowTop;
            }
        }

        if (_config.WindowMaximized)
            WindowState = WindowState.Maximized;

        // Restore browser column widths (applied after layout pass via Dispatcher).
        if (_config.BrowserColNameWidth > 0)
        {
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, (Action)(() =>
            {
                LeftColName.Width   = _config.BrowserColNameWidth;
                LeftColType.Width   = _config.BrowserColTypeWidth;
                LeftColTarget.Width = _config.BrowserColTargetWidth;
                RightColName.Width   = _config.BrowserColNameWidth;
                RightColType.Width   = _config.BrowserColTypeWidth;
                RightColTarget.Width = _config.BrowserColTargetWidth;
            }));
        }
    }

    private void SaveWindowLayout()
    {
        // Don't persist geometry when maximized — we already track that flag separately.
        var isMax = WindowState == WindowState.Maximized;
        var updated = AppConfig.WithWindowLayout(
            _config,
            width:     isMax ? _config.WindowWidth  : Width,
            height:    isMax ? _config.WindowHeight : Height,
            left:      isMax ? _config.WindowLeft   : Left,
            top:       isMax ? _config.WindowTop    : Top,
            maximized: isMax,
            colName:   LeftColName.Width,
            colType:   LeftColType.Width,
            colTarget: LeftColTarget.Width);
        _config = updated;
        _appConfigService.Save(updated);
    }

    private void OnWindowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        SaveWindowLayout();
        if (_isVideoMode && _videoOverlay != null)
            _videoOverlay.UpdatePosition(this);
    }

    private void OnWindowLocationChanged(object? sender, EventArgs e)
    {
        if (_isVideoMode && _videoOverlay != null)
            _videoOverlay.UpdatePosition(this);
    }

    private void OnWindowStateChanged(object? sender, EventArgs e) => SaveWindowLayout();

    // When re-activating the window (e.g. alt-tab back from another app) while in
    // fullscreen, the LibVLC child HWND may have absorbed Win32 keyboard focus.
    // Explicitly re-focus the WPF window so PreviewKeyDown (ESC) keeps working.
    private void OnWindowActivated(object? sender, EventArgs e)
    {
        if (_isVideoMode)
            Focus();
    }

    private async Task StartServerPipelineAsync(AppConfig config, bool isRestart)
    {
        try
        {
            var actionName = isRestart ? "Restart" : "Startup";
            Logger.Detail("StartupTrace", $"{actionName}: pipeline entered (pid={Environment.ProcessId}, thread={Environment.CurrentManagedThreadId}, scheme={config.Scheme}, port={config.Port}, https={config.UseHttps})");
            await Dispatcher.InvokeAsync(() =>
            {
                _serverReady = false;
                UpdateServerReadiness(isReady: false, $"Server: {(isRestart ? "restarting" : "starting")}…");
                UpdateLibraryReadiness("Library: waiting for server…", isReady: false, isBusy: true);
            });
            Logger.Info($"{actionName}: resolving local IP");
            await Dispatcher.InvokeAsync(() => AppendLog($"{actionName}: resolving local IP…"));
            var ip = GetLocalIp();
            Logger.Info($"{actionName}: local IP resolved as {ip}");
            await CheckPortConflictAsync(config.Port, actionName, isRestart);

            // Fire-and-forget: firewall rule setup must not block the server startup path
            _ = Task.Run(() =>
            {
                Logger.Info($"{actionName}: checking firewall rule in background");
                EnsureFirewallRule(config.Port);
            });

            Logger.Info($"{actionName}: starting presence broadcaster");
            await Dispatcher.InvokeAsync(() => AppendLog($"{actionName}: starting discovery broadcaster…"));
            _webServer?.Stop();
            // Ensure all playback is stopped before the server restarts so the new
            // server instance always starts in a clean, idle state.
            _musicPlayer.Stop();
            _radioPlayer.Stop();
            await Dispatcher.InvokeAsync(() => StopMovie());
            _broadcaster?.Stop();
            _broadcaster?.Dispose();
            _broadcaster = new PresenceBroadcaster(config);
            _broadcaster.Start();
            _dlna?.Stop();
            _dlna?.Dispose();
            _dlna = new RemotePlay.Services.Discovery.DlnaDiscovery();
            _dlna.Start();

            Logger.Info($"{actionName}: creating web server");
            await Dispatcher.InvokeAsync(() => AppendLog($"{actionName}: creating web server…"));
            Logger.Detail("StartupTrace", $"{actionName}: invoking timed step 'creating web server'");
            _webServer = await RunStartupStepWithTimeoutAsync(() => CreateWebServer(config), "creating web server", TimeSpan.FromSeconds(45));
            Logger.Info($"{actionName}: starting web listener");
            await Dispatcher.InvokeAsync(() => AppendLog($"{actionName}: starting web listener on {config.Scheme}://*:{config.Port}…"));
            Logger.Detail("StartupTrace", $"{actionName}: invoking timed step 'starting web listener'");
            await RunStartupStepWithTimeoutAsync(() => _webServer.Start(), "starting web listener", TimeSpan.FromSeconds(45));
            Logger.Info($"{actionName}: web listener started");
            Logger.Detail("StartupTrace", $"{actionName}: pipeline reached ready state");

            await Dispatcher.InvokeAsync(() =>
            {
                _serverReady = true;
                UpdateServerUrlDisplay(ip, _webServer.ActiveScheme, config.Port, _webServer.StartupWarning);
                ServerStatusText.Text = $"Server running on {_webServer.ActiveScheme}://*:{config.Port}";
                UpdateServerReadiness(isReady: true, $"Server: ready on {_webServer.ActiveScheme}://*:{config.Port}");
                UpdateLibraryReadinessFromStatus();
                UpdateUpdateReadiness();
                // Poll until the async check completes, then show final result
                _ = Task.Run(async () =>
                {
                    for (var i = 0; i < 30; i++)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                        if (_appUpdater is null) break;
                        await Dispatcher.InvokeAsync(UpdateUpdateReadiness);
                        if (_appUpdater.HasChecked) break;
                    }
                });
                AppendLog($"Web server listening on {_webServer.ActiveScheme}://*:{config.Port}");
                if (!string.IsNullOrWhiteSpace(_webServer.StartupWarning))
                    ShowDiag(_webServer.StartupWarning);
                if (!isRestart)
                {
                    _ = Task.Run(() => { Console.Beep(880, 120); Console.Beep(1108, 200); });
                    DismissStartupOverlay(success: true, onComplete: () =>
                        Dispatcher.InvokeAsync(EnterFullscreenCleanAsync,
                            System.Windows.Threading.DispatcherPriority.Loaded));
                }
                RefreshStatusStats();
                _statsTimer.Start();
            });

            _ = RunServerSelfTestAsync(ip, _webServer.ActiveScheme, config.Port);
        }
        catch (Exception ex)
        {
            Logger.Detail("StartupTrace", $"Pipeline failure details: type={ex.GetType().Name}, message={ex.Message}");
            Logger.Error("Failed to start web server", ex);
            await Dispatcher.InvokeAsync(() =>
            {
                _serverReady = false;
                ServerStatusText.Text = $"Server failed on {config.Scheme}://*:{config.Port}";
                UpdateServerReadiness(isReady: false, "Server: failed");
                UpdateLibraryReadiness("Library: unavailable until server starts", isReady: false, isBusy: false);
                AppendLog($"ERROR starting server: {ex.Message}");
                ShowDiag($"Server failed: {ex.Message}");
                if (!isRestart)
                    DismissStartupOverlay(success: false);
                else
                    ShowSettingsFeedback($"Server restart failed: {ex.Message}", isError: true);
            });
        }
    }

    private void DismissStartupOverlay(bool success, Action? onComplete = null)
    {
        if (StartupOverlay.Visibility != Visibility.Visible)
        {
            onComplete?.Invoke();
            return;
        }

        if (!success)
        {
            // Briefly flash red so the user sees the failure before it fades
            StartupPulseDot.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x59, 0x59));
            StartupOverlayText.Text = "Server failed to start";
            StartupOverlayText.Foreground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0x59, 0x59));
        }

        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0,
            new Duration(TimeSpan.FromMilliseconds(success ? 600 : 1800)));
        fade.Completed += (_, _) =>
        {
            StartupOverlay.Visibility = Visibility.Collapsed;
            onComplete?.Invoke();
        };
        StartupOverlay.BeginAnimation(OpacityProperty, fade);
    }

    private void InitializeTrayIcon()
    {
        if (!_config.UseTrayIcon)
        {
            _trayIcon?.Dispose();
            _trayIcon = null;
            return;
        }

        if (_trayIcon is not null)
            return;

        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location),
            Text = "RemotePlay",
            Visible = true,
            ContextMenuStrip = new System.Windows.Forms.ContextMenuStrip()
        };
        _trayIcon.ContextMenuStrip.Items.Add("Open RemotePlay", null, (_, _) => Dispatcher.Invoke(ShowFromTray));
        _trayIcon.ContextMenuStrip.Items.Add("Exit", null, (_, _) => Dispatcher.Invoke(ExitApplication));
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(ShowFromTray);
    }

    private void ShowFromTray()
    {
        Show();
        ShowInTaskbar = true;
        WindowState = WindowState.Normal;
        Activate();
    }

    private void ExitApplication() => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        var brokenLinkScanCts = _brokenLinkScanCts;
        _brokenLinkScanCts = null;
        brokenLinkScanCts?.Cancel();

        SaveWindowLayout();
        SavePlaybackPreferences();
        SaveCurrentPlaybackPosition();
        _webServer?.Stop();
        _broadcaster?.Stop();
        _broadcaster?.Dispose();
        _dlna?.Stop();
        _dlna?.Dispose();
        _trayIcon?.Dispose();
        _videoOverlay?.Dispose();
        _videoOverlay = null;

        // Dispose isolated video player process
        _videoPlayerManager?.Dispose();
        _videoPlayerManager = null;

        _mediaPlayer.Dispose();
        _musicPlayer.Dispose();
        _radioPlayer.Dispose();
        _radioBrowser.Dispose();
        _libVlc.Dispose();
    }

    private static void ApplyWindowsAutostart(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return;

        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key is null)
                return;

            const string valueName = "RemotePlay";
            if (enabled)
            {
                var executable = Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
                key.SetValue(valueName, $"\"{executable}\"");
            }
            else
            {
                key.DeleteValue(valueName, throwOnMissingValue: false);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Could not apply Windows autostart setting", ex);
        }
    }

    private static async Task RunStartupStepWithTimeoutAsync(Action action, string description, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(action);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stepId = Guid.NewGuid().ToString("N")[..8];
        Logger.Detail("StartupTimeout", $"[{stepId}] START '{description}' timeout={timeout.TotalSeconds:0}s callerThread={Environment.CurrentManagedThreadId} {GetThreadPoolSnapshot()}");

        var startupTask = Task.Run(() =>
        {
            Logger.Detail("StartupTimeout", $"[{stepId}] WORKER-START '{description}' workerThread={Environment.CurrentManagedThreadId}");
            try
            {
                action();
                Logger.Detail("StartupTimeout", $"[{stepId}] WORKER-END '{description}' elapsedMs={sw.ElapsedMilliseconds}");
            }
            catch (Exception ex)
            {
                Logger.Error("StartupTimeout", $"[{stepId}] WORKER-ERROR '{description}' after {sw.ElapsedMilliseconds}ms", ex);
                throw;
            }
        });

        _ = startupTask.ContinueWith(t =>
        {
            if (t.IsFaulted)
                Logger.Error("StartupTimeout", $"[{stepId}] TASK-COMPLETE faulted '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}", t.Exception);
            else if (t.IsCanceled)
                Logger.Warning("StartupTimeout", $"[{stepId}] TASK-COMPLETE canceled '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}");
            else
                Logger.Detail("StartupTimeout", $"[{stepId}] TASK-COMPLETE success '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}");
        }, TaskScheduler.Default);

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatToken = heartbeatCts.Token;
        var heartbeatTask = Task.Run(async () =>
        {
            try
            {
                while (!heartbeatToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), heartbeatToken).ConfigureAwait(false);
                    Logger.Detail("StartupTimeout", $"[{stepId}] HEARTBEAT '{description}' elapsedMs={sw.ElapsedMilliseconds} taskStatus={startupTask.Status} {GetThreadPoolSnapshot()}");
                }
            }
            catch (OperationCanceledException)
            {
                // expected on completion
            }
        });

        try
        {
            var completedTask = await Task.WhenAny(startupTask, Task.Delay(timeout)).ConfigureAwait(false);
            if (completedTask != startupTask)
            {
                Logger.Error("StartupTimeout", $"[{stepId}] TIMEOUT '{description}' at {sw.ElapsedMilliseconds}ms taskStatus={startupTask.Status} {GetThreadPoolSnapshot()}");
                throw new TimeoutException($"Timed out while {description} after {timeout.TotalSeconds:0} seconds. stepId={stepId}, taskStatus={startupTask.Status}, elapsedMs={sw.ElapsedMilliseconds}.");
            }

            await startupTask.ConfigureAwait(false);
            Logger.Detail("StartupTimeout", $"[{stepId}] END '{description}' completed in {sw.ElapsedMilliseconds}ms");
        }
        finally
        {
            heartbeatCts.Cancel();
            await heartbeatTask.ConfigureAwait(false);
        }
    }

    private static async Task<T> RunStartupStepWithTimeoutAsync<T>(Func<T> action, string description, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(action);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var stepId = Guid.NewGuid().ToString("N")[..8];
        Logger.Detail("StartupTimeout", $"[{stepId}] START<T> '{description}' timeout={timeout.TotalSeconds:0}s callerThread={Environment.CurrentManagedThreadId} {GetThreadPoolSnapshot()}");

        var startupTask = Task.Run(() =>
        {
            Logger.Detail("StartupTimeout", $"[{stepId}] WORKER-START<T> '{description}' workerThread={Environment.CurrentManagedThreadId}");
            try
            {
                var result = action();
                Logger.Detail("StartupTimeout", $"[{stepId}] WORKER-END<T> '{description}' elapsedMs={sw.ElapsedMilliseconds}");
                return result;
            }
            catch (Exception ex)
            {
                Logger.Error("StartupTimeout", $"[{stepId}] WORKER-ERROR<T> '{description}' after {sw.ElapsedMilliseconds}ms", ex);
                throw;
            }
        });

        _ = startupTask.ContinueWith(t =>
        {
            if (t.IsFaulted)
                Logger.Error("StartupTimeout", $"[{stepId}] TASK-COMPLETE<T> faulted '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}", t.Exception);
            else if (t.IsCanceled)
                Logger.Warning("StartupTimeout", $"[{stepId}] TASK-COMPLETE<T> canceled '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}");
            else
                Logger.Detail("StartupTimeout", $"[{stepId}] TASK-COMPLETE<T> success '{description}' status={t.Status} elapsedMs={sw.ElapsedMilliseconds}");
        }, TaskScheduler.Default);

        using var heartbeatCts = new CancellationTokenSource();
        var heartbeatToken = heartbeatCts.Token;
        var heartbeatTask = Task.Run(async () =>
        {
            try
            {
                while (!heartbeatToken.IsCancellationRequested)
                {
                    await Task.Delay(TimeSpan.FromSeconds(5), heartbeatToken).ConfigureAwait(false);
                    Logger.Detail("StartupTimeout", $"[{stepId}] HEARTBEAT<T> '{description}' elapsedMs={sw.ElapsedMilliseconds} taskStatus={startupTask.Status} {GetThreadPoolSnapshot()}");
                }
            }
            catch (OperationCanceledException)
            {
                // expected on completion
            }
        });

        try
        {
            var completedTask = await Task.WhenAny(startupTask, Task.Delay(timeout)).ConfigureAwait(false);
            if (completedTask != startupTask)
            {
                Logger.Error("StartupTimeout", $"[{stepId}] TIMEOUT<T> '{description}' at {sw.ElapsedMilliseconds}ms taskStatus={startupTask.Status} {GetThreadPoolSnapshot()}");
                throw new TimeoutException($"Timed out while {description} after {timeout.TotalSeconds:0} seconds. stepId={stepId}, taskStatus={startupTask.Status}, elapsedMs={sw.ElapsedMilliseconds}.");
            }

            var result = await startupTask.ConfigureAwait(false);
            Logger.Detail("StartupTimeout", $"[{stepId}] END<T> '{description}' completed in {sw.ElapsedMilliseconds}ms");
            return result;
        }
        finally
        {
            heartbeatCts.Cancel();
            await heartbeatTask.ConfigureAwait(false);
        }
    }

    private static string GetThreadPoolSnapshot()
    {
        ThreadPool.GetAvailableThreads(out var availWorker, out var availIo);
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.GetMaxThreads(out var maxWorker, out var maxIo);
        return $"threadPool(worker avail={availWorker}/{maxWorker}, io avail={availIo}/{maxIo}, minWorker={minWorker}, minIo={minIo})";
    }

    private async Task CheckPortConflictAsync(int port, string actionName, bool isRestart)
    {
        // On restart our own server still holds the port — not a conflict.
        if (isRestart)
            return;

        try
        {
            var listeners = System.Net.NetworkInformation.IPGlobalProperties
                .GetIPGlobalProperties()
                .GetActiveTcpListeners();
            var isListening = listeners.Any(listener => listener.Port == port);
            if (!isListening)
                return;

            var message = $"{actionName}: port {port} is already listening before RemotePlay starts. Startup may fail if another process owns it.";
            Logger.Info(message);
            await Dispatcher.InvokeAsync(() =>
            {
                AppendLog(message);
                ShowDiag($"Port {port} is already in use. If startup fails, choose another port in Settings.");
            });
        }
        catch (Exception ex)
        {
            Logger.Error("Port conflict check failed", ex);
            await Dispatcher.InvokeAsync(() => AppendLog($"Port conflict check failed: {ex.Message}"));
        }
    }

    private async Task RunServerSelfTestAsync(string ip, string activeScheme, int port)
    {
        try
        {
            await Dispatcher.InvokeAsync(() => AppendLog("Self-test: checking server endpoints…"));
            var baseUrl = $"{activeScheme}://{ip}:{port}";
            using var handler = new HttpClientHandler();
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            using var client = new HttpClient(handler);
            client.Timeout = TimeSpan.FromSeconds(5);

            await CheckEndpointAsync(client, baseUrl, "/health");
            await CheckEndpointAsync(client, baseUrl, "/api/status");
            await CheckEndpointAsync(client, baseUrl, "/api/library-status");

            Logger.Info("Self-test: server endpoints OK");
            await Dispatcher.InvokeAsync(() => AppendLog("Self-test: server endpoints OK"));
        }
        catch (Exception ex)
        {
            Logger.Error("Self-test failed", ex);
            await Dispatcher.InvokeAsync(() =>
            {
                AppendLog($"Self-test failed: {ex.Message}");
                ShowDiag($"Server started, but self-test failed: {ex.Message}");
            });
        }
    }

    private static async Task CheckEndpointAsync(HttpClient client, string baseUrl, string path)
    {
        using var response = await client.GetAsync(baseUrl + path).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private void RefreshStatusStats()
    {
        if (_webServer is null) return;

        int videoCount = _webServer.LibraryVideoCount;
        int peerCount = _broadcaster?.GetPeers().Length ?? 0;

        if (FindName("LibraryStatText") is System.Windows.Controls.TextBlock libText)
            libText.Text = $"{videoCount} videos";

        if (FindName("PeersStatText") is System.Windows.Controls.TextBlock peersText)
            peersText.Text = $"{peerCount} instance{(peerCount != 1 ? "s" : "")} online";

        UpdateLibraryReadinessFromStatus();
        UpdateMusicIndexReadinessFromStatus();
    }

    private void OnRescanLibrary(object sender, RoutedEventArgs e)
    {
        if (_webServer is null)
        {
            AppendLog("Library rescan unavailable until the server starts.");
            return;
        }

        _webServer.RequestLibraryRescan();
        AppendLog("Library rescan requested.");
        UpdateLibraryReadiness("Video library: rescan requested…", isReady: false, isBusy: true);
        RefreshStatusStats();
    }

    private void UpdateServerReadiness(bool isReady, string text)
    {
        ServerReadyText.Text = text;
        ServerReadyDot.Background = new System.Windows.Media.SolidColorBrush(isReady
            ? System.Windows.Media.Color.FromRgb(0x00, 0xD4, 0xAA)
            : System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00));
    }

    private void UpdateLibraryReadinessFromStatus()
    {
        if (!_serverReady || _webServer is null)
            return;

        var status = _webServer.LibraryStatus;
        if (status.IsScanning)
        {
            var scanned = status.ScannedFiles > 0 ? $" ({status.ScannedFiles} files checked)" : string.Empty;
            UpdateLibraryReadiness($"Video library: scanning in background{scanned}", isReady: false, isBusy: true);
            return;
        }

        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            UpdateLibraryReadiness($"Video library: scan warning — {status.LastError}", isReady: false, isBusy: false);
            return;
        }

        UpdateLibraryReadiness($"Video library: ready ({status.IndexedFiles} videos indexed)", isReady: true, isBusy: false);
    }

    private void UpdateLibraryReadiness(string text, bool isReady, bool isBusy)
    {
        LibraryReadyText.Text = text;
        LibraryReadyDot.Background = new System.Windows.Media.SolidColorBrush(isReady
            ? System.Windows.Media.Color.FromRgb(0x00, 0xD4, 0xAA)
            : isBusy
                ? System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00)
                : System.Windows.Media.Color.FromRgb(0xFF, 0x59, 0x59));
    }

    private void UpdateMusicIndexReadinessFromStatus()
    {
        if (!_serverReady || _webServer is null)
            return;

        var status = _webServer.MusicStatus;
        if (status.IsIndexing)
        {
            UpdateMusicIndexReadiness($"Music library: indexing… ({status.IndexedTracks} tracks so far)", isReady: false, isBusy: true);
            return;
        }

        if (status.IsEnriching)
        {
            UpdateMusicIndexReadiness($"Music library: ready ({status.IndexedTracks} tracks) — enriching tags…", isReady: true, isBusy: false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(status.LastError))
        {
            UpdateMusicIndexReadiness($"Music library: index warning — {status.LastError}", isReady: false, isBusy: false);
            return;
        }

        if (status.IndexedTracks == 0)
        {
            UpdateMusicIndexReadiness("Music library: not indexed yet", isReady: false, isBusy: false);
            return;
        }

        UpdateMusicIndexReadiness($"Music library: ready ({status.IndexedTracks} tracks indexed)", isReady: true, isBusy: false);
    }

    private void UpdateMusicIndexReadiness(string text, bool isReady, bool isBusy)
    {
        MusicIndexReadyText.Text = text;
        MusicIndexReadyDot.Background = new System.Windows.Media.SolidColorBrush(isReady
            ? System.Windows.Media.Color.FromRgb(0x00, 0xD4, 0xAA)
            : isBusy
                ? System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00)
                : System.Windows.Media.Color.FromRgb(0xFF, 0x59, 0x59));
    }

    private void UpdateUpdateReadiness()
    {
        if (_appUpdater is null || string.IsNullOrWhiteSpace(_config.UpdateSourcePath))
        {
            UpdateReadyText.Text = "Auto-update: not configured";
            UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x55, 0x55, 0x55));
            return;
        }

        if (_appUpdater.IsUpdating)
        {
            UpdateReadyText.Text = "Auto-update: applying update…";
            UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00));
            return;
        }

        if (!string.IsNullOrWhiteSpace(_appUpdater.LastUpdateError))
        {
            UpdateReadyText.Text = $"Auto-update: error — {_appUpdater.LastUpdateError}";
            UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0x59, 0x59));
            return;
        }

        if (!_appUpdater.HasChecked)
        {
            UpdateReadyText.Text = $"Auto-update: checking… (current {_appUpdater.CurrentVersion})";
            UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00));
            return;
        }

        var available = _appUpdater.AvailableVersion;
        var current = _appUpdater.CurrentVersion;

        if (!string.IsNullOrWhiteSpace(available) &&
            !string.Equals(available, current, StringComparison.OrdinalIgnoreCase))
        {
            if (UpdateFileHelper.IsHigherVersion(available, current))
            {
                UpdateReadyText.Text = $"Auto-update: update available! {current} → {available}";
                UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00));
                return;
            }

            UpdateReadyText.Text = $"Auto-update: source is older ({current} > {available}), no update";
            UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x00, 0xD4, 0xAA));
            return;
        }

        UpdateReadyText.Text = $"Auto-update: up to date ({current})";
        UpdateReadyDot.Background = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x00, 0xD4, 0xAA));
    }

    private void PopulateLanguageCombo(string comboName, string selectedCode)
    {
        if (FindName(comboName) is not System.Windows.Controls.ComboBox combo)
            return;

        combo.Items.Clear();
        foreach (var option in LanguageOptions)
            combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = option.Name, Tag = option.Code });

        foreach (System.Windows.Controls.ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), selectedCode, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }

        combo.SelectedIndex = 0;
    }

    private string GetSelectedLanguageCode(string comboName, string fallback)
    {
        if (FindName(comboName) is System.Windows.Controls.ComboBox combo
            && combo.SelectedItem is System.Windows.Controls.ComboBoxItem item)
            return item.Tag?.ToString() ?? string.Empty;

        return fallback;
    }

    // -- Helpers --------------------------------------------------------------

    private void AppendLog(string message)
    {
        var level = LogViewerHelper.InferLevel(message);
        var cat   = "General";
        var line  = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{LevelTag(level)}] [{cat}] {message}";
        AppendLogLine(level, line);
    }

    private void AppendLog(LogViewerHelper.LogLevel level, string category, string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{LevelTag(level)}] [{category}] {message}";
        AppendLogLine(level, line);
    }

    private static string LevelTag(LogViewerHelper.LogLevel level) => level switch
    {
        LogViewerHelper.LogLevel.Error  => "ERROR",
        LogViewerHelper.LogLevel.Warn   => "WARN",
        LogViewerHelper.LogLevel.Info   => "INFO",
        LogViewerHelper.LogLevel.Detail => "DETAIL",
        _                               => "DEBUG",
    };

    private void OnLoggerLineWritten(string levelTag, string category, string line)
    {
        var level = levelTag switch
        {
            "ERROR"  => LogViewerHelper.LogLevel.Error,
            "WARN"   => LogViewerHelper.LogLevel.Warn,
            "INFO"   => LogViewerHelper.LogLevel.Info,
            "DETAIL" => LogViewerHelper.LogLevel.Detail,
            _        => LogViewerHelper.LogLevel.All,
        };
        AppendLogLine(level, line);
    }

    private void AppendLogLine(LogViewerHelper.LogLevel level, string rawLine)
    {
        Dispatcher.InvokeAsync(() =>
        {
            _logEntries.Add((level, rawLine));

            if (level <= _logFilter)
            {
                LogRichBox.Document.Blocks.Add(LogViewerHelper.BuildParagraph(rawLine));
                LogScroller.ScrollToBottom();
            }
        });
    }

    private void ShowDiag(string message)
    {
        Dispatcher.InvokeAsync(() =>
        {
            DiagText.Text = message;
            DiagText.Visibility = Visibility.Visible;
        });
    }


    private static void EnsureFirewallRule(int port)
    {
        try
        {
            // Check whether the rule already exists to avoid a slow redundant netsh add
            var checkPsi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall show rule name=\"RemotePlay\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var checkProc = System.Diagnostics.Process.Start(checkPsi);
            string checkOutput = checkProc?.StandardOutput.ReadToEnd() ?? string.Empty;
            checkProc?.WaitForExit(2000);

            if (checkOutput.Contains($"LocalPort", StringComparison.OrdinalIgnoreCase)
                && checkOutput.Contains(port.ToString(), StringComparison.Ordinal))
            {
                return;
            }

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = "netsh",
                Arguments = $"advfirewall firewall add rule name=\"RemotePlay\" dir=in action=allow protocol=TCP localport={port} profile=private,domain",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            proc?.WaitForExit(3000);
            Logger.Info($"Firewall rule ensured for port {port}");
        }
        catch (Exception ex)
        {
            Logger.Error("Could not set firewall rule (app may need admin rights)", ex);
        }
    }

    private static string GetLocalIp()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.Connect("8.8.8.8", 80);
            return ((IPEndPoint)socket.LocalEndPoint!).Address.ToString();
        }
        catch
        {
            return "localhost";
        }
    }

}
/// <summary>Item model for the music audio output device ComboBox.</summary>
internal sealed record MusicAudioDevice(int DeviceNumber, string Name)
{
    public override string ToString() => Name;
}
