using RemotePlay.Abstractions.Services;
using RemotePlay.VideoPlayer.Ipc;

namespace RemotePlay.Services;

internal sealed class AppConfigFactory : IAppConfigFactory
{
    public AppConfig CreateForSettingsApply(
        AppConfig currentConfig,
        int port,
        bool useHttps,
        string instanceName,
        double volume,
        double zoom,
        double audioBoost,
        double playbackSpeed,
        bool subtitlesEnabled,
        string preferredAudioLanguage,
        string preferredSubtitleLanguage,
        string secondarySubtitleLanguage,
        bool preferForcedSubtitles,
        PlaybackEndMode playbackEndBehavior,
        int playbackHistoryLimit,
        int libraryRescanDelayMinutes,
        int preferredDisplayIndex,
        bool startWithWindows,
        bool useTrayIcon,
        bool expertMode,
        bool debugMode,
        string updateSourcePath,
        int autoUpdateIntervalMinutes,
        string musicAudioDeviceId,
        string[] videoPaths,
        string[] musicPaths,
        bool enableThumbnailGeneration,
        int libraryPageSize,
        string[] ignoredLibraryFolders,
        string[] videoFileExtensions,
        string[] musicFileExtensions,
        int maxRequestsPerIpPerWindow,
        int rateLimitWindowSeconds,
        NetworkShareCredential[] networkShareCredentials,
        bool? fullscreenControlsEnabled = null,
        double? fullscreenControlsAutoHideDelaySeconds = null)
    {
        ArgumentNullException.ThrowIfNull(currentConfig);

        var controlsAutoHideDelay = fullscreenControlsAutoHideDelaySeconds
            ?? currentConfig.FullscreenControlsAutoHideDelaySeconds;
        if (!FullscreenControlsSettings.IsValidAutoHideDelaySeconds(controlsAutoHideDelay))
        {
            throw new ArgumentOutOfRangeException(
                nameof(fullscreenControlsAutoHideDelaySeconds),
                controlsAutoHideDelay,
                $"Fullscreen controls auto-hide delay must be between {FullscreenControlsSettings.MinimumAutoHideDelaySeconds} and {FullscreenControlsSettings.MaximumAutoHideDelaySeconds} seconds.");
        }

        return currentConfig with
        {
            Port                      = port,
            UseHttps                  = useHttps,
            InstanceName              = string.IsNullOrWhiteSpace(instanceName) ? currentConfig.InstanceName : instanceName.Trim(),
            Volume                    = volume,
            Zoom                      = zoom,
            AudioBoost                = audioBoost,
            PlaybackSpeed             = playbackSpeed,
            FullscreenControlsEnabled = fullscreenControlsEnabled ?? currentConfig.FullscreenControlsEnabled,
            FullscreenControlsAutoHideDelaySeconds = controlsAutoHideDelay,
            SubtitlesEnabled          = subtitlesEnabled,
            PreferredAudioLanguage    = preferredAudioLanguage,
            PreferredSubtitleLanguage = preferredSubtitleLanguage,
            SecondarySubtitleLanguage = secondarySubtitleLanguage,
            PreferForcedSubtitles     = preferForcedSubtitles,
            PlaybackEndBehavior       = playbackEndBehavior,
            PlaybackHistoryLimit      = playbackHistoryLimit,
            LibraryRescanDelayMinutes = libraryRescanDelayMinutes,
            PreferredDisplayIndex     = preferredDisplayIndex,
            StartWithWindows          = startWithWindows,
            UseTrayIcon               = useTrayIcon,
            ExpertMode                = expertMode,
            DebugMode                 = debugMode,
            UpdateSourcePath          = updateSourcePath.Trim(),
            AutoUpdateIntervalMinutes = Math.Max(0, autoUpdateIntervalMinutes),
            MusicAudioDeviceId        = musicAudioDeviceId ?? string.Empty,
            AdditionalMoviesPaths     = videoPaths ?? [],
            AdditionalMusicPaths      = musicPaths ?? [],
            EnableThumbnailGeneration = enableThumbnailGeneration,
            LibraryPageSize           = Math.Clamp(libraryPageSize, 25, 1000),
            IgnoredLibraryFolders     = ignoredLibraryFolders ?? [],
            VideoFileExtensions       = videoFileExtensions ?? [],
            MusicFileExtensions       = musicFileExtensions ?? [],
            MaxRequestsPerIpPerWindow = Math.Max(0, maxRequestsPerIpPerWindow),
            RateLimitWindowSeconds    = Math.Max(1, rateLimitWindowSeconds),
            NetworkShareCredentials   = networkShareCredentials ?? [],
        };
    }

    public AppConfig CreateForPlaybackPreferences(
        AppConfig currentConfig,
        double volume,
        double brightness,
        double sharpness,
        double zoom,
        double audioBoost,
        double playbackSpeed,
        bool subtitlesEnabled,
        double contrast = 1,
        double gamma = 1,
        string videoFraming = "fit")
    {
        ArgumentNullException.ThrowIfNull(currentConfig);

        return currentConfig with
        {
            Volume           = volume,
            Brightness       = brightness,
            Contrast         = contrast,
            Gamma            = gamma,
            Sharpness        = sharpness,
            Zoom             = zoom,
            VideoFraming     = videoFraming,
            AudioBoost       = audioBoost,
            PlaybackSpeed    = playbackSpeed,
            SubtitlesEnabled = subtitlesEnabled,
        };
    }
}
