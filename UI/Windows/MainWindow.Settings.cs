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

public partial class MainWindow
{
    // -- Settings -------------------------------------------------------------

    private void OnBrowseUpdateSourceFolder(object sender, RoutedEventArgs e)
    {
        var currentPath = FindName("UpdateSourcePathBox") is System.Windows.Controls.TextBox box ? box.Text : string.Empty;
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "Select the folder containing update files",
            InitialDirectory = currentPath
        };

        if (dialog.ShowDialog() == true && FindName("UpdateSourcePathBox") is System.Windows.Controls.TextBox pathBox)
            pathBox.Text = dialog.FolderName;
    }

    private void OnExportCertificate(object sender, RoutedEventArgs e)
    {
        try
        {
            using var certificate = WebServer.TryGetHttpsCertificate();
            if (certificate is null)
            {
                ShowSettingsFeedback("?? No HTTPS certificate exists yet. Enable HTTPS once first.", isError: true);
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = "Export RemotePlay HTTPS certificate",
                FileName = "RemotePlay-Local-HTTPS.cer",
                Filter = "Certificate (*.cer)|*.cer"
            };

            if (dialog.ShowDialog() != true)
                return;

            File.WriteAllBytes(dialog.FileName, certificate.Export(X509ContentType.Cert));
            ShowSettingsFeedback($"? Certificate exported: {dialog.FileName}", isError: false);
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to export HTTPS certificate", ex);
            ShowSettingsFeedback($"? Certificate export failed: {ex.Message}", isError: true);
        }
    }

    private void OnOpenWebSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            var scheme = _webServer?.ActiveScheme ?? _config.Scheme;
            var url = $"{scheme}://{GetLocalIp()}:{_config.Port}/settings";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to open web settings", ex);
            ShowSettingsFeedback($"⚠ Could not open web settings: {ex.Message}", isError: true);
        }
    }

    private void OnOpenHealthPage(object sender, RoutedEventArgs e)
    {
        try
        {
            var scheme = _webServer?.ActiveScheme ?? _config.Scheme;
            var url = $"{scheme}://{GetLocalIp()}:{_config.Port}/health";
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to open health page", ex);
            ShowSettingsFeedback($"? Could not open health page: {ex.Message}", isError: true);
        }
    }

    private void OnApplySettings(object sender, RoutedEventArgs e)
    {
        var portText = PortBox.Text.Trim();
        if (int.TryParse(portText, out var newPort) && newPort != _config.Port && !_portTested)
        {
            ShowPortTestResult("⚠ Test the new port before applying.", isError: true);
            return;
        }
        SaveSettingsFromUi(restartServer: true, showFeedback: true);
    }

    private void OnSettingChanged(object sender, RoutedEventArgs e)
    {
        SaveSettingsFromUi(restartServer: false, showFeedback: true);
    }

    private void OnSettingLostFocus(object sender, RoutedEventArgs e)
    {
        SaveSettingsFromUi(restartServer: false, showFeedback: true);
    }

    private void OnPortBoxTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_isInitializingSettings) return;
        _portTested = false;
        if (FindName("PortTestResult") is System.Windows.Controls.TextBlock ptrBlock)
            ptrBlock.Visibility = Visibility.Collapsed;
    }

    private async void OnTestPort(object sender, RoutedEventArgs e)
    {
        var portText = PortBox.Text.Trim();
        if (!int.TryParse(portText, out var port) || port < 1024 || port > 65535)
        {
            ShowPortTestResult("⚠ Enter a valid port (1024 – 65535).", isError: true);
            return;
        }

        // Same port as current — no need to test
        if (port == _config.Port)
        {
            _portTested = true;
            ShowPortTestResult("✔ Same as current port — no change needed.", isError: false);
            return;
        }

        var testBtn = FindName("PortTestBtn") as System.Windows.Controls.Button;
        if (testBtn != null) testBtn.IsEnabled = false;
        ShowPortTestResult("Testing…", isError: false);

        bool available;
        string? error = null;
        try
        {
            available = await Task.Run(() =>
            {
                using var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                return true;
            });
        }
        catch (Exception ex)
        {
            available = false;
            error = ex.Message;
        }
        finally
        {
            if (testBtn != null) testBtn.IsEnabled = true;
        }

        _portTested = available;
        if (available)
            ShowPortTestResult($"✔ Port {port} is free. A Windows URL reservation may still be required for LAN access.", isError: false);
        else
            ShowPortTestResult($"⚠ Port {port} could not be tested: {error ?? "unavailable"}", isError: true);
    }

    private void ShowPortTestResult(string message, bool isError)
    {
        if (FindName("PortTestResult") is not System.Windows.Controls.TextBlock el) return;
        el.Text = message;
        el.Foreground = isError
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x45, 0x60))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4A, 0xDE, 0x80));
        el.Visibility = Visibility.Visible;
    }

    private void OnPathListSettingChanged(object? sender, EventArgs e)
    {
        SaveSettingsFromUi(restartServer: false, showFeedback: true);
    }

    private void SaveSettingsFromUi(bool restartServer, bool showFeedback)
    {
        if (_isInitializingSettings || _isPersistingSettings)
            return;

        var portText = PortBox.Text.Trim();
        var instanceName = FindName("InstanceNameBox") is System.Windows.Controls.TextBox instanceNameBox2
            ? instanceNameBox2.Text.Trim()
            : _config.InstanceName;
        var useHttps = FindName("UseHttpsBox") is System.Windows.Controls.CheckBox useHttpsBox && useHttpsBox.IsChecked == true;
        var fullscreenControlsEnabled = FindName("FullscreenControlsEnabledBox") is System.Windows.Controls.CheckBox fullscreenControlsBox
            ? fullscreenControlsBox.IsChecked == true
            : _config.FullscreenControlsEnabled;
        var fullscreenControlsAutoHideDelaySeconds = _config.FullscreenControlsAutoHideDelaySeconds;
        if (FindName("FullscreenControlsAutoHideDelayBox") is System.Windows.Controls.TextBox fullscreenControlsDelayBox
            && (!double.TryParse(
                    fullscreenControlsDelayBox.Text.Trim(),
                    System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.CurrentCulture,
                    out fullscreenControlsAutoHideDelaySeconds)
                || !FullscreenControlsSettings.IsValidAutoHideDelaySeconds(fullscreenControlsAutoHideDelaySeconds)))
        {
            ShowSettingsFeedback(
                $"Fullscreen controls auto-hide delay must be between {FullscreenControlsSettings.MinimumAutoHideDelaySeconds} and {FullscreenControlsSettings.MaximumAutoHideDelaySeconds} seconds.",
                isError: true);
            return;
        }

        var preferredAudioLang = GetSelectedLanguageCode("PreferredAudioLangCombo", _config.PreferredAudioLanguage);
        var preferredSubtitleLang = GetSelectedLanguageCode("PreferredSubtitleLangCombo", _config.PreferredSubtitleLanguage);
        var secondarySubtitleLang = GetSelectedLanguageCode("SecondarySubtitleLangCombo", _config.SecondarySubtitleLanguage);

        var preferForced = _config.PreferForcedSubtitles;
        if (FindName("PreferForcedSubtitlesBox") is System.Windows.Controls.CheckBox forcedBox2)
            preferForced = forcedBox2.IsChecked == true;

        var playbackEndBehavior = _config.PlaybackEndBehavior;
        if (FindName("PlaybackEndBehaviorCombo") is System.Windows.Controls.ComboBox endCombo2
            && endCombo2.SelectedItem is System.Windows.Controls.ComboBoxItem selectedItem
            && Enum.TryParse<PlaybackEndMode>(selectedItem.Tag?.ToString(), out var parsedMode))
            playbackEndBehavior = parsedMode;

        var playbackHistoryLimit = _config.PlaybackHistoryLimit;
        if (FindName("PlaybackHistoryLimitBox") is System.Windows.Controls.TextBox historyLimitBox2)
        {
            if (!int.TryParse(historyLimitBox2.Text.Trim(), out playbackHistoryLimit) || playbackHistoryLimit < 1)
            {
                ShowSettingsFeedback("Playback history limit must be a whole number of at least 1.", isError: true);
                return;
            }
        }

        var libraryRescanDelayMinutes = _config.LibraryRescanDelayMinutes;
        if (FindName("AutoRescanIntervalMinutesBox") is System.Windows.Controls.TextBox rescanIntervalBox2)
        {
            if (!int.TryParse(rescanIntervalBox2.Text.Trim(), out libraryRescanDelayMinutes) || libraryRescanDelayMinutes < 0)
            {
                ShowSettingsFeedback("Auto-rescan interval must be a whole number of 0 or more minutes.", isError: true);
                return;
            }
        }

        var updateSourcePath = _config.UpdateSourcePath;
        if (FindName("UpdateSourcePathBox") is System.Windows.Controls.TextBox updateSourcePathBox2)
            updateSourcePath = updateSourcePathBox2.Text.Trim();

        var autoUpdateIntervalMinutes = _config.AutoUpdateIntervalMinutes;
        if (FindName("AutoUpdateIntervalMinutesBox") is System.Windows.Controls.TextBox autoUpdateIntervalBox2)
        {
            if (!int.TryParse(autoUpdateIntervalBox2.Text.Trim(), out autoUpdateIntervalMinutes) || autoUpdateIntervalMinutes < 0)
            {
                ShowSettingsFeedback("Auto-update interval must be a whole number of 0 or more minutes.", isError: true);
                return;
            }
        }

        var preferredDisplayIndex = _config.PreferredDisplayIndex;

        var startWithWindows = _config.StartWithWindows;
        var useTrayIcon = _config.UseTrayIcon;
        var expertMode = FindName("ExpertModeBox") is System.Windows.Controls.CheckBox expertModeBox2
            ? expertModeBox2.IsChecked == true
            : _config.ExpertMode;
        var debugMode = FindName("DebugModeBox") is System.Windows.Controls.CheckBox debugModeBox2
            ? debugModeBox2.IsChecked == true
            : _config.DebugMode;

        var musicAudioDeviceId = _config.MusicAudioDeviceId;
        if (FindName("MusicAudioDeviceCombo") is System.Windows.Controls.ComboBox musicDevCombo &&
            musicDevCombo.SelectedItem is MusicAudioDevice selectedDev)
            musicAudioDeviceId = selectedDev.DeviceNumber == -1 ? string.Empty : selectedDev.Name;

        var enableThumbnailGeneration = FindName("EnableThumbnailGenerationBox") is System.Windows.Controls.CheckBox thumbBox2
            ? thumbBox2.IsChecked == true
            : _config.EnableThumbnailGeneration;

        var libraryPageSize = _config.LibraryPageSize;
        if (FindName("LibraryPageSizeBox") is System.Windows.Controls.TextBox pageSizeBox2)
        {
            if (!int.TryParse(pageSizeBox2.Text.Trim(), out libraryPageSize) || libraryPageSize < 25)
            {
                ShowSettingsFeedback("Library page size must be a number of at least 25.", isError: true);
                return;
            }
        }

        var ignoredLibraryFolders = _config.IgnoredLibraryFolders;
        if (FindName("IgnoredLibraryFoldersBox") is System.Windows.Controls.TextBox ignoredBox2)
            ignoredLibraryFolders = ignoredBox2.Text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

        var videoFileExtensions = _config.VideoFileExtensions;
        if (FindName("VideoFileExtensionsBox") is System.Windows.Controls.TextBox videoExtBox2)
            videoFileExtensions = videoExtBox2.Text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

        var musicFileExtensions = _config.MusicFileExtensions;
        if (FindName("MusicFileExtensionsBox") is System.Windows.Controls.TextBox musicExtBox2)
            musicFileExtensions = musicExtBox2.Text
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

        var maxRequestsPerIpPerWindow = _config.MaxRequestsPerIpPerWindow;
        if (FindName("MaxRequestsPerIpBox") is System.Windows.Controls.TextBox maxReqBox2)
        {
            if (!int.TryParse(maxReqBox2.Text.Trim(), out maxRequestsPerIpPerWindow) || maxRequestsPerIpPerWindow < 0)
            {
                ShowSettingsFeedback("Max requests per IP must be 0 or more (0 = disabled).", isError: true);
                return;
            }
        }

        var rateLimitWindowSeconds = _config.RateLimitWindowSeconds;
        if (FindName("RateLimitWindowSecondsBox") is System.Windows.Controls.TextBox rateLimitBox2)
        {
            if (!int.TryParse(rateLimitBox2.Text.Trim(), out rateLimitWindowSeconds) || rateLimitWindowSeconds < 1)
            {
                ShowSettingsFeedback("Rate limit window must be at least 1 second.", isError: true);
                return;
            }
        }

        var validation = _settingsValidationService.Validate(portText);
        if (!validation.IsValid)
        {
            ShowSettingsFeedback(validation.ErrorMessage ?? "?? Invalid settings.", isError: true);
            return;
        }

        var port = validation.ParsedPort ?? _config.Port;

        try
        {
            _isPersistingSettings = true;
            var previousConfig = _config;
            var updatedConfig = _appConfigFactory.CreateForSettingsApply(
                _config,
                port,
                useHttps,
                instanceName,
                _volume,
                _zoom,
                _audioBoost,
                _playbackSpeed,
                _subtitlesEnabled,
                preferredAudioLang,
                preferredSubtitleLang,
                secondarySubtitleLang,
                preferForced,
                playbackEndBehavior,
                playbackHistoryLimit,
                libraryRescanDelayMinutes,
                preferredDisplayIndex,
                startWithWindows,
                useTrayIcon,
                expertMode,
                debugMode,
                updateSourcePath,
                autoUpdateIntervalMinutes,
                musicAudioDeviceId,
                (FindName("AdditionalMoviesPathsEditor") is Controls.PathListEditor moviesEd ? moviesEd.Paths.Where(p => !string.IsNullOrWhiteSpace(p)) : _config.AdditionalMoviesPaths).ToArray(),
                (FindName("AdditionalMusicPathsEditor") is Controls.PathListEditor musicEd ? musicEd.Paths.Where(p => !string.IsNullOrWhiteSpace(p)) : _config.AdditionalMusicPaths).ToArray(),
                enableThumbnailGeneration,
                libraryPageSize,
                ignoredLibraryFolders,
                videoFileExtensions,
                musicFileExtensions,
                maxRequestsPerIpPerWindow,
                rateLimitWindowSeconds,
                (FindName("CredentialsEditor") is Controls.NetworkCredentialsEditor credsEditor
                    ? credsEditor.Entries.Where(e => !string.IsNullOrWhiteSpace(e.Path)).Select(e => new NetworkShareCredential { Path = e.Path.Trim(), Username = e.Username.Trim(), Password = e.Password })
                    : _config.NetworkShareCredentials.AsEnumerable()).ToArray(),
                fullscreenControlsEnabled,
                fullscreenControlsAutoHideDelaySeconds);

            _config = _settingsApplyService.ApplyAndReload(updatedConfig);
            ApplySettingsSideEffects();
            if (previousConfig.FullscreenControlsEnabled != _config.FullscreenControlsEnabled
                || previousConfig.FullscreenControlsAutoHideDelaySeconds != _config.FullscreenControlsAutoHideDelaySeconds)
            {
                _ = ApplyFullscreenControlsSettingsToPlayerAsync(
                    _config.FullscreenControlsEnabled,
                    _config.FullscreenControlsAutoHideDelaySeconds);
            }

            var requiresRestart = SettingsRequireServerRestart(previousConfig, _config);
            if (restartServer)
            {
                ClearRestartNeededCue();
                if (showFeedback)
                    ShowSettingsFeedback("Saving\u2026 restarting server.", isError: false);

                var configSnapshot = _config;
                _ = RestartServerAfterSettingsApplyAsync(configSnapshot);
            }
            else
            {
                if (requiresRestart)
                    ShowRestartNeededCue();
                else if (!_restartNeeded && showFeedback)
                    ShowSettingsFeedback("Settings saved.", isError: false);
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to apply settings", ex);
            ShowSettingsFeedback($"Error: {ex.Message}", isError: true);
        }
        finally
        {
            _isPersistingSettings = false;
        }
    }

    private void ApplySettingsSideEffects()
    {
        ApplyWindowsAutostart(_config.StartWithWindows);
        InitializeTrayIcon();
        if (!_config.UseTrayIcon)
            ShowInTaskbar = true;
        _playbackHistory.Trim(_config.PlaybackHistoryLimit);
        _webServer?.UpdateExpertMode(_config.ExpertMode);
        _webServer?.UpdateDebugMode(_config.DebugMode);
        _musicPlayer.SetDevice(_config.MusicAudioDeviceId);
        _radioPlayer.SetDevice(_config.MusicAudioDeviceId);

        MoviesPathText.Text = _config.AllResolvedMoviesPaths.Length > 0
            ? $"Video paths: {_config.AllResolvedMoviesPaths.Length}"
            : "Video paths: (none)";
        UpdateUpdateReadiness();
        RefreshBothBrowsers();
    }

    private static bool SettingsRequireServerRestart(AppConfig previousConfig, AppConfig currentConfig)
    {
        return previousConfig.Port != currentConfig.Port
            || previousConfig.UseHttps != currentConfig.UseHttps
            || !string.Equals(previousConfig.InstanceName, currentConfig.InstanceName, StringComparison.Ordinal)
            || !previousConfig.AdditionalMoviesPaths.SequenceEqual(currentConfig.AdditionalMoviesPaths, StringComparer.Ordinal)
            || !previousConfig.AdditionalMusicPaths.SequenceEqual(currentConfig.AdditionalMusicPaths, StringComparer.Ordinal)
            || previousConfig.LibraryRescanDelayMinutes != currentConfig.LibraryRescanDelayMinutes
            || previousConfig.EnableThumbnailGeneration != currentConfig.EnableThumbnailGeneration
            || previousConfig.LibraryPageSize != currentConfig.LibraryPageSize
            || !previousConfig.IgnoredLibraryFolders.SequenceEqual(currentConfig.IgnoredLibraryFolders, StringComparer.Ordinal)
            || !previousConfig.VideoFileExtensions.SequenceEqual(currentConfig.VideoFileExtensions, StringComparer.Ordinal)
            || !previousConfig.MusicFileExtensions.SequenceEqual(currentConfig.MusicFileExtensions, StringComparer.Ordinal)
            || previousConfig.MaxRequestsPerIpPerWindow != currentConfig.MaxRequestsPerIpPerWindow
            || previousConfig.RateLimitWindowSeconds != currentConfig.RateLimitWindowSeconds;
    }

    private void ShowRestartNeededCue()
    {
        _restartNeeded = true;
        ShowSettingsFeedback("Settings saved. Restart the server to apply server changes.", isError: true);

        if (FindName("RestartServerBtn") is System.Windows.Controls.Button restartButton)
        {
            restartButton.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xAA, 0x00));
            restartButton.Foreground = System.Windows.Media.Brushes.Black;
        }
    }

    private void ClearRestartNeededCue()
    {
        _restartNeeded = false;

        if (FindName("RestartServerBtn") is System.Windows.Controls.Button restartButton)
        {
            restartButton.Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x33, 0x33, 0x33));
            restartButton.Foreground = System.Windows.Media.Brushes.White;
        }
    }

    private async Task RestartServerAfterSettingsApplyAsync(AppConfig configSnapshot)
    {
        await StartServerPipelineAsync(configSnapshot, isRestart: true);
        await Dispatcher.InvokeAsync(() =>
        {
            if (_webServer is null)
                return;

            ClearRestartNeededCue();
            AppendLog($"Settings applied \u2014 scheme: {_webServer.ActiveScheme}, port: {configSnapshot.Port}");
            Logger.Info($"Settings updated \u2014 Scheme: {_webServer.ActiveScheme}, Port: {configSnapshot.Port}");
            if (string.IsNullOrWhiteSpace(_webServer.StartupWarning))
                ShowSettingsFeedback("Settings saved and server restarted.", isError: false);
            else
                ShowSettingsFeedback("Settings saved, but HTTPS failed and HTTP fallback is active. See Status tab for details.", isError: true);
        });
    }

    private void ShowSettingsFeedback(string message, bool isError)
    {
        SettingsFeedback.Text = message;
        SettingsFeedback.Foreground = isError
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(255, 80, 80))
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0, 212, 170));
        SettingsFeedback.Visibility = Visibility.Visible;
    }

    private void UpdateServerUrlDisplay(string ip, string activeScheme, int port, string? warning)
    {
        var activeUrl = $"{activeScheme}://{ip}:{port}";
        var alternateScheme = activeScheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "http" : "https";
        IpAddressText.Text = activeUrl;
        if (FindName("AlternateUrlText") is System.Windows.Controls.TextBlock alternateUrlText)
            alternateUrlText.Text = $"Alternate: {alternateScheme}://{ip}:{port}    Health: {activeUrl}/health";
        IdleIpText.Text = $"Open  {activeUrl}  on your phone or tablet";

        if (!string.IsNullOrWhiteSpace(warning))
        {
            DiagText.Text = warning;
            DiagText.Visibility = Visibility.Visible;
        }

        try
        {
            _serverUrl = activeUrl;
            var qrSource = CreateQrBitmapSource(activeUrl);
            if (FindName("FullscreenQrImage") is System.Windows.Controls.Image fullscreenQrImage)
                fullscreenQrImage.Source = qrSource;
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to update setup QR image", ex);
        }
    }

    private static BitmapImage CreateQrBitmapSource(string url)
    {
        var pngBytes = WebServer.GenerateQrCodePng(url);
        using var ms = new System.IO.MemoryStream(pngBytes);
        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }


}
