using RemotePlay.Models;
using RemotePlay.Services;
using System.Diagnostics.CodeAnalysis;

namespace RemotePlay;

[ExcludeFromCodeCoverage]
internal sealed class WebServerCallbacks
{
    public required Action<string> Play { get; init; }
    public Action<string, double>? PlayAtPosition { get; init; }
    public Action<string, string> PlayNamed { get; init; } = (_, _) => { };
    public required Action Stop { get; init; }
    public required Action Pause { get; init; }
    public required Func<PlaybackStatus> GetStatus { get; init; }
    public required Action<double> Seek { get; init; }
    public required Action<double> Skip { get; init; }
    public required Action<double> SetVolume { get; init; }
    public required Action ToggleMute { get; init; }
    public required Action<double> SetBrightness { get; init; }
    public required Action<double> SetContrast { get; init; }
    public required Action<double> SetGamma { get; init; }
    public required Action<double> SetSharpness { get; init; }
    public required Action<double> SetSaturation { get; init; }
    public required Action<double> SetZoom { get; init; }
    public required Action<string> SetVideoFraming { get; init; }
    public required Action<double> SetAudioBoost { get; init; }
    public required Action<double> SetPlaybackSpeed { get; init; }
    public required Action ToggleSubtitles { get; init; }
    public required Action<int> SetAudioTrack { get; init; }
    public required Action<int> SetSubtitleTrack { get; init; }
    public required Action<int> SeekToChapter { get; init; }
    public required Action<int> SetEqPreset { get; init; }
    public required Action<int> SetReverbPreset { get; init; }
    public required Action<int> PlayAdjacent { get; init; }
    public required Action<string> Enqueue { get; init; }
    public required Action<string> RemoveFromQueue { get; init; }
    public required Action<string, int> MoveQueueItem { get; init; }
    public required Action ClearQueue { get; init; }
    public required Action<string> ClearPlaybackHistory { get; init; }
    public required Action<string, bool> MarkWatchedHistory { get; init; }
    public required Func<DisplayDiagnostics> GetDisplayDiagnostics { get; init; }
    public required Action FixAudio { get; init; }

    // ── Music (WPF MediaPlayer, not VLC) ─────────────────────────────────────
    public required Action<string, double>        PlayMusic      { get; init; }
    public required Action                PauseMusic     { get; init; }
    public required Action                StopMusic      { get; init; }
    public required Func<MusicStatus>     GetMusicStatus { get; init; }
    public required Action<double>        SeekMusic      { get; init; }
    public required Action<double>        SetMusicVolume { get; init; }
    public required Action<double>        SetMusicBoost  { get; init; }
    public required Action<string?>       SetMusicNextTrack { get; init; }
    public required Action<int>           SetMusicReverbPreset { get; init; }
    public required Action<double>        SetMusicReverbStrength { get; init; }
    public required Action<double>        SetMusicReverbDryLevel { get; init; }
    public required Action<double>        SetMusicReverbPreDelayMs { get; init; }
    public required Action<bool>          SetMusicReverbBypass { get; init; }
    public required Action<int>           SetMusicEqPreset     { get; init; }
    public required Action<int>           SetMusicVocalRemovalMode { get; init; }

    // ── Radio ─────────────────────────────────────────────────────────────────
    public required Func<string, string, string, int, int, Task<List<RadioStation>>> RadioSearch        { get; init; }
    public required Func<int, int, Task<List<RadioStation>>>                          RadioTopStations   { get; init; }
    public Func<Task<int?>>                                                     RadioStationCount { get; init; } = () => Task.FromResult<int?>(null);
    public required Func<string, Task<List<string>>>                           RadioGetTags       { get; init; }
    public required Func<Task<List<(string Code, string Name)>>>                RadioGetCountries  { get; init; }
    public required Action<string, string>                                      RadioPlay          { get; init; }
    public required Action                                                      RadioStop          { get; init; }
    public required Action<double>                                              RadioSetVolume     { get; init; }
    public required Action<double>                                              RadioSetBoost      { get; init; }
    public Func<double, bool>                                                   RadioSeek          { get; init; } = _ => false;
    public required Func<RadioStatus>                                           RadioGetStatus     { get; init; }
    public required Func<List<RadioStation>>                                    RadioGetFavorites  { get; init; }
    public required Action<RadioStation>                                        RadioToggleFavorite{ get; init; }
    public required Func<string, bool>                                          RadioIsFavorite    { get; init; }
    public required Func<string, bool>                                          RadioIsFavoriteByUrl { get; init; }
    public required Func<string, string, bool>                                  RadioIsFavoriteByName { get; init; }
    public required Action                                                      RadioNotifyAlive   { get; init; }
    public required Func<string, string, Task<string>>                          RadioResolveUrl    { get; init; }
    public required Action<int>                                                 RadioSetReverbPreset { get; init; }
    public required Action<int>                                                 RadioSetEqPreset     { get; init; }

    // ── Settings ────────────────────────────────────────────────────────────────
    public required Action<bool>                                                SaveExpertMode     { get; init; }
    public required Action<bool>                                                SaveDebugMode      { get; init; }

    /// <summary>Saves updated config fields that can be changed from the web UI (excludes Port/UseHttps).</summary>
    public required Action<AppConfig>                                           SaveSettings       { get; init; }

    /// <summary>Requests a full application restart (shutdown + relaunch).</summary>
    public required Action                                                      RestartApp         { get; init; }

    /// <summary>
    /// Restarts only the web server in-process (stop listener, reload config, start listener on new port).
    /// No app shutdown. Invoked by the WebUI REBOOT button.
    /// </summary>
    public required Action                                                      RestartServer      { get; init; }
}
