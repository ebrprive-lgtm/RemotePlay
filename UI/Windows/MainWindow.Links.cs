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
    private CancellationTokenSource? _brokenLinkScanCts;
    private ObservableCollection<BrokenScanEntry>? _brokenLinkScanResults;
    private bool _isBrokenLinkAutoFixing;
    private bool _brokenLinkScanCompleted;

    // ── Library Links tab ────────────────────────────────────────────────────


    // ══════════════════════════════════════════════════════════════════
    //  LINKS TAB — dual file browser
    // ══════════════════════════════════════════════════════════════════

    /// <summary>Represents one row in either file browser.</summary>
    private enum BrowserIndexState { Normal, InIndex, NotInIndex }

    private sealed record BrowserEntry(
        string  DisplayName,    // shown in the list
        string  FullPath,       // absolute path on disk
        bool    IsGoUp,         // true for the ".." entry
        bool    IsDirectory,    // true for folder rows
        bool    IsLink,         // true for .rplink files (right browser)
        string  TargetFolder,   // right browser: directory of the resolved target (empty for folders/go-up)
        bool    IsBroken,       // right browser: true when the target file no longer exists
        bool    IsFolderLink = false,     // right browser: link that targets a directory
        string  FullTargetPath = "",      // right browser: fully resolved target path (raw, may not exist)
        BrowserIndexState IndexState = BrowserIndexState.Normal)   // set by Check Index command
    {
        public string TypeLabel    => IsGoUp ? "" : IsFolderLink ? "folder link" : IsDirectory ? "folder" : IsLink ? "link" : "Movie";
        // Exposed as string so XAML DataTriggers can bind without needing the private enum type.
        public string IndexStateLabel => IndexState.ToString();
        /// <summary>The display path for the Target column: for file links shows full target path including filename;
        /// for folder links shows the target folder path.</summary>
        public string TargetDisplay => !IsLink ? string.Empty
            : FullTargetPath;  // includes filename since FullTargetPath is the raw resolved target
        // Tooltip shown on hover for link rows: shows resolved path with existence indicator
        public string TargetTooltip => !IsLink ? string.Empty
            : IsBroken
                ? $"❌  Target not found:\n{FullTargetPath}"
                : $"✅  {FullTargetPath}";
    }

    private string _leftDir  = string.Empty;
    private string _rightDir = string.Empty;

    /// <summary>Switches to the Links tab and pre-fills the left browser at the folder
    /// that contains <paramref name="targetPath"/>, with that file highlighted.</summary>
    private void NavigateToLinksTab(string targetPath)
    {
        if (MainTabs.Items.Count > 2)
            MainTabs.SelectedIndex = 2;

        var dir = Path.GetDirectoryName(targetPath);
        if (dir is not null && Directory.Exists(dir))
            PopulateLeftBrowser(dir);
    }

    internal void HandleExternalCommandArgs(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
            return;

        Logger.Info("ExternalCommand", "Args: " + string.Join(" | ", args));

        if (args.Count == 1 && args[0] == RemotePlayCommandPipe.FullscreenPlayerNextArgument)
        {
            PlayAdjacent(1);
            return;
        }

        if (args.Count == 1 && args[0] == RemotePlayCommandPipe.FullscreenPlayerPreviousArgument)
        {
            PlayAdjacent(-1);
            return;
        }

        if (args.Count == 1 && args[0] == RemotePlayCommandPipe.FullscreenPlayerEscapeArgument)
        {
            _ = ReturnToFullscreenQrAfterIsolatedPlayerEscapeAsync();
            return;
        }

        RestoreWindowForPlayback();

        if (TryGetCommandArgument(args, "--create-link", out var createLinkTarget))
        {
            NavigateToLinksTab(createLinkTarget);
            return;
        }

        if (TryGetCommandArgument(args, "--rplink-play", out var rplinkToPlay))
        {
            HandleRplinkPlay(rplinkToPlay);
            return;
        }

        if (TryGetCommandArgument(args, "--rplink-goto", out var rplinkToNavigate))
        {
            HandleRplinkGoToInApp(rplinkToNavigate);
            return;
        }

        if (TryGetCommandArgument(args, "--rplink-explorer", out var rplinkToReveal))
        {
            HandleRplinkOpenInExplorer(rplinkToReveal);
            return;
        }

        if (args.Count == 1 && RplinkHelper.IsRplinkFile(args[0]))
            HandleRplinkPlay(args[0]);
    }

    private static bool TryGetCommandArgument(IReadOnlyList<string> args, string command, [NotNullWhen(true)] out string? value)
    {
        for (var index = 0; index < args.Count; index++)
        {
            if (!string.Equals(args[index], command, StringComparison.OrdinalIgnoreCase))
                continue;

            if (index + 1 < args.Count && !string.IsNullOrWhiteSpace(args[index + 1]))
            {
                value = NormalizeExternalPathArg(args[index + 1]);
                return true;
            }

            break;
        }

        value = null;
        return false;
    }

    private static string NormalizeExternalPathArg(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;

        return value.Trim().Trim('"');
    }

    private void HandleRplinkPlay(string rplinkPath)
    {
        if (!TryResolveRplinkTarget(rplinkPath, out var targetPath, out var isFolder))
        {
            Logger.Warning("ExternalCommand", $"Play ignored: could not resolve rplink '{rplinkPath}'.");
            return;
        }

        NavigateToTargetInApp(targetPath, isFolder);

        var rplinkFolder = ResolveRplinkContainerFolder(rplinkPath);
        if (!string.IsNullOrWhiteSpace(rplinkFolder))
            NavigateWebUiToFolder(rplinkFolder);

        if (isFolder)
        {
            Logger.Info("ExternalCommand", $"Play requested on folder link '{rplinkPath}'. Navigated in-app only to '{targetPath}'.");
            AppendLog($"Play skipped: '{Path.GetFileNameWithoutExtension(rplinkPath)}' is a folder link.");
            return;
        }

        if (!File.Exists(targetPath))
        {
            if (!TryFindVideoTargetByFileName(targetPath, out var recoveredTargetPath))
            {
                Logger.Warning("ExternalCommand", $"Play ignored: target file not found '{targetPath}'.");
                return;
            }

            Logger.Info("ExternalCommand", $"Recovered missing play target '{targetPath}' => '{recoveredTargetPath}'.");
            targetPath = recoveredTargetPath;
        }

        PlayMovie(targetPath);
    }

    private bool TryFindVideoTargetByFileName(string missingTargetPath, [NotNullWhen(true)] out string? resolvedTargetPath)
    {
        resolvedTargetPath = null;

        var fileName = Path.GetFileName(missingTargetPath);
        if (string.IsNullOrWhiteSpace(fileName))
            return false;

        foreach (var libraryRoot in _config.AllResolvedMoviesPaths)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot) || !Directory.Exists(libraryRoot))
                continue;

            try
            {
                var match = Directory
                    .EnumerateFiles(libraryRoot, fileName, SearchOption.AllDirectories)
                    .FirstOrDefault(path => VideoExtensions.Contains(Path.GetExtension(path)));

                if (string.IsNullOrWhiteSpace(match))
                    continue;

                resolvedTargetPath = match;
                return true;
            }
            catch
            {
                // Continue searching in other library roots.
            }
        }

        return false;
    }

    private void HandleRplinkGoToInApp(string rplinkPath)
    {
        if (!TryResolveRplinkTarget(rplinkPath, out var targetPath, out var isFolder))
        {
            Logger.Warning("ExternalCommand", $"GoTo ignored: could not resolve rplink '{rplinkPath}'.");
            return;
        }

        NavigateToTargetInApp(targetPath, isFolder);

        var rplinkFolder = ResolveRplinkContainerFolder(rplinkPath);
        if (!string.IsNullOrWhiteSpace(rplinkFolder))
            NavigateWebUiToFolder(rplinkFolder);
    }

    private string? ResolveRplinkContainerFolder(string rplinkPath)
    {
        var resolvedRplinkPath = NormalizeExternalPathArg(rplinkPath);
        if (TryResolveMappedDrivePath(resolvedRplinkPath, out var mappedRplinkPath))
            resolvedRplinkPath = mappedRplinkPath;

        resolvedRplinkPath = ResolveAccessibleRplinkPath(resolvedRplinkPath);
        return Path.GetDirectoryName(resolvedRplinkPath);
    }

    private void NavigateWebUiToTarget(string targetPath, bool isFolder)
    {
        var folder = isFolder ? targetPath : Path.GetDirectoryName(targetPath);
        if (string.IsNullOrWhiteSpace(folder))
            return;

        NavigateWebUiToFolder(folder);
    }

    private void NavigateWebUiToFolder(string folder)
    {
        var existingFolder = FindNearestExistingDirectory(folder) ?? folder;
        _pendingWebUiNavigateFolder = existingFolder;
        _pendingWebUiNavigateId++;
        Logger.Info("ExternalCommand", $"Queued Web UI navigation #{_pendingWebUiNavigateId} to '{existingFolder}'.");
    }

    private static string BuildVideoWebUiRoute(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);

        var normalized = folderPath.Replace('/', '\\').TrimEnd('\\');
        if (string.IsNullOrWhiteSpace(normalized))
            return "/video";

        var parts = normalized.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var friendly = string.Join('/', parts.TakeLast(3).Select(Uri.EscapeDataString));
        var encoded = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(normalized))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

        return string.IsNullOrWhiteSpace(friendly)
            ? $"/video/{encoded}"
            : $"/video/{friendly}/{encoded}";
    }

    private void NavigateToTargetInApp(string targetPath, bool isFolder)
    {
        if (MainTabs.Items.Count > 0)
            MainTabs.SelectedIndex = 0;

        var folder = isFolder
            ? targetPath
            : Path.GetDirectoryName(targetPath);

        if (string.IsNullOrWhiteSpace(folder))
            return;

        var existingFolder = FindNearestExistingDirectory(folder);
        if (string.IsNullOrWhiteSpace(existingFolder))
        {
            Logger.Warning("ExternalCommand", $"GoTo: no existing parent folder found for '{folder}'.");
            return;
        }

        _leftDir = existingFolder;
        _rightDir = existingFolder;

        if (MainTabs.Items.Count > 2)
        {
            PopulateLeftBrowser(existingFolder);
            PopulateRightBrowser(existingFolder);
        }
    }

    private void HandleRplinkOpenInExplorer(string rplinkPath)
    {
        if (!TryResolveRplinkTarget(rplinkPath, out var targetPath, out var isFolder))
        {
            Logger.Warning("ExternalCommand", $"ExplorerTo ignored: could not resolve rplink '{rplinkPath}'.");
            return;
        }

        var existingFolder = FindNearestExistingDirectory(isFolder ? targetPath : Path.GetDirectoryName(targetPath));
        if (string.IsNullOrWhiteSpace(existingFolder))
        {
            Logger.Warning("ExternalCommand", $"ExplorerTo ignored: no existing parent folder for target '{targetPath}'.");
            return;
        }

        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = (!isFolder && File.Exists(targetPath))
                ? $"/select,\"{targetPath}\""
                : $"\"{existingFolder}\"",
            UseShellExecute = true
        });
    }

    private bool TryResolveRplinkTarget(string rplinkPath, [NotNullWhen(true)] out string? targetPath, out bool isFolder)
    {
        targetPath = null;
        isFolder = false;

        rplinkPath = NormalizeExternalPathArg(rplinkPath);

        if (TryResolveMappedDrivePath(rplinkPath, out var mappedResolvedPath))
            rplinkPath = mappedResolvedPath;

        rplinkPath = ResolveAccessibleRplinkPath(rplinkPath);

        if (!File.Exists(rplinkPath))
        {
            Logger.Warning("ExternalCommand", $"Resolve failed: rplink file not found or inaccessible '{rplinkPath}'.");
            return false;
        }

        if (!RplinkHelper.IsRplinkFile(rplinkPath))
        {
            Logger.Warning("ExternalCommand", $"Resolve failed: not an .rplink file '{rplinkPath}'.");
            return false;
        }

        targetPath = RplinkHelper.TryReadTargetRaw(rplinkPath);
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            Logger.Warning("ExternalCommand", $"Resolve failed: could not read target from '{rplinkPath}'.");
            return false;
        }

        targetPath = NormalizeExternalPathArg(targetPath);
        if (TryResolveMappedDrivePath(targetPath, out var mappedTargetPath))
            targetPath = mappedTargetPath;

        targetPath = ResolveAccessibleTargetPath(targetPath);

        var targetExistsAsFile = File.Exists(targetPath);
        isFolder = Directory.Exists(targetPath)
            || (!targetExistsAsFile && string.IsNullOrEmpty(Path.GetExtension(targetPath)));

        return true;
    }

    private string ResolveAccessibleRplinkPath(string rplinkPath)
    {
        if (File.Exists(rplinkPath))
            return rplinkPath;

        var root = Path.GetPathRoot(rplinkPath);
        if (string.IsNullOrWhiteSpace(root))
            return rplinkPath;

        var relative = rplinkPath[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relative))
            return rplinkPath;

        foreach (var libraryRoot in _config.AllResolvedMoviesPaths)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot))
                continue;

            try
            {
                var candidate = Path.Combine(libraryRoot, relative);
                if (!File.Exists(candidate))
                    continue;

                Logger.Info("ExternalCommand", $"Resolved inaccessible rplink path '{rplinkPath}' via library root to '{candidate}'.");
                return candidate;
            }
            catch
            {
                // Keep trying other configured roots.
            }
        }

        return rplinkPath;
    }

    private string ResolveAccessibleTargetPath(string targetPath) =>
        ResolveAccessibleTargetPath(targetPath, _config.AllResolvedMoviesPaths);

    private static string ResolveAccessibleTargetPath(string targetPath, IReadOnlyList<string> libraryRoots)
    {
        if (File.Exists(targetPath) || Directory.Exists(targetPath))
            return targetPath;

        var root = Path.GetPathRoot(targetPath);
        if (string.IsNullOrWhiteSpace(root))
            return targetPath;

        var relative = targetPath[root.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(relative))
            return targetPath;

        foreach (var libraryRoot in libraryRoots)
        {
            if (string.IsNullOrWhiteSpace(libraryRoot))
                continue;

            try
            {
                var candidate = Path.Combine(libraryRoot, relative);
                if (!File.Exists(candidate) && !Directory.Exists(candidate))
                {
                    if (!RplinkHelper.TryResolveDecadeTargetPath(candidate, out var decadeCandidate, out _))
                        continue;

                    candidate = decadeCandidate;
                }

                Logger.Info("ExternalCommand", $"Resolved inaccessible target path '{targetPath}' via library root to '{candidate}'.");
                return candidate;
            }
            catch
            {
                // Keep trying other configured roots.
            }
        }

        return targetPath;
    }

    private static bool TryResolveMappedDrivePath(string path, [NotNullWhen(true)] out string? resolvedPath)
    {
        resolvedPath = null;
        if (string.IsNullOrWhiteSpace(path) || path.Length < 3 || path[1] != ':' || path[2] != '\\')
            return false;

        var drive = path[..2];
        var remoteName = new System.Text.StringBuilder(512);
        var capacity = remoteName.Capacity;
        var result = WNetGetConnection(drive, remoteName, ref capacity);
        if (result != 0 || remoteName.Length == 0)
            return false;

        var suffix = path[2..].TrimStart('\\');
        resolvedPath = Path.Combine(remoteName.ToString(), suffix);
        return true;
    }

    [DllImport("mpr.dll", CharSet = CharSet.Unicode)]
    private static extern int WNetGetConnection(string localName, System.Text.StringBuilder remoteName, ref int length);

    private static string? FindNearestExistingDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return null;

        var current = NormalizeExternalPathArg(path);
        while (!string.IsNullOrWhiteSpace(current))
        {
            if (Directory.Exists(current))
                return current;

            current = Path.GetDirectoryName(current);
        }

        return null;
    }

    private void OnMainTabsSelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (MainTabs.SelectedIndex == 2)
            RefreshBothBrowsers();
    }

    private void RefreshBothBrowsers()
    {
        var root = _config.ResolvedMoviesPath;

        // Seed from persisted config on first open; fall back to library root.
        if (string.IsNullOrWhiteSpace(_leftDir))
            _leftDir  = Directory.Exists(_config.LinkBrowserLeftDir)  ? _config.LinkBrowserLeftDir  : root;
        if (string.IsNullOrWhiteSpace(_rightDir))
            _rightDir = Directory.Exists(_config.LinkBrowserRightDir) ? _config.LinkBrowserRightDir : root;

        if (!Directory.Exists(_leftDir))  _leftDir  = root;
        if (!Directory.Exists(_rightDir)) _rightDir = root;

        if (!Directory.Exists(_leftDir) || !Directory.Exists(_rightDir))
        {
            LeftBrowser.ItemsSource  = Array.Empty<BrowserEntry>();
            RightBrowser.ItemsSource = Array.Empty<BrowserEntry>();
            return;
        }

        PopulateLeftBrowser(_leftDir);
        PopulateRightBrowser(_rightDir);
        UpdateStaleLinkBadge();
    }

    /// <summary>Updates the stale-link warning badge in the toolbar based on the background scan result.</summary>
    private void UpdateStaleLinkBadge()
    {
        var count = _webServer?.LibraryStatus.StaleLinkCount ?? 0;
        if (count > 0)
        {
            StaleLinkBadge.Text       = $"⚠️  {count} broken link{(count == 1 ? "" : "s")} detected";
            StaleLinkBadge.Visibility = Visibility.Visible;
        }
        else
        {
            StaleLinkBadge.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshStaleLinkBadgeAsync()
    {
        var webServer = _webServer;
        if (webServer is null)
        {
            UpdateStaleLinkBadge();
            return;
        }

        try
        {
            await Task.Run(webServer.RefreshStaleLinkCount);
            if (!Dispatcher.HasShutdownStarted && ReferenceEquals(_webServer, webServer))
                UpdateStaleLinkBadge();
        }
        catch (Exception ex)
        {
            Logger.Error("Failed to refresh the broken-link count", ex);
        }
    }

    /// <summary>Persists both browser directories into config so they survive app restart.</summary>
    private void SaveBrowserDirs()
    {
        var updated = AppConfig.WithBrowserDirs(_config, _leftDir, _rightDir);
        _config = updated;
        _appConfigService.Save(updated);
    }

    /// <summary>Breadcrumb data item — bound to the breadcrumb <c>ItemsControl</c> in XAML.</summary>
    private sealed record BreadcrumbItem(string Name, string Dir);

    /// <summary>Updates the breadcrumb <c>ItemsControl</c> for a browser pane to reflect <paramref name="dir"/>.</summary>
    private void UpdateBreadcrumbs(System.Windows.Controls.ItemsControl control, string dir)
    {
        var root = _config.ResolvedMoviesPath;
        if (!Directory.Exists(dir) || !Directory.Exists(root))
        {
            control.ItemsSource = Array.Empty<BreadcrumbItem>();
            return;
        }

        // Build ordered list of (name, absolutePath) segments from root down to dir.
        var normRoot   = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normTarget = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        var crumbs = new List<BreadcrumbItem>
        {
            new(Path.GetFileName(normRoot), normRoot)
        };

        var relative = Path.GetRelativePath(normRoot, normTarget);
        if (relative != ".")
        {
            var current = normRoot;
            foreach (var part in relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, part);
                crumbs.Add(new(part, current));
            }
        }

        control.ItemsSource = crumbs;
    }
    // Optimization: Move this to a class field if it doesn't change during runtime 
    // to avoid re-allocating the HashSet on every navigation.
    private HashSet<string> _videoExtensions = new(StringComparer.OrdinalIgnoreCase);
    private bool _videoExtensionsInitialized;

    private void PopulateLeftBrowser(string dir)
    {
        _leftDir = dir;
        UpdateBreadcrumbs(LeftBreadcrumbs, dir);
        SaveBrowserDirs();

        LeftBrowser.ItemsSource = PopulateDirectoryEntries(dir);
    }

    private void PopulateRightBrowser(string dir)
    {
        _rightDir = dir;
        UpdateBreadcrumbs(RightBreadcrumbs, dir);
        SaveBrowserDirs();

        RightBrowser.ItemsSource = PopulateDirectoryEntries(dir);
    }

    private IEnumerable<BrowserEntry> PopulateDirectoryEntries(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return Array.Empty<BrowserEntry>();
        }

        var root = _config.ResolvedMoviesPath;

        // Optimization: Logic simplified and shared
        if (!_videoExtensionsInitialized)
        {
            _videoExtensions = _config.EffectiveVideoFileExtensions
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _videoExtensionsInitialized = true;
        }

        var entries = new List<BrowserEntry>();

        // 1. ".." entry
        if (!string.Equals(dir, root, StringComparison.OrdinalIgnoreCase))
        {
            entries.Add(new BrowserEntry("..", Path.GetDirectoryName(dir) ?? root,
                IsGoUp: true, IsDirectory: true, IsLink: false, TargetFolder: "", IsBroken: false));
        }

        // 2. Sub-folders
        foreach (var d in Directory.EnumerateDirectories(dir).OrderBy(x => x))
        {
            entries.Add(new BrowserEntry(Path.GetFileName(d), d,
                IsGoUp: false, IsDirectory: true, IsLink: false, TargetFolder: "", IsBroken: false));
        }

        // 3. .rplink files
        var rplinkFiles = Directory.EnumerateFiles(dir, "*" + RplinkHelper.Extension).OrderBy(x => x);
        foreach (var f in rplinkFiles)
        {
            var target = TryGetExistingLinkTargetPath(f);
            var rawTarget = RplinkHelper.TryReadTargetRaw(f) ?? string.Empty;
            var isFolderLink = RplinkHelper.IsTargetFolder(f);

            entries.Add(new BrowserEntry(
                Path.GetFileNameWithoutExtension(f),
                f,
                IsGoUp: false,
                IsDirectory: isFolderLink,
                IsLink: true,
                TargetFolder: target is not null ? (isFolderLink ? target : Path.GetDirectoryName(target) ?? string.Empty) : string.Empty,
                IsBroken: string.IsNullOrWhiteSpace(target),
                IsFolderLink: isFolderLink,
                FullTargetPath: rawTarget));
        }

        // 4. Video files
        var videoFiles = Directory.EnumerateFiles(dir)
            .Where(f => _videoExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(x => x);

        foreach (var f in videoFiles)
        {
            entries.Add(new BrowserEntry(Path.GetFileName(f), f,
                IsGoUp: false, IsDirectory: false, IsLink: false, TargetFolder: "", IsBroken: false));
        }

        return entries;
    }

    // ── Sync left → right ────────────────────────────────────────────

    private void OnSyncLeftToRight(object sender, RoutedEventArgs e)
        => PopulateRightBrowser(_leftDir);

    // ── Left browser navigation ──────────────────────────────────────

    private void OnLeftBrowserDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var entry = GetDoubleClickedBrowserEntry(LeftBrowser, e);
        if (entry is null) return;

        if (entry.IsDirectory)
        {
            // Folder-links: navigate into the target folder rather than treating as a link.
            if (entry.IsFolderLink && !string.IsNullOrEmpty(entry.TargetFolder) && Directory.Exists(entry.TargetFolder))
                PopulateLeftBrowser(entry.TargetFolder);
            else if (!entry.IsFolderLink)
                PopulateLeftBrowser(entry.FullPath);
        }
    }

    private void OnLeftBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string dir && Directory.Exists(dir))
            PopulateLeftBrowser(dir);
    }

    // ── Right browser navigation ─────────────────────────────────────

    private void OnRightBrowserDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var entry = GetDoubleClickedBrowserEntry(RightBrowser, e);
        if (entry is null) return;

        // Folder-link rows: navigate into the target directory.
        if (entry.IsDirectory)
        {
            if (entry.IsFolderLink && !string.IsNullOrEmpty(entry.TargetFolder) && Directory.Exists(entry.TargetFolder))
                PopulateRightBrowser(entry.TargetFolder);
            else if (!entry.IsFolderLink)
                PopulateRightBrowser(entry.FullPath);
        }
    }

    private void OnRightBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button btn && btn.Tag is string dir && Directory.Exists(dir))
            PopulateRightBrowser(dir);
    }

    private static BrowserEntry? GetDoubleClickedBrowserEntry(System.Windows.Controls.ListView browser, MouseButtonEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(browser);
        ArgumentNullException.ThrowIfNull(e);

        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(browser, source) is System.Windows.Controls.ListViewItem item
            && item.DataContext is BrowserEntry clickedEntry)
        {
            return clickedEntry;
        }

        return browser.SelectedItem as BrowserEntry;
    }

    // ══════════════════════════════════════════════════════════════════
    // Browser context menus — unified handler + helpers
    // ══════════════════════════════════════════════════════════════════

    /// <summary>
    /// Resolves which browser triggered the menu and returns its ListView,
    /// current directory, opposite directory, and which side it is.
    /// </summary>
    private (System.Windows.Controls.ListView Browser, string CurrentDir, string OppositeDir, bool IsLeft)
        GetBrowserContext(object menuSender)
    {
        var cm = menuSender as ContextMenu
              ?? (menuSender as MenuItem)?.Parent as ContextMenu;
        var lv = cm?.PlacementTarget as System.Windows.Controls.ListView;
        bool isLeft = lv == LeftBrowser;
        return (lv ?? LeftBrowser, isLeft ? _leftDir : _rightDir,
                isLeft ? _rightDir : _leftDir, isLeft);
    }

    private void RefreshBrowser(bool isLeft)
    {
        if (isLeft) PopulateLeftBrowser(_leftDir);
        else        PopulateRightBrowser(_rightDir);
    }

    private static string OppositeSide(bool isLeft) => isLeft ? "right" : "left";

    private void OnBrowserContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu cm) return;

        bool isLeft      = cm.Tag?.ToString() == "Left";
        var  lv          = isLeft ? LeftBrowser : RightBrowser;
        var  currentDir  = isLeft ? _leftDir : _rightDir;
        var  oppositeDir = isLeft ? _rightDir : _leftDir;
        var  oppSide     = OppositeSide(isLeft);

        var selected = lv.SelectedItems.OfType<BrowserEntry>().Where(x => !x.IsGoUp).ToList();

        // Reset any previous index-check colouring when the menu re-opens.
        // Rebuild items with Normal IndexState so rows revert to default white.
        if (lv.ItemsSource is IEnumerable<BrowserEntry> currentItems)
        {
            var currentItemsSnapshot = currentItems.ToArray();
            if (currentItemsSnapshot.Any(x => x.IndexState != BrowserIndexState.Normal))
            {
                var reset = currentItemsSnapshot
                    .Select(x => x.IndexState == BrowserIndexState.Normal ? x : x with { IndexState = BrowserIndexState.Normal })
                    .ToList();
                lv.ItemsSource = null;
                lv.ItemsSource = reset;
            }
        }

        bool hasAny       = selected.Count > 0;
        bool singleItem   = selected.Count == 1;
        bool anyFiles     = selected.Any(x => !x.IsDirectory && !x.IsLink);
        bool anyLinks     = selected.Any(x => x.IsLink);
        bool anyFolders   = selected.Any(x => x.IsDirectory && !x.IsLink);
        bool singleFolder = singleItem && selected[0].IsDirectory && !selected[0].IsLink;
        bool singleFile   = singleItem && !selected[0].IsDirectory && !selected[0].IsLink;
        bool singleLink   = singleItem && selected[0].IsLink;
        bool onlyFiles    = hasAny && !anyLinks && !anyFolders;
        bool onlyLinks    = hasAny && !anyFiles && !anyFolders;
        bool onlyFolders  = hasAny && !anyFiles && !anyLinks;

        var indexStatus       = _webServer?.LibraryStatus;
        bool indexReady       = indexStatus is { IsScanning: false } && indexStatus.CompletedUtc is not null;
        bool indexIdle        = indexStatus is { IsScanning: false };
        bool currentDirExists = Directory.Exists(currentDir);
        bool oppDirExists     = Directory.Exists(oppositeDir);
        bool dirsAreDifferent = !string.Equals(currentDir, oppositeDir, StringComparison.OrdinalIgnoreCase);

        // Show only the group that matches the selection type.
        // When mixed or empty — show everything disabled so the menu isn't blank.
        bool showFiles   = onlyFiles   || (!hasAny && !anyLinks && !anyFolders);
        bool showLinks   = onlyLinks;
        bool showFolders = onlyFolders;
        

        if (!showFiles && !showLinks && !showFolders)
            showFiles = showLinks = showFolders = true;

        int fileCount = selected.Count(x => !x.IsDirectory && !x.IsLink);
        int linkCount = selected.Count(x => x.IsLink);
        int folderCount = selected.Count(x => x.IsDirectory && !x.IsLink);

        foreach (var item in cm.Items)
        {
            string tag = item switch
            {
                MenuItem mi => mi.Tag?.ToString() ?? string.Empty,
                Separator s => s.Tag?.ToString() ?? string.Empty,
                _           => string.Empty
            };

            if (item is Separator sep)
            {
                sep.Visibility = tag switch
                {
                    "SepFileFolder"  => showFiles && (showLinks || showFolders) ? Visibility.Visible : Visibility.Collapsed,
                    "SepLinkFolder"  => showLinks && showFolders                ? Visibility.Visible : Visibility.Collapsed,
                    _                => Visibility.Visible
                };
                continue;
            }

            if (item is not MenuItem mi2) continue;

            switch (tag)
            {
                // ── File group ──────────────────────────────────────────
                case "CreateLinks":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = $"🔗  Create link(s) to {oppSide}";
                    mi2.IsEnabled  = onlyFiles && oppDirExists;
                    break;

                case "FindLinks":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "🔎  Find links for this file";
                    mi2.IsEnabled  = singleFile;
                    break;

                case "RenameFile":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "✏️  Rename file";
                    mi2.IsEnabled  = singleFile;
                    break;

                case "DeleteFiles":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = fileCount > 1 ? $"🗑️  Delete {fileCount} files" : "🗑️  Delete file";
                    mi2.IsEnabled  = onlyFiles;
                    break;

                case "MoveFiles":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = fileCount > 1 ? $"📦  Move {fileCount} files to {oppSide}" : $"📦  Move file to {oppSide}";
                    mi2.IsEnabled  = onlyFiles && oppDirExists && dirsAreDifferent;
                    break;

                case "MoveMovieToMasterLibrary":
                    mi2.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header = fileCount > 1 ? $"📦  Move {fileCount} files to @Master.Movie" : $"📦  Move file  to @Master.Movie";
                    mi2.IsEnabled = onlyFiles;
                    break;


                // ── Link group ──────────────────────────────────────────
                case "RenameLink":
                    mi2.Visibility = showLinks ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "✏️  Rename link";
                    mi2.IsEnabled  = singleLink;
                    break;

                case "MoveLink":
                    mi2.Visibility = showLinks ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = $"📦  Move link to {oppSide}";
                    mi2.IsEnabled  = onlyLinks && oppDirExists && dirsAreDifferent;
                    break;

                case "BulkRetarget":
                    mi2.Visibility = showLinks ? Visibility.Visible : Visibility.Collapsed;
                    var brokenLinks = selected.Where(x => x.IsLink && x.IsBroken).ToArray();
                    var singleBrokenLink = brokenLinks.Length == 1 ? brokenLinks[0] : null;
                    mi2.Header = brokenLinks.Length > 1
                        ? $"🎯  Retarget {brokenLinks.Length} broken links…"
                        : singleBrokenLink?.IsFolderLink == true
                            ? "📺  Retarget series folder…"
                            : "🎯  Retarget Movie link";
                    mi2.IsEnabled  = onlyLinks && selected.Any(x => x.IsLink && x.IsBroken);
                    break;

                case "AutoHeal":
                    mi2.Visibility = showLinks ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "🩹  Auto-heal broken link";
                    mi2.IsEnabled  = onlyLinks && selected.Any(x => x.IsLink && x.IsBroken);
                    break;

                case "DeleteLinks":
                    mi2.Visibility = showLinks ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = linkCount > 1 ? $"🗑️  Delete {linkCount} links" : "🗑️  Delete link";
                    mi2.IsEnabled  = onlyLinks;
                    break;

                // ── Folder group ────────────────────────────────────────
                case "CreateFolderLink":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = $"🔗  Create folder link to {oppSide}";
                    mi2.IsEnabled  = singleFolder && oppDirExists;
                    break;

                case "MoveFolder":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = $"📂  Move folder to {oppSide}";
                    mi2.IsEnabled  = singleFolder && indexReady && oppDirExists && dirsAreDifferent;
                    break;

                case "CreateFolder":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "📁  Create folder here";
                    mi2.IsEnabled  = currentDirExists;
                    break;

                case "RenameFolder":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "✏️  Rename folder";
                    mi2.IsEnabled  = singleFolder;
                    break;

                case "MoveSeriesToMasterLibrary":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header =
                        (folderCount > 1
                            ? $"📦  Move {folderCount} folders to @Master.Series"
                            : "📦  Move Series to @Master.Series")
                        + (indexStatus?.IsScanning == true ? " (library indexing)" : string.Empty);
                    mi2.IsEnabled = onlyFolders && indexIdle;
                    break;


                case "DeleteFolder":
                    mi2.Visibility = showFolders ? Visibility.Visible : Visibility.Collapsed;
                    mi2.Header     = "🗑️  Delete folder";
                    mi2.IsEnabled  = singleFolder;
                    break;



                case "CheckIndex":
                    mi2.Header    = "🔍  Check Index";
                    mi2.IsEnabled = indexReady && currentDirExists;
                    break;
            }
        }
    }

    // ── Create Link(s) ────────────────────────────────────────────────

    private void OnBrowserCreateLinks(object sender, RoutedEventArgs e)
    {
        var (browser, _, oppositeDir, isLeft) = GetBrowserContext(sender);

        var selected = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => !x.IsGoUp && !x.IsDirectory && !x.IsLink)
            .ToList();

        if (selected.Count == 0) return;

        foreach (var item in selected)
        {
            try { _webServer?.CreateRplink(item.FullPath, oppositeDir); }
            catch { /* silently skip failed items */ }
        }

        // Refresh the opposite side which received the new links
        if (isLeft) PopulateRightBrowser(_rightDir);
        else        PopulateLeftBrowser(_leftDir);
    }

    // ── Create folder link in opposite browser ───────────────────────

    private void OnBrowserCreateFolderLink(object sender, RoutedEventArgs e)
    {
        var (browser, _, oppositeDir, isLeft) = GetBrowserContext(sender);
        if (browser.SelectedItem is not BrowserEntry entry || !entry.IsDirectory || entry.IsGoUp) return;

        var folderName = Path.GetFileName(entry.FullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var linkPath   = Path.Combine(oppositeDir, folderName + RplinkHelper.Extension);

        if (File.Exists(linkPath))
        {
            DarkMessageBox.Show(
                $"A link named \"{folderName}\" already exists in the destination:\n{linkPath}",
                "Create Folder Link", this);
            return;
        }

        try
        {
            var stored = RplinkHelper.MakeRelativeIfPossible(linkPath, entry.FullPath);
            RplinkHelper.Create(linkPath, stored);
            _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
            _webServer?.IndexAddOrUpdateFile(linkPath);
            // Refresh the opposite browser where the link was created
            if (isLeft) PopulateRightBrowser(_rightDir);
            else        PopulateLeftBrowser(_leftDir);
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Could not create folder link: " + ex.Message, "Error", this);
        }
    }

    // ── Move folder to opposite browser location ──────────────────────

    private void OnBrowserMoveFolder(object sender, RoutedEventArgs e)
    {
        var (browser, currentDir, oppositeDir, isLeft) = GetBrowserContext(sender);

        if (browser.SelectedItem is not BrowserEntry entry || !entry.IsDirectory || entry.IsGoUp)
            return;

        var sourceDir   = entry.FullPath;
        var folderName  = Path.GetFileName(sourceDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var destDir     = Path.Combine(oppositeDir, folderName);
        var libraryRoot = _config.ResolvedMoviesPath;

        if (Directory.Exists(destDir))
        {
            DarkMessageBox.Show(
                $"A folder named \"{folderName}\" already exists in the destination:\n{destDir}",
                "Move Folder", this);
            return;
        }

        if (destDir.StartsWith(sourceDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            || string.Equals(sourceDir, destDir, StringComparison.OrdinalIgnoreCase))
        {
            DarkMessageBox.Show(
                "Cannot move a folder into itself or one of its subfolders.",
                "Move Folder", this);
            return;
        }

        List<string> affectedLinks;
        try
        {
            affectedLinks = FolderOperationsHelper.FindLinksPointingIntoFolder(libraryRoot, sourceDir).ToList();
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show(
                $"Could not scan for affected links:\n{ex.Message}",
                "Move Folder", this);
            return;
        }

        var linkWord    = affectedLinks.Count == 1 ? "link" : "links";
        var linkSummary = affectedLinks.Count == 0
            ? "No links point into this folder — only the folder will be moved."
            : $"{affectedLinks.Count} {linkWord} point into this folder and will be retargeted automatically.";

        if (!DarkMessageBox.Confirm(
                $"Move folder:\n  {sourceDir}\n\nTo:\n  {destDir}\n\n{linkSummary}\n\nContinue?",
                "Move Folder", this)) return;

        try { Directory.Move(sourceDir, destDir); }
        catch (Exception ex)
        {
            DarkMessageBox.Show($"Move failed:\n{ex.Message}", "Move Folder", this);
            return;
        }

        int rewroteOk = 0, rewroteFailed = 0;
        foreach (var linkFile in affectedLinks)
        {
            try
            {
                var raw = RplinkHelper.TryReadTargetRaw(linkFile);
                if (raw is null) continue;

                var newTarget = string.Equals(raw, sourceDir, StringComparison.OrdinalIgnoreCase)
                    ? destDir
                    : destDir + raw[sourceDir.Length..];

                var stored = RplinkHelper.MakeRelativeIfPossible(linkFile, newTarget);
                RplinkHelper.Create(linkFile, stored);
                rewroteOk++;
            }
            catch { rewroteFailed++; }
        }

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        _webServer?.IndexRenamePrefix(sourceDir, destDir);
        PopulateLeftBrowser(_leftDir);
        PopulateRightBrowser(_rightDir);

        if (rewroteFailed > 0)
        {
            DarkMessageBox.Show(
                $"Folder moved. {rewroteOk} link(s) updated, {rewroteFailed} could not be rewritten.",
                "Move Folder", this);
        }
    }

    // ── Create folder ─────────────────────────────────────────────────

    private void OnBrowserCreateFolder(object sender, RoutedEventArgs e)
    {
        var (_, currentDir, _, isLeft) = GetBrowserContext(sender);
        CreateFolderIn(currentDir, onDone: () => RefreshBrowser(isLeft));
    }

    private void CreateFolderIn(string parentDir, Action onDone)
    {
        if (!Directory.Exists(parentDir)) return;

        var dlg = new RenameDialog("New Folder") { Owner = this };
        if (dlg.ShowDialog() != true) return;

        var name = dlg.NewName.Trim();
        if (string.IsNullOrWhiteSpace(name)) return;

        var newPath = Path.Combine(parentDir, name);
        try
        {
            Directory.CreateDirectory(newPath);
            onDone();
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Could not create folder: " + ex.Message, "Error", this);
        }
    }

    // ── Delete folder ─────────────────────────────────────────────────

    private void OnBrowserDeleteFolder(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);
        if (browser.SelectedItem is not BrowserEntry entry || !entry.IsDirectory || entry.IsGoUp) return;
        DeleteFolder(entry.FullPath, onDone: () => RefreshBrowser(isLeft));
    }

    private void DeleteFolder(string folderPath, Action onDone)
    {
        var (totalFiles, linksInsideFolder) = FolderOperationsHelper.CountFolderContents(folderPath);

        var libraryRoot = _config.ResolvedMoviesPath;
        var indexStatus = _webServer?.LibraryStatus;
        bool indexReady = indexStatus is { IsScanning: false } && indexStatus.CompletedUtc is not null;

        int externalBrokenLinks;
        if (indexReady && _webServer is not null)
            externalBrokenLinks = _webServer.CountIndexedLinksPointingIntoFolder(folderPath);
        else if (Directory.Exists(libraryRoot))
            externalBrokenLinks = FolderOperationsHelper.FindLinksPointingIntoFolder(libraryRoot, folderPath).Count;
        else
            externalBrokenLinks = 0;

        var msg = $"Delete folder \"{Path.GetFileName(folderPath)}\"?\n\n" +
                  $"  Files inside this folder:            {totalFiles}\n" +
                  $"  Links (.rplink) inside this folder:  {linksInsideFolder}\n" +
                  $"  External links that will break:      {externalBrokenLinks}\n\n" +
                  "This cannot be undone.";

        if (!DarkMessageBox.Confirm(msg, "Confirm Delete Folder", this)) return;

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var file in Directory.EnumerateFiles(folderPath, "*" + RplinkHelper.Extension))
        {
            try
            {
                File.Delete(file);
                _webServer?.IndexRemoveUnderPath(file);
            }
            catch (Exception ex)
            {
                Logger.Error("FolderDelete", $"Failed while removing link '{file}' before deleting '{folderPath}'.", ex);
            }
        }

        try
        {
            Directory.Delete(folderPath, recursive: true);
            _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
            _webServer?.IndexRemoveUnderPath(folderPath);
            onDone();
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Delete failed: " + ex.Message, "Error", this);
        }
    }

    // ── Move link(s) to opposite side (#11)

    private void OnBrowserMoveLink(object sender, RoutedEventArgs e)
    {
        var (browser, _, oppositeDir, isLeft) = GetBrowserContext(sender);

        var links = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => x.IsLink)
            .ToList();

        if (links.Count == 0) return;
        if (!Directory.Exists(oppositeDir)) return;

        int moved = 0, failed = 0;
        string lastError = string.Empty;

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var link in links)
        {
            var dest = Path.Combine(oppositeDir, Path.GetFileName(link.FullPath));
            if (File.Exists(dest))
            {
                failed++;
                lastError = $"A file named \"{Path.GetFileName(link.FullPath)}\" already exists at the destination.";
                continue;
            }
            try
            {
                // Rewrite the stored target so it stays valid from the new location, then move.
                var raw = RplinkHelper.TryReadTargetRaw(link.FullPath);
                if (raw is not null)
                {
                    // Resolve to absolute before moving so relative paths can be recomputed.
                    var absolute = Path.IsPathRooted(raw) ? raw
                        : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(link.FullPath)!, raw));
                    var stored = RplinkHelper.MakeRelativeIfPossible(dest, absolute);
                    File.Copy(link.FullPath, dest, overwrite: false);
                    RplinkHelper.Create(dest, stored);
                    File.Delete(link.FullPath);
                }
                else
                {
                    File.Move(link.FullPath, dest);
                }

                _webServer?.IndexRemoveUnderPath(link.FullPath);
                _webServer?.IndexAddOrUpdateFile(dest);
                moved++;
            }
            catch (Exception ex) { failed++; lastError = ex.Message; }
        }

        RefreshBrowser(isLeft);
        RefreshBrowser(!isLeft);

        if (failed > 0)
        {
            DarkMessageBox.Show(
                $"{moved} link(s) moved, {failed} failed.\nLast error: {lastError}",
                "Move Link", this);
        }
    }

    // ── Bulk retarget broken link(s) (#10)

    private void OnBrowserBulkRetarget(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);

        var links = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => x.IsLink && x.IsBroken)
            .ToList();

        if (links.Count == 0) return;

        var defaultMoviesFolder = Path.Combine(_config.ResolvedMoviesPath, "@Master.Movies");
        var defaultSeriesFolder = Path.Combine(_config.ResolvedMoviesPath, "@Master.Series");
        var fallbackFolder = Directory.Exists(_config.ResolvedMoviesPath) ? _config.ResolvedMoviesPath : string.Empty;

        var isSingleFileLink = links.Count == 1 && !links[0].IsFolderLink;
        var allFolderLinks = links.All(link => link.IsFolderLink);

        string newTargetDir;
        var selectedTargetFile = string.Empty;

        if (isSingleFileLink)
        {
            var linkName = Path.GetFileNameWithoutExtension(links[0].FullPath);
            var yearPrefix = GetLinkYearPrefix(links[0].FullPath);
            var decade = RplinkHelper.GetDecadeFolderName(linkName);
            var initialFolder = defaultMoviesFolder;
            if (decade is not null)
            {
                var decadeFolder = Path.Combine(defaultMoviesFolder, decade);
                if (Directory.Exists(decadeFolder))
                    initialFolder = decadeFolder;
            }

            var openFileDialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select the new movie target",
                CheckFileExists = true,
                Multiselect = false,
                Filter = BuildVideoFilter(yearPrefix),
                InitialDirectory = Directory.Exists(initialFolder) ? initialFolder : fallbackFolder
            };

            if (openFileDialog.ShowDialog(this) != true) return;

            selectedTargetFile = openFileDialog.FileName;
            newTargetDir = Path.GetDirectoryName(selectedTargetFile) ?? string.Empty;
        }
        else
        {
            var defaultFolder = allFolderLinks ? defaultSeriesFolder : defaultMoviesFolder;
            var openFolderDialog = new Microsoft.Win32.OpenFolderDialog
            {
                Title = $"Select the new target folder for {links.Count} broken link(s)",
                InitialDirectory = Directory.Exists(defaultFolder) ? defaultFolder : fallbackFolder
            };

            if (openFolderDialog.ShowDialog(this) != true) return;

            newTargetDir = openFolderDialog.FolderName;
        }

        int rewrote = 0, failed = 0;
        string lastError = string.Empty;

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var link in links)
        {
            try
            {
                var newTarget = selectedTargetFile;
                if (string.IsNullOrEmpty(newTarget))
                {
                    // Build a new target: find a matching filename in the chosen folder, else use the folder itself.
                    var currentRaw = RplinkHelper.TryReadTargetRaw(link.FullPath) ?? string.Empty;
                    var fileName = Path.GetFileName(currentRaw);
                    var candidate = string.IsNullOrEmpty(fileName)
                        ? newTargetDir
                        : Path.Combine(newTargetDir, fileName);

                    newTarget = File.Exists(candidate) ? candidate : newTargetDir;
                }

                var stored    = RplinkHelper.MakeRelativeIfPossible(link.FullPath, newTarget);
                RplinkHelper.Create(link.FullPath, stored);
                _webServer?.IndexAddOrUpdateFile(link.FullPath);
                rewrote++;
            }
            catch (Exception ex) { failed++; lastError = ex.Message; }
        }

        RefreshBrowser(isLeft);
        if (rewrote > 0)
            _ = RefreshStaleLinkBadgeAsync();

        var msg = rewrote > 0
            ? $"Retargeted {rewrote} link(s) to:\n{(string.IsNullOrEmpty(selectedTargetFile) ? newTargetDir : selectedTargetFile)}"
            : string.Empty;
        if (failed > 0)
            msg += $"\n{failed} link(s) could not be rewritten.\nLast error: {lastError}";

        if (!string.IsNullOrEmpty(msg))
            DarkMessageBox.Show(msg.Trim(), "Bulk Retarget", this);
    }

    // ── Auto-heal broken link (#2) ────────────────────────────────────

    private async void OnBrowserAutoHeal(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);

        var linkPaths = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => x.IsLink && x.IsBroken)
            .Select(x => x.FullPath)
            .ToList();

        if (linkPaths.Count == 0) return;

        var webServer = _webServer;
        var (rewrote, failed, lastError) = await Task.Run(() =>
        {
            var failed = 0;
            var rewrote = 0;
            var lastError = string.Empty;

            foreach (var linkPath in linkPaths)
            {
                try
                {
                    var targetRaw = RplinkHelper.TryReadTargetRaw(linkPath) ?? string.Empty;
                    var searchName = Path.GetFileName(targetRaw);

                    if (string.IsNullOrEmpty(searchName))
                    {
                        failed++;
                        continue;
                    }

                    var found = webServer?.FindIndexedFilePathByName(searchName);

                    if (found is null)
                    {
                        failed++;
                        continue;
                    }

                    var stored = RplinkHelper.MakeRelativeIfPossible(linkPath, found);
                    RplinkHelper.Create(linkPath, stored);
                    webServer?.IndexAddOrUpdateFile(linkPath);
                    rewrote++;
                }
                catch (Exception ex)
                {
                    failed++;
                    lastError = ex.Message;
                }
            }

            return (rewrote, failed, lastError);
        });

        RefreshBrowser(isLeft);
        if (rewrote > 0)
            _ = RefreshStaleLinkBadgeAsync();

        var msg = rewrote > 0
            ? $"Retargeted {rewrote} link(s)"
            : string.Empty;
        if (failed > 0)
            msg += $"\n{failed} link(s) could not be rewritten.\nLast error: {lastError}";

        if (!string.IsNullOrEmpty(msg))
            DarkMessageBox.Show(msg.Trim(), "Heal", this);

    }

    // ── Delete link(s) ────────────────────────────────────────────────

    private void OnBrowserDeleteLinks(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);

        var links = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => x.IsLink)
            .ToList();

        if (links.Count == 0) return;

        int failed = 0;
        string lastError = string.Empty;
        var deletedLinkPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var link in links)
        {
            try
            {
                File.Delete(link.FullPath);
                _webServer?.IndexRemoveUnderPath(link.FullPath);
                deletedLinkPaths.Add(link.FullPath);
            }
            catch (Exception ex) { failed++; lastError = ex.Message; }
        }

        if (deletedLinkPaths.Count > 0)
        {
            var updatedEntries = browser.Items
                .OfType<BrowserEntry>()
                .Where(entry => !deletedLinkPaths.Contains(entry.FullPath))
                .ToList();

            browser.ItemsSource = updatedEntries;
        }
        else
        {
            RefreshBrowser(isLeft);
        }

        if (deletedLinkPaths.Count > 0)
            _ = RefreshStaleLinkBadgeAsync();

        if (failed > 0)
        {
            DarkMessageBox.Show(
                $"{links.Count - failed} link(s) deleted, {failed} failed.\nLast error: {lastError}",
                "Delete Links", this);
        }
    }

    // ── Delete video file(s)

    private void OnBrowserDeleteFiles(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);

        var files = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => !x.IsDirectory && !x.IsLink && !x.IsGoUp)
            .ToList();

        if (files.Count == 0) return;

        var msg = files.Count == 1
            ? $"Permanently delete \"{files[0].DisplayName}\"?\n\nThis cannot be undone."
            : $"Permanently delete {files.Count} file(s)?\n\nThis cannot be undone.";

        if (!DarkMessageBox.Confirm(msg, "Confirm Delete", this)) return;

        int failed = 0;
        string lastError = string.Empty;

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var file in files)
        {
            try
            {
                File.Delete(file.FullPath);
                _webServer?.IndexRemoveUnderPath(file.FullPath);
            }
            catch (Exception ex) { failed++; lastError = ex.Message; }
        }
        RefreshBrowser(isLeft);

        if (failed > 0)
        {
            DarkMessageBox.Show(
                $"{files.Count - failed} file(s) deleted, {failed} failed.\nLast error: {lastError}",
                "Delete Files", this);
        }
    }

    // ── Move video file(s) to opposite panel ──────────────────────────

    private void OnBrowserMoveFiles(object sender, RoutedEventArgs e)
    {
        var (browser, _, oppositeDir, isLeft) = GetBrowserContext(sender);

        var files = browser.SelectedItems
            .OfType<BrowserEntry>()
            .Where(x => !x.IsDirectory && !x.IsLink && !x.IsGoUp)
            .ToList();

        if (files.Count == 0) return;
        if (!Directory.Exists(oppositeDir)) return;

        var fileWord = files.Count == 1 ? $"\"{files[0].DisplayName}\"" : $"{files.Count} files";
        var msg = $"Move {fileWord} to:\n{oppositeDir}\n\nAny links pointing to the moved file(s) will be retargeted automatically.";
        if (!DarkMessageBox.Confirm(msg, "Move Files", this)) return;

        int moved = 0, failed = 0;
        string lastError = string.Empty;

        _webServer?.SuppressWatcher(TimeSpan.FromSeconds(30));
        foreach (var file in files)
        {
            var dest = Path.Combine(oppositeDir, Path.GetFileName(file.FullPath));
            if (File.Exists(dest))
            {
                failed++;
                lastError = $"A file named \"{Path.GetFileName(file.FullPath)}\" already exists at the destination.";
                continue;
            }
            try
            {
                File.Move(file.FullPath, dest);
                RetargetLinksAfterFileRename(file.FullPath, dest);
                _webServer?.IndexRenameFile(file.FullPath, dest);
                moved++;
            }
            catch (Exception ex) { failed++; lastError = ex.Message; }
        }

        RefreshBrowser(isLeft);
        RefreshBrowser(!isLeft);

        if (failed > 0)
        {
            DarkMessageBox.Show(
                $"{moved} file(s) moved, {failed} failed.\nLast error: {lastError}",
                "Move Files", this);
        }
    }

    // ── Find links for file

    private void OnBrowserFindLinks(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, _) = GetBrowserContext(sender);
        if (browser.SelectedItem is not BrowserEntry entry || entry.IsGoUp || entry.IsDirectory) return;
        Func<string, string[]?>? indexLookup = _webServer is { } ws ? ws.GetIndexedLinkSourcesForFile : null;
        var dlg = new FindLinksDialog(entry.FullPath, _config.ResolvedMoviesPath, indexLookup) { Owner = this };
        dlg.ShowDialog();
    }

    // ── Check Index

    private void OnBrowserMovieToMasterLibrary(object sender, RoutedEventArgs e)
    {
        if (_webServer is null) return;

        var (lv, _, _, isLeft) = GetBrowserContext(sender);

        var items = lv.SelectedItems
                    .OfType<BrowserEntry>()
                    .Where(x => !x.IsDirectory && !x.IsLink && !x.IsGoUp)
                    .ToList();

        if (items.Count == 0) return;

        var rootFolder = "@Master.Movies";
        var masterLibrary = Path.Combine(_config.ResolvedMoviesPath, rootFolder);

        // Create directory structure as needed
        if (!Directory.Exists(masterLibrary))
            Directory.CreateDirectory(masterLibrary);

        foreach (var item in items)
        {
            var itemPath = item.FullPath;
            if (!File.Exists(itemPath)) continue; // Skip if file doesn't exist

            var fileName = Path.GetFileName(itemPath);
            var movieName = Path.GetFileNameWithoutExtension(fileName);
            var targetDirectory = RplinkHelper.GetMasterLibraryTargetDirectory(masterLibrary, movieName);
            if (!Directory.Exists(targetDirectory))
                Directory.CreateDirectory(targetDirectory);
            var targetPath = Path.Combine(targetDirectory, fileName);

            if (string.Equals(
                    Path.GetFullPath(itemPath),
                    Path.GetFullPath(targetPath),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            // Check if a file with the same name already exists
            if (File.Exists(targetPath))
            {
                // Use a different naming strategy - append timestamp or increment count
                var fileNameWithoutExt = Path.GetFileNameWithoutExtension(fileName);
                var fileExt = Path.GetExtension(fileName);
                var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
                targetPath = Path.Combine(targetDirectory, $"{fileNameWithoutExt}_{timestamp}{fileExt}");
            }

            // Move the file to master library
            File.Move(itemPath, targetPath);

            // Create .rplink file in the original location that points to the new file in master library
            var linkPath = Path.ChangeExtension(itemPath, ".rplink");
            var relativeTargetPath = Path.GetRelativePath(_config.ResolvedMoviesPath, targetPath);
            File.WriteAllText(linkPath, $"@\\{relativeTargetPath}");
            _webServer.IndexRenameFile(itemPath, targetPath);
        }

        RefreshBrowser(isLeft);
        RefreshBrowser(!isLeft);
    }

    private void OnBrowserSeriesToMasterLibrary(object sender, RoutedEventArgs e)
    {
        if (_webServer is null) return;

        var (lv, _, _, isLeft) = GetBrowserContext(sender);

        var items = lv.SelectedItems
             .OfType<BrowserEntry>()
             .Where(x => x.IsDirectory && !x.IsLink && !x.IsGoUp)
             .ToList();


        if (items.Count == 0) return;

        var indexStatus = _webServer.LibraryStatus;
        if (indexStatus.IsScanning)
        {
            DarkMessageBox.Show(
                "RemotePlay is still scanning the video library. Wait for the scan to finish before moving series folders.",
                "Move Series", this);
            return;
        }

        var rootFolder = "@Master.Series";
        var masterLibrary = Path.Combine(_config.ResolvedMoviesPath, rootFolder);

        try
        {
            Directory.CreateDirectory(masterLibrary);
        }
        catch (Exception ex)
        {
            Logger.Error("MoveSeriesToMasterLibrary", $"Could not create '{masterLibrary}'.", ex);
            DarkMessageBox.Show(
                $"Could not create the master series folder:\n{ex.Message}",
                "Move Series", this);
            return;
        }

        var movedCount = 0;
        var failures = new List<string>();
        _webServer.SuppressWatcher(TimeSpan.FromSeconds(10));
        foreach (var item in items)
        {
            var itemPath = item.FullPath;
            if (!Directory.Exists(itemPath))
            {
                failures.Add($"'{itemPath}' no longer exists or cannot be accessed.");
                continue;
            }

            var folderName = Path.GetFileName(itemPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var targetFolderName = folderName;
            var targetDirectory = RplinkHelper.GetMasterLibraryTargetDirectory(masterLibrary, folderName);
            var targetPath = Path.Combine(targetDirectory, targetFolderName);
            if (string.Equals(
                    Path.GetFullPath(itemPath),
                    Path.GetFullPath(targetPath),
                    StringComparison.OrdinalIgnoreCase))
                continue;

            var suffix = 2;
            while (Path.Exists(targetPath) || Path.Exists(targetPath + RplinkHelper.Extension))
            {
                targetFolderName = $"{folderName}_{suffix++}";
                targetPath = Path.Combine(targetDirectory, targetFolderName);
            }

            var originalParent = Path.GetDirectoryName(itemPath);
            if (string.IsNullOrWhiteSpace(originalParent))
            {
                failures.Add($"Could not determine the parent folder for '{itemPath}'.");
                continue;
            }

            var linkName = folderName;
            var linkPath = Path.Combine(originalParent, linkName + RplinkHelper.Extension);
            suffix = 2;
            while (Path.Exists(linkPath))
            {
                linkName = $"{folderName}_{suffix++}";
                linkPath = Path.Combine(originalParent, linkName + RplinkHelper.Extension);
            }

            try
            {
                Directory.CreateDirectory(targetDirectory);
                Directory.Move(itemPath, targetPath);
            }
            catch (Exception ex)
            {
                Logger.Error("MoveSeriesToMasterLibrary", $"Could not move '{itemPath}' to '{targetPath}'.", ex);
                var reason = _webServer.LibraryStatus.IsScanning
                    ? "RemotePlay is still scanning the library; wait for it to finish before retrying."
                    : "The move failed; this error alone does not establish a share-permission problem.";
                failures.Add($"Could not move '{folderName}' to @Master.Series. {reason} {ex.Message}");
                continue;
            }

            movedCount++;
            try
            {
                _webServer.IndexRenamePrefix(itemPath, targetPath);
            }
            catch (Exception ex)
            {
                Logger.Error("MoveSeriesToMasterLibrary", $"Moved '{itemPath}' but could not update its library index path.", ex);
                failures.Add($"'{folderName}' was moved to '{targetPath}', but its library index path could not be updated: {ex.Message}");
            }

            try
            {
                var storedTarget = RplinkHelper.MakeRelativeIfPossible(linkPath, targetPath);
                RplinkHelper.Create(linkPath, storedTarget);
            }
            catch (Exception ex)
            {
                Logger.Error("MoveSeriesToMasterLibrary", $"Moved '{itemPath}' but could not create '{linkPath}'.", ex);
                failures.Add($"'{folderName}' was moved to '{targetPath}', but its link could not be created: {ex.Message}");
                continue;
            }

            try
            {
                _webServer.IndexAddOrUpdateFile(linkPath);
            }
            catch (Exception ex)
            {
                Logger.Error("MoveSeriesToMasterLibrary", $"Created '{linkPath}' but could not update the library index.", ex);
                failures.Add($"'{folderName}' was moved and linked, but its library index could not be updated: {ex.Message}");
            }
        }

        RefreshBrowser(isLeft);
        RefreshBrowser(!isLeft);

        if (failures.Count > 0)
        {
            var details = string.Join(Environment.NewLine, failures.Take(5));
            if (failures.Count > 5)
                details += $"{Environment.NewLine}And {failures.Count - 5} more failure(s).";

            DarkMessageBox.Show(
                $"{movedCount} series folder(s) moved to @Master.Series; {failures.Count} item(s) failed or need attention.\n\n{details}",
                "Move Series to Master Library", this);
        }
    }

    private void OnBrowserCheckIndex(object sender, RoutedEventArgs e)
    {
        if (_webServer is null) return;

        var (lv, _, _, _) = GetBrowserContext(sender);

        var status = _webServer.LibraryStatus;

        // Guard: index not ready yet
        if (status.IsScanning)
        {
            DarkMessageBox.Show(
                "The library index is still scanning. Please wait for it to finish and then try again.",
                "Check Index", this);
            return;
        }

        if (status.CompletedUtc is null)
        {
            DarkMessageBox.Show(
                "The library index has not been built yet. A scan will start automatically — please try again once it completes.",
                "Check Index", this);
            _webServer.RequestLibraryRescan();
            return;
        }

        var indexed        = _webServer.GetIndexedPathSet();
        var ignoredFolders = _webServer.GetIgnoredFolderNames();

        if (indexed.Count == 0)
        {
            DarkMessageBox.Show(
                "The index appears to be empty. A library rescan has been triggered — re-run Check Index after the scan completes.",
                "Check Index", this);
            _webServer.RequestLibraryRescan();
            return;
        }

        if (lv.ItemsSource is not IEnumerable<BrowserEntry> current) return;

        // Classify each indexable entry
        int inIndex      = 0;
        int notInIndex   = 0;
        int ignoredCount = 0;

        var updated = current.Select(entry =>
        {
            // Only check entries that should be in the index:
            //   - regular video files (not a directory, not a link)
            //   - .rplink files that target a video file (IsLink=true, IsFolderLink=false)
            // Skip go-up entries, plain folders, and folder links — they are never indexed.
            bool shouldBeIndexed = !entry.IsGoUp
                && (!entry.IsDirectory || entry.IsLink)
                && !(entry.IsLink && entry.IsFolderLink);

            if (!shouldBeIndexed) return entry;

            // Check whether this entry lives inside an ignored folder — if so, it is
            // intentionally excluded from the index; don't flag it as missing.
            bool isInIgnoredFolder = IsPathUnderIgnoredFolder(entry.FullPath, ignoredFolders);
            if (isInIgnoredFolder)
            {
                ignoredCount++;
                return entry; // leave Normal (white) — excluded by design
            }

            if (indexed.Contains(Path.GetFullPath(entry.FullPath)))
            {
                inIndex++;
                return entry with { IndexState = BrowserIndexState.InIndex };
            }

            notInIndex++;
            return entry with { IndexState = BrowserIndexState.NotInIndex };
        }).ToList();

        lv.ItemsSource = null;
        lv.ItemsSource = updated;

        if (notInIndex > 0)
        {
            _webServer.RequestLibraryRescan();
            var ignored = ignoredCount > 0 ? $"\n⬜  {ignoredCount} file(s) are in ignored folders (excluded by design)." : string.Empty;
            DarkMessageBox.Show(
                $"⚠️  {notInIndex} file(s) are NOT in the index (shown in red).\n" +
                $"✅  {inIndex} file(s) are in the index (shown in green).{ignored}\n\n" +
                "A library rescan has been triggered — re-run Check Index after the scan completes.",
                "Check Index", this);
        }
        else if (inIndex > 0)
        {
            var ignored = ignoredCount > 0 ? $"\n⬜  {ignoredCount} file(s) are in ignored folders and are excluded by design." : string.Empty;
            DarkMessageBox.Show(
                $"✅  All {inIndex} file(s) in this folder are in the index.{ignored}",
                "Check Index", this);
        }
        else if (ignoredCount > 0)
        {
            DarkMessageBox.Show(
                $"⬜  All {ignoredCount} file(s) here are inside ignored folders (e.g. Subs, Alt) and are intentionally excluded from the index.",
                "Check Index", this);
        }
        else
        {
            DarkMessageBox.Show(
                "No indexable files (movies or links) found in this folder.",
                "Check Index", this);
        }
    }

    /// <summary>Returns true when any segment of <paramref name="path"/> matches an ignored folder name.</summary>
    private static bool IsPathUnderIgnoredFolder(string path, IReadOnlySet<string> ignoredFolderNames)
    {
        var dir = Path.GetDirectoryName(path);
        while (!string.IsNullOrEmpty(dir))
        {
            if (ignoredFolderNames.Contains(Path.GetFileName(dir)))
                return true;
            var parent = Path.GetDirectoryName(dir);
            if (parent == dir) break; // reached root
            dir = parent;
        }
        return false;
    }

    // ── Rename ────────────────────────────────────────────────────────

    private void OnBrowserRename(object sender, RoutedEventArgs e)
    {
        var (browser, _, _, isLeft) = GetBrowserContext(sender);
        if (browser.SelectedItem is not BrowserEntry entry || entry.IsGoUp) return;
        RenameEntry(entry, isLink: entry.IsLink, onDone: () => RefreshBrowser(isLeft));
    }

    /// <summary>
    /// Shows a rename dialog and reloads/renames the file/folder/link on disk.
    /// When renaming a video file, any .rplink files pointing to the old path are retargeted automatically.
    /// </summary>
    private void RenameEntry(BrowserEntry entry, bool isLink, Action onDone)
    {
        // 1. Determine what name to show in the dialog.
        // For links and standard files (not directories), we strip the extension so users don't double it.
        string currentName = (isLink || !entry.IsDirectory)
            ? Path.GetFileNameWithoutExtension(entry.FullPath)
            : Path.GetFileName(entry.FullPath);

        var dlg = new RenameDialog(currentName) { Owner = this };
        if (dlg.ShowDialog() != true)
            return;

        var newBaseName = dlg.NewName.Trim();

        // Guard: If nothing changed or name is empty, abort.
        if (string.IsNullOrWhiteSpace(newBaseName) || newBaseName == currentName)
            return;

        try
        {
            string directory = Path.GetDirectoryName(entry.FullPath) ?? "";
            string destination = CalculateDestination(entry, isLink, newBaseName, directory);

            // Perform File System Operations
            if (entry.IsDirectory)
                Directory.Move(entry.FullPath, destination);
            else
                File.Move(entry.FullPath, destination);

            // 2. Handle Post-Rename Logic
            // Retarget .rplink files based on the type of entity moved
            if (!isLink && !entry.IsDirectory)
            {
                RetargetLinksAfterFileRename(entry.FullPath, destination);
            }
            else if (entry.IsDirectory)
            {
                RetargetLinksAfterFolderRename(entry.FullPath, destination);
            }

            // 3. Notify System Services
            _webServer?.SuppressWatcher(TimeSpan.FromSeconds(10));

            if (entry.IsDirectory)
                _webServer?.IndexRenamePrefix(entry.FullPath, destination);
            else
                _webServer?.IndexRenameFile(entry.FullPath, destination);

            onDone();
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show($"Rename failed: {ex.Message}", "Error", this);
        }
    }

    /// <summary>
    /// Helper to determine the final system path based on entry type and new name.
    /// </summary>
    private static string CalculateDestination(BrowserEntry entry, bool isLink, string newBaseName, string directory)
    {
        if (isLink)
            return Path.Combine(directory, newBaseName + RplinkHelper.Extension);

        if (entry.IsDirectory)
            return Path.Combine(directory, newBaseName);

        // Logic for standard files: maintain the original extension
        var extension = Path.GetExtension(entry.FullPath);
        return Path.Combine(directory, newBaseName + extension);
    }

    /// <summary>Scans the library root for .rplink files pointing to <paramref name="oldPath"/> and
    /// rewrites them to point to <paramref name="newPath"/>.</summary>
    private void RetargetLinksAfterFileRename(string oldPath, string newPath)
    {
        // Prefer the in-memory index (no disk I/O) when it contains link source paths.
        var indexedSources = _webServer?.GetIndexedLinkSourcesForFile(oldPath);
        IEnumerable<string> linkFiles;

        if (indexedSources is { Length: > 0 })
        {
            linkFiles = indexedSources;
        }
        else
        {
            var libraryRoot = _config.ResolvedMoviesPath;
            if (!Directory.Exists(libraryRoot)) return;
            linkFiles = Directory.EnumerateFiles(libraryRoot, "*" + RplinkHelper.Extension, SearchOption.AllDirectories);
        }

        try
        {
            foreach (var linkFile in linkFiles)
            {
                var raw = RplinkHelper.TryReadTargetRaw(linkFile);
                if (raw is null) continue;
                if (!string.Equals(raw, oldPath, StringComparison.OrdinalIgnoreCase)) continue;

                var stored = RplinkHelper.MakeRelativeIfPossible(linkFile, newPath);
                RplinkHelper.Create(linkFile, stored);
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"RetargetLinksAfterFileRename failed", ex);
        }
    }

    /// <summary>Finds every .rplink file whose resolved target falls inside <paramref name="oldFolderPath"/>
    /// (or one of its sub-folders) and rewrites the target so it points into <paramref name="newFolderPath"/> instead.</summary>
    private void RetargetLinksAfterFolderRename(string oldFolderPath, string newFolderPath)
    {
        var libraryRoot = _config.ResolvedMoviesPath;
        if (!Directory.Exists(libraryRoot)) return;

        // Normalise the old folder path so prefix comparisons are reliable.
        var oldPrefix = Path.GetFullPath(oldFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
        var newPrefix = Path.GetFullPath(newFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;

        // Prefer the in-memory index to avoid a full disk scan when possible.
        IEnumerable<string> linkFiles;
        var allSources = _webServer?.GetIndexedPathSet()
            .Where(p => p.EndsWith(RplinkHelper.Extension, StringComparison.OrdinalIgnoreCase))
            .ToArray();

        linkFiles = (allSources is { Length: > 0 })
            ? allSources
            : Directory.EnumerateFiles(libraryRoot, "*" + RplinkHelper.Extension, SearchOption.AllDirectories);

        var retargeted = 0;
        try
        {
            foreach (var linkFile in linkFiles)
            {
                var raw = RplinkHelper.TryReadTargetRaw(linkFile);
                if (raw is null) continue;

                // Resolve to an absolute path so relative links work correctly.
                var resolved = Path.IsPathRooted(raw)
                    ? raw
                    : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkFile)!, raw));

                if (!resolved.StartsWith(oldPrefix, StringComparison.OrdinalIgnoreCase)) continue;

                var relative = resolved.Substring(oldPrefix.Length);
                var updatedTarget = Path.Combine(newPrefix, relative);
                var stored = RplinkHelper.MakeRelativeIfPossible(linkFile, updatedTarget);
                RplinkHelper.Create(linkFile, stored);
                retargeted++;
            }

            if (retargeted > 0)
                Logger.Info($"RetargetLinksAfterFolderRename: retargeted {retargeted} link(s) from '{oldFolderPath}' -> '{newFolderPath}'");
        }
        catch (Exception ex)
        {
            Logger.Error("RetargetLinksAfterFolderRename failed", ex);
        }
    }

    // ── Explorer context menu registration ───────────────────────────

    private void OnRegisterContextMenu(object sender, RoutedEventArgs e)
    {
        try
        {
            var exePath = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location;

            const string rplinkExtensionKeyPath = @"Software\Classes\.rplink";
            const string rplinkProgId = "RemotePlay.rplink";
            const string rplinkProgIdKeyPath = @"Software\Classes\" + rplinkProgId;

            // Rebuild the ProgID branch to avoid stale values (for example an old direct command)
            // that can prevent the submenu arrow from appearing.
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(rplinkProgIdKeyPath, throwOnMissingSubKey: false);

            using (var extensionKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rplinkExtensionKeyPath))
            {
                extensionKey.SetValue(null, rplinkProgId);
            }

            using (var progIdKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rplinkProgIdKeyPath))
            {
                progIdKey.SetValue(null, "RemotePlay Link");
            }

            using (var defaultIconKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rplinkProgIdKeyPath + @"\DefaultIcon"))
            {
                defaultIconKey.SetValue(null, $"\"{exePath}\",0");
            }

            using (var openVerbKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rplinkProgIdKeyPath + @"\shell\open"))
            {
                openVerbKey.SetValue("ProgrammaticAccessOnly", string.Empty);
                openVerbKey.SetValue("LegacyDisable", string.Empty);
            }
            using (var openCommandKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(rplinkProgIdKeyPath + @"\shell\open\command"))
            {
                openCommandKey.SetValue(null, $"\"{exePath}\" --rplink-play \"%1\"");
            }

            const string remotePlayShellPath = rplinkProgIdKeyPath + @"\shell\RemotePlay";
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(remotePlayShellPath, throwOnMissingSubKey: false);
            using (var remotePlayMenuKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(remotePlayShellPath))
            {
                remotePlayMenuKey.SetValue("MUIVerb", "Remote Play");
                remotePlayMenuKey.SetValue("Icon", $"\"{exePath}\",0");
                remotePlayMenuKey.SetValue("Position", "Top");
                remotePlayMenuKey.SetValue("SubCommands", string.Empty);
                remotePlayMenuKey.SetValue("ExtendedSubCommandsKey", rplinkProgId + @"\shell\RemotePlay\shell");
            }

            RegisterShellCommand(remotePlayShellPath + @"\shell\Play", "Play", $"\"{exePath}\" --rplink-play \"%1\"", exePath);
            RegisterShellCommand(remotePlayShellPath + @"\shell\GoToInApp", "Goto", $"\"{exePath}\" --rplink-goto \"%1\"", exePath);
            RegisterShellCommand(remotePlayShellPath + @"\shell\ExplorerTo", "Windows Explorer", $"\"{exePath}\" --rplink-explorer \"%1\"", exePath);
            RegisterShellCommand(remotePlayShellPath + @"\shell\EditLink", "Edit link file (Notepad)", "notepad.exe \"%1\"", exePath);

            const string keyPath = @"Software\Classes\*\shell\RemotePlay.CreateLink";
            using (var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(keyPath))
            {
                key.SetValue(null, "Create RemotePlay link here…");
                key.SetValue("Icon", $"\"{exePath}\",0");
            }
            using (var cmd = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(keyPath + @"\command"))
            {
                cmd.SetValue(null, $"\"{exePath}\" --create-link \"%1\"");
            }

            RegisterContextMenuBtn.Content = "✓  Registered — right-click a video in Explorer";
            RegisterContextMenuBtn.Background = System.Windows.Media.Brushes.DarkGreen;

            static void RegisterShellCommand(string keyPath, string label, string command, string exePath)
            {
                using var menuKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(keyPath);
                menuKey.SetValue(null, label);
                menuKey.SetValue("Icon", $"\"{exePath}\",0");
                using var commandKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(keyPath + @"\command");
                commandKey.SetValue(null, command);
            }
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Could not register context menu: " + ex.Message, "Error", this);
        }
    }

    private string BuildVideoFilter(string? yearPrefix)
    {
        var filePrefix = string.IsNullOrWhiteSpace(yearPrefix) ? "*" : yearPrefix + "*";
        var patterns = string.Join(";", _config.EffectiveVideoFileExtensions
            .Select(ext => filePrefix + (ext.StartsWith('.') ? ext : "." + ext)));

        return string.IsNullOrWhiteSpace(yearPrefix)
            ? $"Video files ({patterns})|{patterns}|All files (*.*)|*.*"
            : $"Video files starting with {yearPrefix} ({patterns})|{patterns}";
    }

    private static string? GetLinkYearPrefix(string linkPath)
    {
        var linkName = Path.GetFileNameWithoutExtension(linkPath);
        return RplinkHelper.GetDecadeFolderName(linkName) is not null
            ? linkName[..4]
            : null;
    }

    // ── Broken link scanner (#1) ──────────────────────────────────────

    /// <summary>One row in the broken-link scan results list.</summary>
    private sealed record BrokenScanEntry(
        string LinkFile,        // full path to the .rplink file
        string StoredTarget,    // the raw path stored inside the file
        string ParentDir)       // folder that contains the .rplink file
    {
        public string DisplayName => Path.GetFileNameWithoutExtension(LinkFile);
        public string Tooltip     => $"Link file: {LinkFile}\nStored target: {StoredTarget}";
    }

    private readonly record struct LinkTargetDiagnosis(
        string LinkFile,
        string StoredTargetText,
        string ResolvedRawTarget,
        RplinkHelper.RplinkTargetStatus InspectionStatus,
        string? InspectionResolvedTarget,
        string? InspectionDetails,
        string NormalizedTarget,
        string? MappedTarget,
        string AccessibleTarget,
        bool ExistsAsFile,
        bool ExistsAsDirectory,
        string ParentDirectory,
        bool ParentExists)
    {
        public bool Exists => ExistsAsFile || ExistsAsDirectory;

        public string? ExistingTargetPath => Exists
            ? AccessibleTarget
            : null;
    }

    private readonly record struct BrokenLinkScanSummary(
        bool RootExists,
        bool IsCanceled,
        int TotalLinks,
        int BrokenLinks);

    private void SetBrokenLinkScanBusy(bool isBusy)
    {
        ScanBrokenLinksButton.Content = isBusy ? "Cancel Scan" : "🔍  Scan broken links";
        ScanBrokenLinksButton.ToolTip = isBusy
            ? "Cancel the broken-link scan"
            : "Scan the entire library for .rplink files whose targets no longer exist";
        ScanBrokenLinksButton.IsEnabled = !_isBrokenLinkAutoFixing;
        BrokenLinkScanProgress.IsIndeterminate = isBusy;
        BrokenLinkScanProgress.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateBrokenLinkAutoFixButtonState();
    }

    private async void OnScanBrokenLinks(object sender, RoutedEventArgs e)
    {
        if (_brokenLinkScanCts is { } activeScan)
        {
            if (!activeScan.IsCancellationRequested)
            {
                activeScan.Cancel();
                UpdateBrokenLinkScanStatus();
            }

            return;
        }

        var config = _config;
        var root = config.ResolvedMoviesPath;
        var libraryRoots = config.AllResolvedMoviesPaths;
        var scanCts = new CancellationTokenSource();
        var results = new ObservableCollection<BrokenScanEntry>();
        _brokenLinkScanCts = scanCts;
        _brokenLinkScanResults = results;
        _brokenLinkScanCompleted = false;
        BrokenLinksList.ItemsSource = results;
        CollectionViewSource.GetDefaultView(results).SortDescriptions.Add(
            new SortDescription(nameof(BrokenScanEntry.LinkFile), ListSortDirection.Ascending));
        BrokenLinksPanel.Visibility = Visibility.Visible;
        BrokenLinksStatus.Text = "Scanning for broken links…";
        SetBrokenLinkScanBusy(isBusy: true);

        Logger.Info("BrokenLinkScan", $"Manual scan requested. Root='{root}'");

        var finalStatus = "Scan did not complete.";
        const int reportBatchSize = 32;
        var pendingBrokenLinks = new List<BrokenScanEntry>(reportBatchSize);
        var reportedLinkFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void FlushBrokenLinkBatch()
        {
            if (pendingBrokenLinks.Count == 0)
                return;

            var batch = pendingBrokenLinks.ToArray();
            pendingBrokenLinks.Clear();
            if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
                return;

            try
            {
                Dispatcher.Invoke(() =>
                {
                    if (!ReferenceEquals(_brokenLinkScanCts, scanCts) ||
                        !ReferenceEquals(_brokenLinkScanResults, results))
                    {
                        return;
                    }

                    var added = false;
                    foreach (var entry in batch)
                    {
                        if (!reportedLinkFiles.Add(entry.LinkFile))
                            continue;

                        results.Add(entry);
                        added = true;
                    }

                    if (added)
                        UpdateBrokenLinkScanStatus();
                }, DispatcherPriority.Background);
            }
            catch (InvalidOperationException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
            }
            catch (TaskCanceledException) when (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            {
            }
        }

        void ReportBrokenLink(BrokenScanEntry entry)
        {
            pendingBrokenLinks.Add(entry);
            if (pendingBrokenLinks.Count >= reportBatchSize)
                FlushBrokenLinkBatch();
        }

        try
        {
            var summary = await Task.Run(() => ScanBrokenLinks(root, libraryRoots, scanCts.Token, ReportBrokenLink));
            FlushBrokenLinkBatch();
            _brokenLinkScanCompleted = summary.RootExists && !summary.IsCanceled;
            if (summary.IsCanceled)
            {
                Logger.Info("BrokenLinkScan", $"Manual scan canceled. TotalLinks={summary.TotalLinks}, BrokenLinks={summary.BrokenLinks}");
                var count = results.Count;
                finalStatus = count == 0
                    ? "Scan canceled. No broken links were listed before cancellation."
                    : $"Scan canceled. {count} broken link{(count == 1 ? "" : "s")} found before cancellation:";
            }
            else if (!summary.RootExists)
            {
                finalStatus = "Library root does not exist.";
                Logger.Warning("BrokenLinkScan", $"Scan aborted: library root does not exist '{root}'.");
            }
            else
            {
                Logger.Info("BrokenLinkScan", $"Manual scan completed. TotalLinks={summary.TotalLinks}, BrokenLinks={summary.BrokenLinks}");
                var count = results.Count;
                finalStatus = count == 0
                    ? "✅  No broken links found."
                    : $"⚠️  {count} broken link{(count == 1 ? "" : "s")} found:";
            }
        }
        catch (Exception ex)
        {
            Logger.Error("Manual broken-link scan failed", ex);
            finalStatus = $"Scan failed: {ex.Message}";
        }
        finally
        {
            FlushBrokenLinkBatch();
            if (ReferenceEquals(_brokenLinkScanCts, scanCts))
            {
                _brokenLinkScanCts = null;
                SetBrokenLinkScanBusy(isBusy: false);
                BrokenLinksStatus.Text = finalStatus;
            }

            scanCts.Dispose();
        }
    }

    private async void OnAutoFixBrokenLinks(object sender, RoutedEventArgs e)
    {
        if (_isBrokenLinkAutoFixing
            || _brokenLinkScanCts is not null
            || !_brokenLinkScanCompleted
            || _brokenLinkScanResults is not { Count: > 0 } currentResults)
        {
            return;
        }

        var entries = currentResults.ToArray();
        var confirmation = string.Join(
            Environment.NewLine,
            $"AutoFix will examine {entries.Length} broken movie link(s).",
            "Movie fixes consider a unique match in the same or adjacent year, including a trailing IMDb (tt...) tag.",
            "For IMDb-tagged targets, the .rplink name includes the (tt...) tag and points to the exact @Master.Movies file.",
            "Series fixes consider a unique same-decade title match and follow valid @Master.Series .rplink targets to their folders.",
            "A non-IMDb bracket suffix is removed only when a matching series target exists.",
            "Movie files are never renamed. Ambiguous matches, collisions, and non-movie links are left unchanged.",
            Environment.NewLine + "Continue?");
        if (!DarkMessageBox.Confirm(confirmation, "Confirm AutoFix", this))
            return;

        _isBrokenLinkAutoFixing = true;
        SetBrokenLinkScanBusy(isBusy: false);
        _webServer?.SuppressWatcher(TimeSpan.FromMinutes(5));
        BrokenLinksStatus.Text = $"AutoFixing {entries.Length} broken link(s)…";

        try
        {
            var fixer = new BrokenLinkAutoFixer(
                _config.AllResolvedMoviesPaths,
                _config.EffectiveVideoFileExtensions);
            IProgress<int> progress = new Progress<int>(processed =>
                BrokenLinksStatus.Text = $"AutoFixing broken links… {processed}/{entries.Length}");
            var results = await Task.Run(() =>
            {
                var fixedResults = new List<BrokenLinkAutoFixResult>(entries.Length);
                for (var index = 0; index < entries.Length; index++)
                {
                    fixedResults.Add(fixer.TryFix(entries[index].LinkFile));
                    var processed = index + 1;
                    if (processed % 16 == 0 || processed == entries.Length)
                        progress.Report(processed);
                }

                return fixedResults;
            });

            var repairedCount = results.Count(result => result.Changed);
            var alreadyResolvedCount = results.Count(result =>
                result.Outcome == BrokenLinkAutoFixOutcome.AlreadyResolved);
            var imdbTaggedCount = results.Count(result =>
                result.Changed && result.IsImdbTaggedTarget);
            var seriesFolderCount = results.Count(result =>
                result.Changed && result.IsSeriesFolderTarget);
            var indexFailures = 0;

            foreach (var result in results.Where(result => result.Changed))
            {
                try
                {
                    if (result.NewLinkPath is not null)
                    {
                        _webServer?.IndexRemoveUnderPath(result.OriginalLinkPath);
                        _webServer?.IndexAddOrUpdateFile(result.NewLinkPath);
                    }
                    else
                        _webServer?.IndexAddOrUpdateFile(result.OriginalLinkPath);
                }
                catch (Exception ex)
                {
                    indexFailures++;
                    Logger.Warning(
                        "BrokenLinkAutoFix",
                        $"Repaired link index update failed for '{result.NewLinkPath ?? result.OriginalLinkPath}': {ex.Message}");
                }
            }

            var resolvedPaths = results
                .Where(result => result.Changed
                    || result.Outcome == BrokenLinkAutoFixOutcome.AlreadyResolved)
                .Select(result => result.OriginalLinkPath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (_brokenLinkScanResults is { } visibleResults)
            {
                foreach (var entry in visibleResults
                    .Where(entry => resolvedPaths.Contains(entry.LinkFile))
                    .ToArray())
                {
                    visibleResults.Remove(entry);
                }
            }

            foreach (var result in results.Where(result => !result.Changed
                && result.Outcome != BrokenLinkAutoFixOutcome.AlreadyResolved))
            {
                Logger.Warning(
                    "BrokenLinkAutoFix",
                    $"Could not repair '{result.OriginalLinkPath}'. Outcome={result.Outcome}, Details='{result.Details ?? string.Empty}'");
            }

            if (Directory.Exists(_leftDir))
                PopulateLeftBrowser(_leftDir);
            if (Directory.Exists(_rightDir))
                PopulateRightBrowser(_rightDir);
            if (repairedCount > 0 || alreadyResolvedCount > 0)
                _ = RefreshStaleLinkBadgeAsync();

            var unresolvedCount = entries.Length - repairedCount - alreadyResolvedCount;
            var repairKinds = new List<string>();
            if (imdbTaggedCount > 0)
                repairKinds.Add($"{imdbTaggedCount} IMDb-tagged");
            if (seriesFolderCount > 0)
                repairKinds.Add($"{seriesFolderCount} series-folder");
            var repairDetails = repairKinds.Count > 0
                ? $" ({string.Join(", ", repairKinds)})"
                : string.Empty;
            var indexFailureDetails = indexFailures > 0
                ? $", {indexFailures} index update(s) failed"
                : string.Empty;
            BrokenLinksStatus.Text =
                $"AutoFix complete: repaired {repairedCount}{repairDetails}, "
                + $"{unresolvedCount} left for manual review{indexFailureDetails}.";
        }
        catch (Exception ex)
        {
            Logger.Error("Broken-link AutoFix failed", ex);
            BrokenLinksStatus.Text = $"AutoFix failed: {ex.Message}";
            DarkMessageBox.Show("AutoFix failed: " + ex.Message, "Error", this);
        }
        finally
        {
            _isBrokenLinkAutoFixing = false;
            SetBrokenLinkScanBusy(isBusy: false);
            UpdateBrokenLinkAutoFixButtonState();
        }
    }

    private BrokenLinkScanSummary ScanBrokenLinks(
        string root,
        IReadOnlyList<string> libraryRoots,
        CancellationToken cancellationToken,
        Action<BrokenScanEntry> reportBrokenLink)
    {
        var totalLinks = 0;
        var brokenCount = 0;
        var rootExists = false;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            rootExists = Directory.Exists(root);
            if (!rootExists)
                return new BrokenLinkScanSummary(false, false, 0, 0);

            var targetLookupCache = new RplinkHelper.TargetLookupCache(cancellationToken);
            foreach (var linkFile in EnumerateBrokenLinkFiles(root, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalLinks++;
                var diagnosis = DiagnoseLinkTarget(linkFile, libraryRoots, targetLookupCache);
                if (diagnosis.Exists)
                    continue;

                var entry = new BrokenScanEntry(
                    diagnosis.LinkFile,
                    diagnosis.StoredTargetText,
                    Path.GetDirectoryName(diagnosis.LinkFile) ?? root);
                brokenCount++;
                reportBrokenLink(entry);
                Logger.Warning(
                    "BrokenLinkScan",
                    $"Broken link detected. LinkFile='{diagnosis.LinkFile}', StoredTarget='{diagnosis.StoredTargetText}', ResolvedRawTarget='{diagnosis.ResolvedRawTarget}', InspectionStatus={diagnosis.InspectionStatus}, InspectionResolved='{diagnosis.InspectionResolvedTarget ?? string.Empty}', InspectionDetails='{diagnosis.InspectionDetails ?? string.Empty}', Normalized='{diagnosis.NormalizedTarget}', Mapped='{diagnosis.MappedTarget ?? string.Empty}', Accessible='{diagnosis.AccessibleTarget}', ExistsFile={diagnosis.ExistsAsFile}, ExistsDirectory={diagnosis.ExistsAsDirectory}, ParentDir='{diagnosis.ParentDirectory}', ParentExists={diagnosis.ParentExists}");
            }

            cancellationToken.ThrowIfCancellationRequested();
            return new BrokenLinkScanSummary(true, false, totalLinks, brokenCount);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new BrokenLinkScanSummary(rootExists, true, totalLinks, brokenCount);
        }
    }

    private static IEnumerable<string> EnumerateBrokenLinkFiles(string root, CancellationToken cancellationToken)
    {
        var pendingDirectories = new Stack<string>();
        var options = new EnumerationOptions
        {
            AttributesToSkip = 0,
            IgnoreInaccessible = false,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        pendingDirectories.Push(root);

        while (pendingDirectories.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = pendingDirectories.Pop();

            foreach (var file in Directory.EnumerateFiles(directory, "*" + RplinkHelper.Extension, options))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (RplinkHelper.IsRplinkFile(file))
                    yield return file;
            }

            foreach (var childDirectory in Directory.EnumerateDirectories(directory, "*", SearchOption.TopDirectoryOnly))
            {
                cancellationToken.ThrowIfCancellationRequested();
                pendingDirectories.Push(childDirectory);
            }
        }
    }

    private void UpdateBrokenLinkScanStatus()
    {
        UpdateBrokenLinkAutoFixButtonState();
        var count = _brokenLinkScanResults?.Count ?? 0;
        if (_brokenLinkScanCts is { } scanCts)
        {
            if (count == 0)
            {
                BrokenLinksStatus.Text = scanCts.IsCancellationRequested
                    ? "Cancelling scan…"
                    : "Scanning for broken links…";
            }
            else
            {
                var prefix = scanCts.IsCancellationRequested ? "Cancelling scan…" : "Scanning…";
                BrokenLinksStatus.Text = $"{prefix} {count} broken link{(count == 1 ? "" : "s")} found so far.";
            }

            return;
        }

        BrokenLinksStatus.Text = count == 0
            ? "✅  No broken links found."
            : $"⚠️  {count} broken link{(count == 1 ? "" : "s")} found:";
    }

    private void UpdateBrokenLinkAutoFixButtonState()
    {
        BrokenLinksAutoFixButton.IsEnabled = !_isBrokenLinkAutoFixing
            && _brokenLinkScanCts is null
            && _brokenLinkScanCompleted
            && (_brokenLinkScanResults?.Count ?? 0) > 0;
    }

    private void OnHideBrokenLinksPanel(object sender, RoutedEventArgs e)
        => BrokenLinksPanel.Visibility = Visibility.Collapsed;

    private void OnBrokenLinksPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = e.OriginalSource is DependencyObject source
            ? ItemsControl.ContainerFromElement(BrokenLinksList, source) as System.Windows.Controls.ListViewItem
            : null;

        BrokenLinksList.SelectedItem = item?.DataContext as BrokenScanEntry;
    }

    private void OnBrokenLinksContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (BrokenLinksList.SelectedItem is null)
            e.Handled = true;
    }

    private void OnDeleteBrokenLink(object sender, RoutedEventArgs e)
    {
        if (BrokenLinksList.SelectedItem is not BrokenScanEntry entry) return;
        try
        {
            File.Delete(entry.LinkFile);
            PopulateRightBrowser(_rightDir);
            RemoveBrokenScanEntryFromList(entry.LinkFile);
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Delete failed: " + ex.Message, "Error", this);
        }
    }

    private void OnRetargetBrokenLinkFromScan(object sender, RoutedEventArgs e)
        => RetargetBrokenLinkFromScan(isFolderLink: false);

    private void OnRetargetBrokenLinkAsSeriesFromScan(object sender, RoutedEventArgs e)
        => RetargetBrokenLinkFromScan(isFolderLink: true);

    private void RetargetBrokenLinkFromScan(bool isFolderLink)
    {
        if (BrokenLinksList.SelectedItem is not BrokenScanEntry entry)
            return;

        try
        {
            var defaultMoviesFolder = Path.Combine(_config.ResolvedMoviesPath, "@Master.Movies");
            var defaultSeriesFolder = Path.Combine(_config.ResolvedMoviesPath, "@Master.Series");
            var defaultAnimeFolder = Path.Combine(_config.ResolvedMoviesPath, "@Master.Anime");
            var fallbackFolder = Directory.Exists(_config.ResolvedMoviesPath) ? _config.ResolvedMoviesPath : string.Empty;
            var yearPrefix = GetLinkYearPrefix(entry.LinkFile);
            var decade = RplinkHelper.GetDecadeFolderName(Path.GetFileNameWithoutExtension(entry.LinkFile));

            string newTarget;
            if (isFolderLink)
            {
                var initialFolder = Directory.Exists(defaultSeriesFolder)
                    ? defaultSeriesFolder
                    : Directory.Exists(defaultAnimeFolder)
                        ? defaultAnimeFolder
                        : fallbackFolder;
                if (decade is not null)
                {
                    var seriesDecadeFolder = Path.Combine(defaultSeriesFolder, decade);
                    var animeDecadeFolder = Path.Combine(defaultAnimeFolder, decade);
                    if (Directory.Exists(seriesDecadeFolder))
                        initialFolder = seriesDecadeFolder;
                    else if (Directory.Exists(animeDecadeFolder))
                        initialFolder = animeDecadeFolder;
                }

                var folderDialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = "Select the new target folder",
                    InitialDirectory = initialFolder
                };

                if (folderDialog.ShowDialog(this) != true)
                    return;

                newTarget = folderDialog.FolderName;
            }
            else
            {
                var initialFolder = defaultMoviesFolder;
                if (decade is not null)
                {
                    var decadeFolder = Path.Combine(defaultMoviesFolder, decade);
                    if (Directory.Exists(decadeFolder))
                        initialFolder = decadeFolder;
                }

                var fileDialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Select the new target movie file",
                    CheckFileExists = true,
                    Multiselect = false,
                    Filter = BuildVideoFilter(yearPrefix),
                    InitialDirectory = Directory.Exists(initialFolder) ? initialFolder : fallbackFolder
                };

                if (fileDialog.ShowDialog(this) != true)
                    return;

                newTarget = fileDialog.FileName;
            }

            if (string.IsNullOrWhiteSpace(newTarget))
                return;

            var stored = RplinkHelper.MakeRelativeIfPossible(entry.LinkFile, newTarget);
            RplinkHelper.Create(entry.LinkFile, stored);
            _webServer?.IndexAddOrUpdateFile(entry.LinkFile);

            PopulateRightBrowser(_rightDir);
            RemoveBrokenScanEntryFromList(entry.LinkFile);
        }
        catch (Exception ex)
        {
            DarkMessageBox.Show("Retarget failed: " + ex.Message, "Error", this);
        }
    }

    private void RemoveBrokenScanEntryFromList(string linkFile)
    {
        if (BrokenLinksList.ItemsSource is ObservableCollection<BrokenScanEntry> current)
        {
            var entry = current.FirstOrDefault(item =>
                string.Equals(item.LinkFile, linkFile, StringComparison.OrdinalIgnoreCase));
            if (entry is not null)
                current.Remove(entry);

            UpdateBrokenLinkScanStatus();
        }

        _ = RefreshStaleLinkBadgeAsync();
    }

    private string? TryGetExistingLinkTargetPath(string rplinkPath)
    {
        var diagnosis = DiagnoseLinkTarget(rplinkPath);
        return diagnosis.ExistingTargetPath;
    }

    private LinkTargetDiagnosis DiagnoseLinkTarget(string rplinkPath) =>
        DiagnoseLinkTarget(rplinkPath, _config.AllResolvedMoviesPaths);

    private LinkTargetDiagnosis DiagnoseLinkTarget(
        string rplinkPath,
        IReadOnlyList<string> libraryRoots,
        RplinkHelper.TargetLookupCache? targetLookupCache = null)
    {
        var knownLibraryRoot = libraryRoots
            .Where(root => !string.IsNullOrWhiteSpace(root)
                && WebPathHelpers.IsUnderRoot(rplinkPath, root))
            .OrderByDescending(root => Path.GetFullPath(root).Length)
            .FirstOrDefault();
        var inspection = RplinkHelper.InspectTarget(rplinkPath, targetLookupCache, knownLibraryRoot);

        var storedTargetText = string.Empty;
        var resolvedRawTarget = inspection.ResolvedTarget ?? string.Empty;
        var normalizedTarget = string.Empty;
        string? mappedTarget = null;
        var accessibleTarget = inspection.ResolvedTarget ?? string.Empty;
        var existsAsFile = false;
        var existsAsDirectory = false;
        var parentDirectory = string.Empty;
        var parentExists = false;

        if (inspection.Status == RplinkHelper.RplinkTargetStatus.Resolved &&
            !string.IsNullOrWhiteSpace(inspection.ResolvedTarget))
        {
            existsAsDirectory = Directory.Exists(inspection.ResolvedTarget);
            existsAsFile = !existsAsDirectory;

            return new LinkTargetDiagnosis(
                rplinkPath,
                storedTargetText,
                resolvedRawTarget,
                inspection.Status,
                inspection.ResolvedTarget,
                inspection.Details,
                normalizedTarget,
                mappedTarget,
                accessibleTarget,
                existsAsFile,
                existsAsDirectory,
                parentDirectory,
                parentExists);
        }

        storedTargetText = RplinkHelper.TryReadStoredTargetText(rplinkPath) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(storedTargetText) && string.IsNullOrWhiteSpace(resolvedRawTarget))
        {
            return new LinkTargetDiagnosis(
                rplinkPath,
                storedTargetText,
                resolvedRawTarget,
                inspection.Status,
                inspection.ResolvedTarget,
                inspection.Details,
                normalizedTarget,
                mappedTarget,
                accessibleTarget,
                existsAsFile,
                existsAsDirectory,
                parentDirectory,
                parentExists);
        }

        var candidateTarget = !string.IsNullOrWhiteSpace(resolvedRawTarget)
            ? resolvedRawTarget
            : storedTargetText;

        normalizedTarget = NormalizeExternalPathArg(candidateTarget);
        var target = normalizedTarget;

        if (TryResolveMappedDrivePath(target, out var mappedTargetPath))
        {
            mappedTarget = mappedTargetPath;
            target = mappedTargetPath;
        }

        target = ResolveAccessibleTargetPath(target, libraryRoots);
        accessibleTarget = target;

        existsAsFile = File.Exists(target);
        existsAsDirectory = Directory.Exists(target);

        parentDirectory = Path.GetDirectoryName(target) ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(parentDirectory))
            parentExists = Directory.Exists(parentDirectory);

        return new LinkTargetDiagnosis(
            rplinkPath,
            storedTargetText,
            resolvedRawTarget,
            inspection.Status,
            inspection.ResolvedTarget,
            inspection.Details,
            normalizedTarget,
            mappedTarget,
            accessibleTarget,
            existsAsFile,
            existsAsDirectory,
            parentDirectory,
            parentExists);
    }

    // ── Reverse lookup: find all links pointing at a file (#5) ───────

    private void OnFindLinksForFile(object sender, RoutedEventArgs e)
    {
        if (LeftBrowser.SelectedItem is not BrowserEntry entry || entry.IsGoUp || entry.IsDirectory) return;

        Func<string, string[]?>? indexLookup = _webServer is { } ws2 ? ws2.GetIndexedLinkSourcesForFile : null;
        var dlg = new FindLinksDialog(entry.FullPath, _config.ResolvedMoviesPath, indexLookup) { Owner = this };
        dlg.ShowDialog();
    }

}
