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
    // -- View toggle ---------------------------------------------------------

    private void OnIdleOverlayClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_isVideoMode)
            OnToggleView(this, new RoutedEventArgs());
    }

    private void OnToggleView(object sender, RoutedEventArgs e)
    {
        if (!_isVideoMode)
        {
            if (IsIsolatedVideoActive)
            {
                _ = BringIsolatedVideoToFrontAsync();
                return;
            }

            _ = EnterFullscreenCleanAsync();
            return;
        }

        // Exiting fullscreen.
        _isVideoMode = false;
        _fullscreenWatchdogTimer.Stop();
        _overlayTimer.Stop();
        HideVideoOverlay(immediate: true);

        // Hide the video overlay window
        _videoOverlay?.Hide();

        IdleOverlay.Visibility = Visibility.Collapsed;
        IdleOverlay.IsHitTestVisible = false;
        VideoPanel.Visibility = Visibility.Collapsed;
        AppToolbar.Visibility = Visibility.Visible;
        MainTabs.Visibility = Visibility.Visible;
        CornerWidget.Visibility = Visibility.Visible;
        ToggleViewBtn.Content = "\u25B6  Switch to Video";
        Topmost = false;
        WindowStyle = WindowStyle.SingleBorderWindow;
        WindowState = WindowState.Normal;
        ResizeMode = ResizeMode.CanResize;

        // Move the main window back to where it was before fullscreen.
        if (!double.IsNaN(_windowedLeft))
        {
            Left   = _windowedLeft;
            Top    = _windowedTop;
            Width  = _windowedWidth;
            Height = _windowedHeight;
        }
        if (_currentFilePath is not null && _mediaPlayer.IsPlaying)
            _miniPreviewTimer.Start();
    }

    private async Task EnterFullscreenCleanAsync()
    {
        // Remember windowed position so we can restore it when exiting fullscreen.
        _windowedLeft   = Left;
        _windowedTop    = Top;
        _windowedWidth  = Width;
        _windowedHeight = Height;

        _isVideoMode = true;
        _miniPreviewTimer.Stop();
        MiniPreviewBorder.Visibility = Visibility.Collapsed;
        CornerWidget.Visibility = Visibility.Collapsed;
        MainTabs.Visibility = Visibility.Collapsed;
        AppToolbar.Visibility = Visibility.Collapsed;
        ToggleViewBtn.Content = "\uD83E\uDEB5  Switch to Log";

        // Black cover hides any resize/render flashes for the duration of the
        // fullscreen transition. It is faded out smoothly at the end.
        FlashCover.Opacity = 1;
        FlashCover.Visibility = Visibility.Visible;

        // Show idle QR — VideoPanel stays Collapsed during resize so the LibVLC
        // HWND doesn't exist yet and cannot paint white during the window resize.
        HideVideoOverlay(immediate: true);
        ShowIdleOverlay();

        // Let WPF render the idle overlay before resizing.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        // Resize to fullscreen — VideoPanel is still Collapsed, no HWND yet.
        EnsureFullscreenWindowBounds(force: true);
        _fullscreenWatchdogTimer.Start();

        // Flush so the window is fully painted at its new fullscreen size.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Render);
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        // Create the LibVLC HWND at fullscreen size using Visibility.Hidden:
        // the HWND exists and is measured at the correct dimensions but SW_HIDE
        // keeps it invisible — no white WM_PAINT flash.  Switching to Visible
        // later is just SW_SHOW with no resize, so no flash on first Play either.
        //
        // Guard: if OnMediaPlaying fired during the awaits above and already
        // called HideIdleOverlay() → VideoPanel.Visibility = Visible, do not
        // clobber it back to Hidden or the video will never appear.
        if (VideoPanel.Visibility == Visibility.Visible)
        {
            FadeOutFlashCover();
            return;
        }

        // If media is already playing (e.g. re-entering fullscreen from mini-preview
        // click while a movie is running), OnMediaPlaying won't fire again, so
        // CompleteVideoTransitionAsync will never be called. Reveal the video directly.
        if (_mediaPlayer.IsPlaying)
            HideIdleOverlay();
        else
            VideoPanel.Visibility = Visibility.Hidden;

        // Ensure WPF keyboard focus stays on this window, not on the LibVLC child HWND.
        // Without this, PreviewKeyDown (ESC) and overlay click events stop firing after
        // switching away from the window and back into fullscreen.
        Focus();

        // Show and position the video overlay window
        if (_videoOverlay != null)
        {
            _videoOverlay.UpdatePosition(this);
            _videoOverlay.Show();
        }

        FadeOutFlashCover();

        // Show banner if media is already playing (delayed slightly to ensure overlay is ready)
        if (_mediaPlayer.IsPlaying)
        {
            await Dispatcher.InvokeAsync(() => ShowBanner(), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        if (IsIsolatedVideoActive)
            await BringIsolatedVideoToFrontAsync();
    }

    private void FadeOutFlashCover()
    {
        var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(600))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase
                { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
        };
        fade.Completed += (_, _) => FlashCover.Visibility = Visibility.Collapsed;
        FlashCover.BeginAnimation(OpacityProperty, fade);
    }

    private System.Windows.Forms.Screen GetPreferredFullscreenScreen()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var screenIndex = _config.PreferredDisplayIndex;
        if (screens.Length == 0)
            throw new InvalidOperationException("No display detected.");

        return screenIndex >= 0 && screenIndex < screens.Length
            ? screens[screenIndex]
            : System.Windows.Forms.Screen.PrimaryScreen ?? screens[0];
    }

    private void RefreshCurrentDisplayText()
    {
        // no-op: display info is now shown in the WebUI Desktop settings
    }

    private bool EnsureFullscreenWindowBounds(bool force = false)
    {
        if (!_isVideoMode)
            return false;

        var diagnostics = GetDisplayDiagnosticsCore();
        var needsRepair = force || diagnostics.NeedsFullscreenRepair;

        if (!needsRepair)
            return false;

        var targetScreen = GetPreferredFullscreenScreen();
        var physBounds = targetScreen.Bounds;

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        WindowState = WindowState.Normal;

        // Set position and size atomically in physical pixels via Win32 SetWindowPos.
        // Setting WPF Left/Top then Width/Height separately triggers a PerMonitorV2
        // DPI-change event between the two writes, causing WPF to rescale the old
        // dimensions before the new ones are applied — resulting in a visible oversized
        // flash for ~3 seconds until the watchdog corrects it.  A single SetWindowPos
        // call moves and resizes in one message with no intermediate state.
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        NativeMethods.SetWindowBoundsPhysical(
            hwnd,
            physBounds.Left,
            physBounds.Top,
            physBounds.Width,
            physBounds.Height);

        // Update overlay position to match
        _videoOverlay?.UpdatePosition(this);

        if (!force)
        {
            Logger.Info($"Fullscreen watchdog repaired bounds. Target={physBounds.Left},{physBounds.Top},{physBounds.Width}x{physBounds.Height}px; Current={diagnostics.WindowLeft},{diagnostics.WindowTop},{diagnostics.WindowWidth}x{diagnostics.WindowHeight}px");
            AppendLog("Fullscreen watchdog repaired window bounds.");
        }

        return true;
    }

    private DisplayDiagnostics GetDisplayDiagnostics()
    {
        DisplayDiagnostics diagnostics = new();
        Dispatcher.Invoke(() => diagnostics = GetDisplayDiagnosticsCore());
        return diagnostics;
    }

    private DisplayDiagnostics GetDisplayDiagnosticsCore()
    {
        var screens = System.Windows.Forms.Screen.AllScreens;
        var selectedIndex = _config.PreferredDisplayIndex;
        var targetScreen = GetPreferredFullscreenScreen();
        var targetIndex = Array.IndexOf(screens, targetScreen);
        var targetBounds = targetScreen.Bounds;
        var source = PresentationSource.FromVisual(this);
        var dpiScaleX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1;
        var dpiScaleY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1;

        var topLeftPx = PointToScreen(new System.Windows.Point(0, 0));
        var bottomRightPx = PointToScreen(new System.Windows.Point(Math.Max(0, ActualWidth), Math.Max(0, ActualHeight)));
        var currentWidthPx = Math.Max(0, bottomRightPx.X - topLeftPx.X);
        var currentHeightPx = Math.Max(0, bottomRightPx.Y - topLeftPx.Y);

        var windowLeftPx = (int)Math.Round(topLeftPx.X);
        var windowTopPx = (int)Math.Round(topLeftPx.Y);
        var windowWidthPx = (int)Math.Round(currentWidthPx);
        var windowHeightPx = (int)Math.Round(currentHeightPx);

        var needsRepair = FullscreenBoundsEvaluator.NeedsRepair(
            _isVideoMode,
            WindowStyle.ToString(),
            ResizeMode.ToString(),
            WindowState.ToString(),
            Topmost,
            windowLeftPx,
            windowTopPx,
            windowWidthPx,
            windowHeightPx,
            targetBounds.Left,
            targetBounds.Top,
            targetBounds.Width,
            targetBounds.Height);

        return new DisplayDiagnostics
        {
            IsVideoMode = _isVideoMode,
            PreferredDisplayIndex = selectedIndex,
            TargetDisplayIndex = targetIndex,
            TargetDisplayName = targetScreen.DeviceName,
            TargetLeft = targetBounds.Left,
            TargetTop = targetBounds.Top,
            TargetWidth = targetBounds.Width,
            TargetHeight = targetBounds.Height,
            WindowState = WindowState.ToString(),
            WindowStyle = WindowStyle.ToString(),
            ResizeMode = ResizeMode.ToString(),
            Topmost = Topmost,
            WindowLeft = windowLeftPx,
            WindowTop = windowTopPx,
            WindowWidth = windowWidthPx,
            WindowHeight = windowHeightPx,
            CurrentFilePath = _currentFilePath ?? string.Empty,
            CurrentTitle = _currentFilePath != null ? Path.GetFileNameWithoutExtension(_currentFilePath) : "",
            Zoom = Math.Round(_zoom, 3),
            Brightness = Math.Round(_brightness, 3),
            Saturation = Math.Round(_saturation, 3),
            VideoSurfaceWidth = Math.Round(VideoPanel.ActualWidth, 1),
            VideoSurfaceHeight = Math.Round(VideoPanel.ActualHeight, 1),
            VideoPlayerActualWidth = Math.Round(VideoPlayer.ActualWidth, 1),
            VideoPlayerActualHeight = Math.Round(VideoPlayer.ActualHeight, 1),
            DpiScaleX = Math.Round(dpiScaleX, 3),
            DpiScaleY = Math.Round(dpiScaleY, 3),
            NeedsFullscreenRepair = needsRepair,
            Displays = screens.Select((screen, index) => new DisplayInfo
            {
                Index = index,
                Name = screen.DeviceName,
                IsPrimary = screen.Primary,
                Left = screen.Bounds.Left,
                Top = screen.Bounds.Top,
                Width = screen.Bounds.Width,
                Height = screen.Bounds.Height,
                WorkingLeft = screen.WorkingArea.Left,
                WorkingTop = screen.WorkingArea.Top,
                WorkingWidth = screen.WorkingArea.Width,
                WorkingHeight = screen.WorkingArea.Height
            }).ToArray(),
            CodecInfo = _codecInfo,
            ForceSwAudio = _forceSwAudio
        };
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape && _isVideoMode)
        {
            OnToggleView(this, new RoutedEventArgs());
            e.Handled = true;
        }
        if (e.Key == System.Windows.Input.Key.LeftShift || e.Key == System.Windows.Input.Key.RightShift)
            if (FindName("ShowExtendedLogBtn") is System.Windows.Controls.Button logBtn)
                logBtn.Visibility = Visibility.Visible;
    }

    private void OnWindowPreviewKeyUp(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.LeftShift || e.Key == System.Windows.Input.Key.RightShift)
            if (FindName("ShowExtendedLogBtn") is System.Windows.Controls.Button logBtn)
                logBtn.Visibility = Visibility.Collapsed;
    }
    // -- Overlay auto-hide ----------------------------------------------------

    private void OnVideoMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        var pos = e.GetPosition(VideoPanel);
        if (pos.Y <= 80)
            ShowVideoOverlay();
    }

    private void OnVideoTopHotZoneMouseEnter(object sender, System.Windows.Input.MouseEventArgs e) =>
        ShowVideoOverlay();

    private void ShowVideoOverlay()
    {
        if (!_isVideoMode || _currentFilePath is null)
            return;

        VideoOverlayToolbar.Visibility = Visibility.Visible;
        VideoOverlayToolbar.IsHitTestVisible = true;
        VideoOverlayToolbar.BeginAnimation(OpacityProperty,
            new DoubleAnimation(1, TimeSpan.FromMilliseconds(180)));
        _overlayTimer.Stop();
        _overlayTimer.Start();
    }

    private void HideVideoOverlay(bool immediate = false)
    {
        _overlayTimer.Stop();
        VideoOverlayToolbar.IsHitTestVisible = false;

        if (immediate)
        {
            VideoOverlayToolbar.BeginAnimation(OpacityProperty, null);
            VideoOverlayToolbar.Opacity = 0;
            VideoOverlayToolbar.Visibility = Visibility.Collapsed;
            return;
        }

        var animation = new DoubleAnimation(0, TimeSpan.FromMilliseconds(350));
        animation.Completed += (_, _) => VideoOverlayToolbar.Visibility = Visibility.Collapsed;
        VideoOverlayToolbar.BeginAnimation(OpacityProperty, animation);
    }


}
