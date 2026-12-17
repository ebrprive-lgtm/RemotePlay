using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Media.Animation;
using LibVLCSharp.Shared;
using LibVLCSharp.Shared.Structures;
using RemotePlay.Helpers;
using RemotePlay.Models;
using System.Diagnostics.CodeAnalysis;

namespace RemotePlay;

public partial class MainWindow
{    private void SetVolume(double volume)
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

    private void SetContrast(double contrast)
    {
        Dispatcher.Invoke(() =>
        {
            _contrast = Math.Clamp(contrast, 0.5, 1.5);
            ApplyBrightnessOverlay();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoContrastIsolated();

            SaveCurrentMoviePreferences();
            SavePlaybackPreferences();
        });
    }

    private void SetGamma(double gamma)
    {
        Dispatcher.Invoke(() =>
        {
            _gamma = Math.Clamp(gamma, 0.5, 1.5);
            ApplyBrightnessOverlay();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoGammaIsolated();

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

    private void SetVideoFraming(string videoFraming)
    {
        if (!VideoFramingMapper.TryNormalize(videoFraming, out var normalizedFraming))
        {
            Logger.Warning("VideoPlayback", $"Unsupported video framing mode: {videoFraming}");
            return;
        }

        Dispatcher.Invoke(() =>
        {
            _videoFraming = normalizedFraming;
            ApplyVideoZoom();
            if (_videoPlayerManager is { IsProcessRunning: true, IsConnected: true })
                UpdateVideoFramingIsolated();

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
            Contrast = _contrast,
            Gamma = _gamma,
            Sharpness = _sharpness,
            Saturation = _saturation,
            Zoom = _zoom,
            VideoFraming = _videoFraming,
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

            // Keep VLC in auto-fit mode and use a visual transform for framing and zoom.
            _mediaPlayer.Scale = 0f;

            var width = Math.Max(0, VideoPlayer.ActualWidth);
            var height = Math.Max(0, VideoPlayer.ActualHeight);
            var videoTrack = _codecInfo?.VideoTracks.FirstOrDefault();
            var framingScale = VideoFramingMapper.GetScale(
                _videoFraming,
                videoTrack?.Width ?? 0,
                videoTrack?.Height ?? 0,
                width,
                height);
            var scale = zoom * framingScale;

            if (Math.Abs(scale - 1) < 0.0001)
            {
                VideoPlayer.RenderTransform = System.Windows.Media.Transform.Identity;
                return;
            }

            VideoPlayer.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
            VideoPlayer.RenderTransform = new System.Windows.Media.ScaleTransform(scale, scale);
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
            var adjustments = VideoAdjustmentMapper.Map(_brightness, _saturation, _contrast, _gamma);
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

        var sharpness = VideoSharpnessMapper.Map(_sharpness);
        if (!sharpness.Enabled)
            return;

        media.AddOption($":video-filter={VideoSharpnessMapper.FilterChain}");
        media.AddOption($":sharpen-sigma={sharpness.Sigma.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}");
        Logger.Info($"[Video] Sharpness enabled: slider={_sharpness:0.##}, sigma={sharpness.Sigma:0.##}");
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
            _subtitlesEnabled,
            _contrast,
            _gamma,
            _videoFraming);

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
