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
    // -- Log / diagnostics

    private LogViewerHelper.LogLevel _logFilter = LogViewerHelper.LogLevel.Info;

    /// <summary>Stores all log entries so we can re-render when the filter changes.</summary>
    private readonly List<(LogViewerHelper.LogLevel level, string rawLine)> _logEntries = [];

    private void OnLogFilterClick(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;

        _logFilter = btn.Tag switch
        {
            "Error"  => LogViewerHelper.LogLevel.Error,
            "Warn"   => LogViewerHelper.LogLevel.Warn,
            "Info"   => LogViewerHelper.LogLevel.Info,
            "Detail" => LogViewerHelper.LogLevel.Detail,
            _        => LogViewerHelper.LogLevel.All,
        };

        UpdateFilterButtonStyles();
        RebuildLog();
    }

    private void OnClearLog(object sender, RoutedEventArgs e)
    {
        _logEntries.Clear();
        Logger.Clear();
        LogRichBox.Document.Blocks.Clear();
    }

    private void UpdateFilterButtonStyles()
    {
        var activeTag = _logFilter switch
        {
            LogViewerHelper.LogLevel.Error  => "Error",
            LogViewerHelper.LogLevel.Warn   => "Warn",
            LogViewerHelper.LogLevel.Info   => "Info",
            LogViewerHelper.LogLevel.Detail => "Detail",
            _                               => "All",
        };

        foreach (var btn in new[] { LogFilterError, LogFilterWarn, LogFilterInfo, LogFilterDetail, LogFilterAll })
        {
            bool active = btn.Tag as string == activeTag;
            var hex = LevelAccentHex(btn.Tag as string ?? "");
            var wColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
            btn.Foreground = active
                ? new System.Windows.Media.SolidColorBrush(wColor)
                : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x77, 0x88, 0x99));
            btn.FontWeight = active ? FontWeights.Bold : FontWeights.Normal;
        }
    }

    private static string LevelAccentHex(string tag) => tag switch
    {
        "Error"  => "#FF6B6B",
        "Warn"   => "#FFAA55",
        "Info"   => "#63CFFF",
        "Detail" => "#AAAACC",
        _        => "#CCCCEE",
    };

    private void RebuildLog()
    {
        LogRichBox.Document.Blocks.Clear();
        foreach (var (level, rawLine) in _logEntries)
        {
            if (level <= _logFilter)
                LogRichBox.Document.Blocks.Add(LogViewerHelper.BuildParagraph(rawLine));
        }
        LogScroller.ScrollToBottom();
    }

    // Kept for compatibility: loads the log file on initial tab open
    private void OnRefreshLog(object sender, RoutedEventArgs e)
    {
        try
        {
            var logFile = AppPaths.LogFile;
            if (!File.Exists(logFile)) return;

            var lines = File.ReadAllLines(logFile);
            _logEntries.Clear();
            LogRichBox.Document.Blocks.Clear();

            foreach (var line in lines)
            {
                var level = LogViewerHelper.GetLineLevel(line);
                _logEntries.Add((level, line));
                if (level <= _logFilter)
                    LogRichBox.Document.Blocks.Add(LogViewerHelper.BuildParagraph(line));
            }

            UpdateFilterButtonStyles();
            LogScroller.ScrollToBottom();
        }
        catch (Exception ex)
        {
            AppendLog(LogViewerHelper.LogLevel.Error, "General", $"Could not read log: {ex.Message}");
        }
    }

    private void OnMiniPreviewClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (!_isVideoMode)
            OnToggleView(this, new RoutedEventArgs());
    }

    private void UpdateMiniPreview()
    {
        if (_isVideoMode || !_mediaPlayer.IsPlaying)
        {
            _miniPreviewTimer.Stop();
            MiniPreviewBorder.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            if (!_mediaPlayer.TakeSnapshot(0, _miniPreviewSnapshotPath, 0, 0))
                return;

            if (!File.Exists(_miniPreviewSnapshotPath))
                return;

            var bitmap = new System.Windows.Media.Imaging.BitmapImage();
            bitmap.BeginInit();
            bitmap.UriSource = new Uri(_miniPreviewSnapshotPath, UriKind.Absolute);
            bitmap.CacheOption = System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = System.Windows.Media.Imaging.BitmapCreateOptions.IgnoreImageCache;
            bitmap.EndInit();
            bitmap.Freeze();

            MiniPreviewImage.Source = bitmap;
            MiniPreviewBorder.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            Logger.Error("Mini preview update failed", ex);
        }
    }

    private void OnStopServer(object sender, RoutedEventArgs e)
    {
        _webServer?.Stop();
        _broadcaster?.Stop();
        _dlna?.Stop();
        _musicPlayer.Stop();
        _radioPlayer.Stop();
        StopMovie();
        _serverReady = false;
        ServerStatusText.Text = "Server stopped";
        UpdateServerReadiness(isReady: false, "Server: stopped");
        UpdateLibraryReadiness("Library: unavailable until server starts", isReady: false, isBusy: false);
        AppendLog("Server stopped.");
        System.Windows.Application.Current.Shutdown();
    }

    private void OnRestartServer(object sender, RoutedEventArgs e)
    {
        SaveSettingsFromUi(restartServer: true, showFeedback: true);
    }


    private void OnSettingsCat(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn) return;
        var tag = btn.Tag?.ToString() ?? "";

        // Hide all panels
        foreach (var name in new[] { "PanelLibrary", "PanelServer", "PanelPlayback", "PanelTracks", "PanelDisplay", "PanelStartup", "PanelAdvanced" })
            if (FindName(name) is System.Windows.UIElement el)
                el.Visibility = Visibility.Collapsed;

        // Show selected panel
        if (FindName("Panel" + tag) is System.Windows.UIElement panel)
            panel.Visibility = Visibility.Visible;

        // Update sidebar highlight
        foreach (var name in new[] { "SettingsCatLibrary", "SettingsCatServer", "SettingsCatPlayback", "SettingsCatTracks", "SettingsCatDisplay", "SettingsCatStartup", "SettingsCatAdvanced" })
        {
            if (FindName(name) is System.Windows.Controls.Button catBtn)
            {
                var isActive = catBtn == btn;
                catBtn.Background = isActive
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1a, 0x2a, 0x3a))
                    : System.Windows.Media.Brushes.Transparent;
                catBtn.Foreground = isActive
                    ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xE9, 0x45, 0x60))
                    : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xAA, 0xAA, 0xAA));
            }
        }

    }



}
