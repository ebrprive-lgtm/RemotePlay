using Xunit;

namespace RemotePlay.Tests;

public sealed partial class WebAssetRegressionTests
{
    [Fact]
    public void MovieCardsRemainClickableForPlayback()
    {
        var appJs = ReadConcatenatedAppJs();

        Assert.Contains("const action = isPlaying ? '' : ' onclick=\"onCardClick(event,", appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void MovieCardClickLaunchesPlaybackEndpoint()
    {
        var appJs = ReadConcatenatedAppJs();

        Assert.Contains("/api/video/play?path=", appJs, StringComparison.Ordinal);
    }

    [Fact]
    public void TrackOptionsCardIsHiddenWhenNoChapterControlsAreAvailable()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var html = ReadWebAsset("index.html");
        var css = ReadWebAsset("styles.css");
        var controlsStart = playbackJs.IndexOf("function updateTrackControls(s) {", StringComparison.Ordinal);
        var controlsEnd = playbackJs.IndexOf("function renderTrackSelect(", controlsStart, StringComparison.Ordinal);
        Assert.True(controlsStart >= 0 && controlsEnd > controlsStart);

        var controls = playbackJs[controlsStart..controlsEnd];
        AssertContainsAll(
            controls,
            "const showAudio = audioTracks.length > 1;",
            "audioGroup.style.display = showAudio ? 'grid' : 'none';",
            "const showSubtitles = subtitleTracks.some((t) => Number(t.id) >= 0);",
            "subtitleGroup.style.display = showSubtitles ? 'grid' : 'none';",
            "const showAny = showChapters;",
            "document.getElementById('options-card').style.display = showAny ? 'flex' : 'none';");
        Assert.DoesNotContain("showAny || playbackActive", controls, StringComparison.Ordinal);

        var audioCardStart = html.IndexOf("<div class=\"control-title media-control-title\">Audio</div>", StringComparison.Ordinal);
        var volumeRowStart = html.IndexOf("<span class=\"slider-wrap audio-volume-row\">", StringComparison.Ordinal);
        var audioGroupStart = html.IndexOf("<div id=\"audio-track-group\"", StringComparison.Ordinal);
        var subtitleGroupStart = html.IndexOf("<div id=\"subtitle-track-group\"", StringComparison.Ordinal);
        var equalizerStart = html.IndexOf("<div class=\"eq-reverb-row\">", audioGroupStart, StringComparison.Ordinal);
        var displayCardStart = html.IndexOf("<div class=\"display-heading-row\">", StringComparison.Ordinal);
        var optionsCardStart = html.IndexOf("<div id=\"options-card\"", StringComparison.Ordinal);
        Assert.True(
            audioCardStart >= 0 &&
            volumeRowStart > audioCardStart &&
            volumeRowStart < audioGroupStart &&
            audioGroupStart > audioCardStart &&
            subtitleGroupStart > audioGroupStart &&
            equalizerStart > subtitleGroupStart &&
            equalizerStart < displayCardStart &&
            displayCardStart < optionsCardStart);
        Assert.DoesNotContain("id=\"audio-track-group\"", html[optionsCardStart..], StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"subtitle-track-group\"", html[optionsCardStart..], StringComparison.Ordinal);
        Assert.Contains("<span class=\"icon-caption\">Volume</span>", html[volumeRowStart..audioGroupStart], StringComparison.Ordinal);
        Assert.Contains("Audio track</div>", html[audioGroupStart..displayCardStart], StringComparison.Ordinal);
        AssertContainsAll(
            html[subtitleGroupStart..equalizerStart],
            "class=\"audio-setting-icon\"",
            "<span>Subtitles</span>");
        AssertContainsAll(
            html[equalizerStart..displayCardStart],
            "class=\"eq-select-label audio-setting-label\"",
            "class=\"audio-setting-icon\"",
            "<span>Equalizer</span>");
        AssertContainsAll(
            css,
            "#media-controls .audio-volume-row{grid-template-columns:7.5rem minmax(0,1fr) 3rem;gap:.28rem}",
            "#media-controls .audio-volume-row #volume-icon-btn{width:100%;height:24px;justify-content:flex-start}",
            ".audio-setting-row{display:grid;grid-template-columns:7.5rem minmax(0,1fr);align-items:center;gap:.28rem;width:100%}",
            ".audio-setting-label{display:flex;align-items:center;gap:.35rem;white-space:nowrap}",
            ".audio-setting-icon{width:20px;height:20px;flex:0 0 auto",
            "#media-controls #eq-select-wrap{display:grid;grid-template-columns:7.5rem minmax(0,1fr);align-items:center;gap:.28rem;width:100%}");
    }

    [Fact]
    public void PlaybackProfilesAreInThePlayerHeaderWithSaveInstructionsAndTooltips()
    {
        var html = ReadWebAsset("index.html");
        var headerStart = html.IndexOf("<div class=\"player-top\">", StringComparison.Ordinal);
        var headerEnd = html.IndexOf("<div id=\"speed-row\">", headerStart, StringComparison.Ordinal);
        var controlsStart = html.IndexOf("<div id=\"media-controls\">", headerEnd, StringComparison.Ordinal);
        var controlsEnd = html.IndexOf("<div id=\"error\">", controlsStart, StringComparison.Ordinal);
        Assert.True(headerStart >= 0 && headerEnd > headerStart && controlsStart > headerEnd && controlsEnd > controlsStart);

        var playerHeader = html[headerStart..headerEnd];
        AssertContainsAll(
            playerHeader,
            "id=\"player-profile-controls\"",
            ">Profile</span>",
            "id=\"profile-instructions\"",
            "Click/tap to apply &middot; hold 0.6s to save",
            "title=\"Click or tap to apply Profile 1. Press and hold for 0.6 seconds to save current settings to Profile 1.\"",
            "aria-describedby=\"profile-instructions\"",
            "onpointerdown=\"profilePointerDown(event,1)\"",
            "onclick=\"profileClick(event,1)\"");
        Assert.DoesNotContain("profile-btn", html[controlsStart..controlsEnd], StringComparison.Ordinal);
    }

    [Fact]
    public void DiagnosticsProbeTheActiveLocalVideoForTrackInformation()
    {
        var diagnosticsJs = ReadWebAsset("app-diagnostics.js");

        AssertContainsAll(
            diagnosticsJs,
            "const localVideoActive = Boolean(",
            "const query = new URLSearchParams({ path: localVideoState.path });",
            "'/api/video/codec-info?' + query.toString()",
            "Track information unavailable:",
            "The media probe found no video tracks in this file.",
            "The media probe found no audio tracks in this file.",
            "Browser-aware audio compatibility selection requested",
            "Supported audio may be streamed or remuxed; other audio is converted to stereo AAC.",
            "'Browser audio codecs'");
    }

    [Fact]
    public void LocalVideoSurfacePreservesServerPlaybackAndStartsWithinTheUserGesture()
    {
        var html = ReadWebAsset("index.html");
        var appJs = ReadConcatenatedAppJs();
        var playbackJs = ReadWebAsset("app-playback.js");
        var css = ReadWebAsset("styles.css");
        var nowPlayingStart = html.IndexOf("<div id=\"now-playing-bar\">", StringComparison.Ordinal);
        var surfaceStart = html.IndexOf("<section id=\"local-video-surface\"", StringComparison.Ordinal);
        var playerTopStart = nowPlayingStart < 0
            ? -1
            : html.IndexOf("<div class=\"player-top\">", nowPlayingStart, StringComparison.Ordinal);
        var surfaceEnd = surfaceStart < 0 ? -1 : html.IndexOf("</section>", surfaceStart, StringComparison.Ordinal);
        Assert.True(
            nowPlayingStart >= 0 && surfaceStart > nowPlayingStart && surfaceEnd > surfaceStart && playerTopStart > surfaceStart,
            "The Local Video surface should be inside the player dock, above its controls.");

        var surface = html[surfaceStart..surfaceEnd];
        var stageStart = surface.IndexOf("<div id=\"local-video-stage\"", StringComparison.Ordinal);
        var stageEnd = stageStart < 0
            ? -1
            : surface.IndexOf("</div>", stageStart, StringComparison.Ordinal);
        var thumbnailOverlayButton = surface.IndexOf("id=\"local-video-thumbnail-overlay\"", StringComparison.Ordinal);
        Assert.True(
            stageStart >= 0 && thumbnailOverlayButton > stageStart && stageEnd > thumbnailOverlayButton,
            "The fullscreen return overlay must stay inside the element that enters fullscreen.");
        var videoStart = surface.IndexOf("<video", stageStart, StringComparison.Ordinal);
        var videoEnd = videoStart < 0
            ? -1
            : surface.IndexOf("</video>", videoStart, StringComparison.Ordinal);
        Assert.True(videoStart >= 0 && videoEnd > videoStart);
        Assert.DoesNotContain("controls", surface[videoStart..videoEnd], StringComparison.Ordinal);
        AssertContainsAll(
            surface,
            "id=\"local-video-element\"",
            "playsinline",
            "preload=\"metadata\"",
            "aria-label=\"Local video player\"",
            "id=\"local-video-expand-overlay\"",
            "onclick=\"toggleLocalVideoFullscreen()\"",
            "aria-label=\"Expand Local Video to fullscreen\"",
            "id=\"local-video-expand-prompt\"",
            "Tap to expand",
            "id=\"local-video-thumbnail-overlay\"",
            "onclick=\"exitLocalVideoFullscreen()\"",
            "id=\"local-video-thumbnail-prompt\"",
            "id=\"local-video-thumbnail-prompt-label\"",
            "Tap to go to thumbnail",
            "id=\"local-video-transcode-indicator\"",
            "class=\"local-video-transcode-spinner\"",
            "aria-live=\"polite\"",
            "Preparing tablet-compatible audio",
            "id=\"local-video-transcode-cancel\"",
            "onclick=\"cancelLocalVideoTranscode()\"",
            "onclick=\"playLocalVideoOnServer()\"");
        Assert.DoesNotContain("id=\"local-video-fullscreen-exit\"", surface, StringComparison.Ordinal);
        Assert.DoesNotContain("Back to small player", surface, StringComparison.Ordinal);
        Assert.DoesNotContain("id=\"local-video-audio-enable\"", surface, StringComparison.Ordinal);
        Assert.DoesNotContain("onclick=\"stop()\"", surface, StringComparison.Ordinal);
        AssertContainsAll(
            css,
            ".local-video-stage{",
            "width:min(100%,320px)",
            "max-height:180px",
            ".local-video-expand-overlay{",
            ".local-video-expand-overlay[hidden]{display:none!important}",
            ".local-video-thumbnail-overlay{",
            ".local-video-thumbnail-overlay[hidden]{display:none!important}",
            ".local-video-transcode-indicator{position:absolute;",
            ".local-video-transcode-indicator[hidden]{display:none!important}",
            "pointer-events:none",
            ".local-video-transcode-spinner{",
            "animation:local-video-transcode-spin .8s linear infinite",
            "@keyframes local-video-transcode-spin{to{transform:rotate(360deg)}}",
            ".local-video-transcode-spinner{animation:none}",
            ".local-video-overlay-prompt.is-faded{opacity:0;transform:scale(.94)}",
            "transition:opacity .45s ease,transform .45s ease",
            "#local-video-stage:fullscreen",
            "#local-video-stage:fullscreen .local-video-expand-overlay",
            "body.local-video-css-fullscreen #local-video-surface{",
            "body.local-video-css-fullscreen #local-video-element{",
            "cursor:zoom-in",
            "cursor:zoom-out");
        Assert.DoesNotContain(".local-video-fullscreen-exit", css, StringComparison.Ordinal);
        AssertContainsAll(
            appJs,
            "if (isPlayLocal())",
            "if (_playLocalVideo(p, title, _resolveVideoLinkPath(p, linkPath), {",
            "await api('/api/video/play?path='");

        var localPlayStart = playbackJs.IndexOf("function _playLocalVideo(", StringComparison.Ordinal);
        var localPlayEnd = localPlayStart < 0
            ? -1
            : playbackJs.IndexOf("function stopLocalVideo()", localPlayStart, StringComparison.Ordinal);
        Assert.True(localPlayStart >= 0 && localPlayEnd > localPlayStart, "The Local Video launch flow should exist.");
        var localPlay = playbackJs[localPlayStart..localPlayEnd];
        var mediaPlay = localPlay.IndexOf("video.play()", StringComparison.Ordinal);
        var playbackCleanup = localPlay.IndexOf("_stopAllPlaybackForNewStart()", StringComparison.Ordinal);
        Assert.True(mediaPlay >= 0 && playbackCleanup > mediaPlay,
            "Local video must start before asynchronous playback cleanup to preserve browser user activation.");
        Assert.Contains("'/api/video/stream?' + query.toString()", localPlay, StringComparison.Ordinal);

        var cleanupRestoreStart = localPlay.IndexOf(".then(() => {", playbackCleanup, StringComparison.Ordinal);
        var cleanupRestoreEnd = cleanupRestoreStart < 0
            ? -1
            : localPlay.IndexOf(".catch((error) => {", cleanupRestoreStart, StringComparison.Ordinal);
        Assert.True(
            cleanupRestoreStart > playbackCleanup && cleanupRestoreEnd > cleanupRestoreStart,
            "Local playback cleanup should restore the player dock before marking the stream active.");
        AssertContainsAll(
            localPlay[cleanupRestoreStart..cleanupRestoreEnd],
            "if (_localVideoState?.generation !== generation) return;",
            "_syncLocalVideoSurfaceVisibility();",
            "fetch('/api/local-playing', { method: 'POST', body: 'true' })");

        var serverPlayStart = appJs.IndexOf("async function play(p, name, linkPath)", StringComparison.Ordinal);
        var localRouteStart = appJs.IndexOf("if (isPlayLocal())", serverPlayStart, StringComparison.Ordinal);
        var serverRouteStart = appJs.IndexOf("await api('/api/video/play?path='", localRouteStart, StringComparison.Ordinal);
        Assert.True(serverPlayStart >= 0 && localRouteStart > serverPlayStart && serverRouteStart > localRouteStart);
        var localRoute = appJs[localRouteStart..serverRouteStart];
        Assert.Contains("_playLocalVideo(", localRoute, StringComparison.Ordinal);
        Assert.Contains("return;", localRoute, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/video/play", localRoute, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoExpandOverlayOpensFullscreenAndEnablesNativeControlsThere()
    {
        var html = ReadWebAsset("index.html");
        var playbackJs = ReadWebAsset("app-playback.js");
        var fullscreenStateStart = playbackJs.IndexOf(
            "function _renderLocalVideoFullscreenState()",
            StringComparison.Ordinal);
        var fullscreenStart = playbackJs.IndexOf(
            "async function toggleLocalVideoFullscreen()",
            fullscreenStateStart,
            StringComparison.Ordinal);
        var resumeStart = fullscreenStart < 0
            ? -1
            : playbackJs.IndexOf("function updateResumePrompt", fullscreenStart, StringComparison.Ordinal);
        Assert.True(
            fullscreenStateStart >= 0 && fullscreenStart > fullscreenStateStart && resumeStart > fullscreenStart);
        AssertContainsAll(
            html,
            "id=\"local-video-expand-overlay\"",
            "onclick=\"toggleLocalVideoFullscreen()\"");

        var fullscreenStateHandler = playbackJs[fullscreenStateStart..fullscreenStart];
        AssertContainsAll(
            fullscreenStateHandler,
            "video.controls = isFullscreen;",
            "expandOverlay.hidden = isFullscreen;",
            "thumbnailOverlay.hidden = !isFullscreen;");
        Assert.DoesNotContain("exitButton", fullscreenStateHandler, StringComparison.Ordinal);
        AssertContainsAll(
            playbackJs,
            "const LOCAL_VIDEO_OVERLAY_AUTOHIDE_MS = 1500;",
            "function _showLocalVideoOverlayPrompt()",
            "prompt.classList.add('is-faded');",
            "stage?.addEventListener('pointerdown', _showLocalVideoOverlayPrompt, { passive: true });",
            "stage?.addEventListener('pointermove', _showLocalVideoOverlayPrompt, { passive: true });");
        AssertContainsAll(
            playbackJs,
            "function _renderLocalVideoFullscreenOverlayStatus(state = _localVideoState)",
            "const isTranscoding = Boolean(",
            "isFullscreen &&",
            "state?.transcodeProgress?.isTranscoding",
            "!state.transcodeProgress.isComplete",
            "transcodeIndicator.hidden = !isTranscoding;",
            "promptLabel.textContent = 'Tap to go to thumbnail';",
            "thumbnailOverlay.setAttribute(",
            "Return to the Local Video thumbnail");
        var overlayStatusStart = playbackJs.IndexOf(
            "function _renderLocalVideoFullscreenOverlayStatus(",
            StringComparison.Ordinal);
        var overlayStatusEnd = playbackJs.IndexOf(
            "function _renderLocalVideoFullscreenState()",
            overlayStatusStart,
            StringComparison.Ordinal);
        Assert.True(overlayStatusStart >= 0 && overlayStatusEnd > overlayStatusStart);
        Assert.DoesNotContain(
            "_formatLocalVideoTranscodeStatus(",
            playbackJs[overlayStatusStart..overlayStatusEnd],
            StringComparison.Ordinal);
        var overlayPromptStart = playbackJs.IndexOf(
            "function _showLocalVideoOverlayPrompt()",
            StringComparison.Ordinal);
        var overlayPromptEnd = playbackJs.IndexOf(
            "function _renderLocalVideoFullscreenOverlayStatus(",
            overlayPromptStart,
            StringComparison.Ordinal);
        Assert.True(overlayPromptStart >= 0 && overlayPromptEnd > overlayPromptStart);
        Assert.DoesNotContain(
            "transcodeProgress",
            playbackJs[overlayPromptStart..overlayPromptEnd],
            StringComparison.Ordinal);

        var fullscreenHandler = playbackJs[fullscreenStart..resumeStart];
        AssertContainsAll(
            fullscreenHandler,
            "if (_isLocalVideoFullscreen(stage, video))",
            "await document.exitFullscreen();",
            "await stage.requestFullscreen();",
            "document.body.classList.add('local-video-css-fullscreen')",
            "async function exitLocalVideoFullscreen()",
            "video.webkitExitFullscreen();");
        Assert.DoesNotContain("handleLocalVideoClick", playbackJs, StringComparison.Ordinal);
    }

    [Fact]
    public void ServerToLocalHandoffKeepsCompactPlayerExpandable()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var css = ReadWebAsset("styles.css");

        var syncStart = playbackJs.IndexOf("function _syncLocalVideoModeToggle()", StringComparison.Ordinal);
        var syncEnd = syncStart < 0
            ? -1
            : playbackJs.IndexOf("function _syncLocalVideoSurfaceVisibility()", syncStart, StringComparison.Ordinal);
        Assert.True(syncStart >= 0 && syncEnd > syncStart);
        AssertContainsAll(
            playbackJs[syncStart..syncEnd],
            "document.body.classList.toggle('local-video-handoff-pending', _localVideoHandoffPending);",
            "'local-video-server-handoff-pending',",
            "_localVideoHandoffPending && _localVideoState?.handoff === 'server-to-local'");
        AssertContainsAll(
            css,
            "body.local-video-handoff-pending:not(.local-video-server-handoff-pending) #local-video-stage,",
            "body.local-video-handoff-pending #transport-controls,");
    }

    [Fact]
    public void ServerToLocalHandoffStartsFullscreenAfterLocalPlayerSetup()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var handoffStart = playbackJs.IndexOf("function _handoffServerVideoToLocal()", StringComparison.Ordinal);
        var handoffEnd = handoffStart < 0
            ? -1
            : playbackJs.IndexOf(
                "async function _handoffLocalVideoToServer(forcePlay = false)",
                handoffStart,
                StringComparison.Ordinal);
        Assert.True(handoffStart >= 0 && handoffEnd > handoffStart);

        var handoff = playbackJs[handoffStart..handoffEnd];
        var playStart = handoff.IndexOf("const started = _playLocalVideo(", StringComparison.Ordinal);
        var failedStart = playStart < 0
            ? -1
            : handoff.IndexOf("if (!started || !_localVideoState)", playStart, StringComparison.Ordinal);
        var fullscreenStart = failedStart < 0
            ? -1
            : handoff.IndexOf("void toggleLocalVideoFullscreen();", failedStart, StringComparison.Ordinal);

        Assert.True(
            playStart >= 0 && failedStart > playStart && fullscreenStart > failedStart,
            "A successful Server-to-Local handoff must enter fullscreen after setting up the Local player.");
    }

    [Fact]
    public void LocalVideoTranscodeCancellationStopsPlaybackAndPreservesTouchCompatibility()
    {
        var playbackJs = ReadWebAsset("app-playback.js");

        AssertContainsAll(
            playbackJs,
            "query.set('audioCompat', 'auto');",
            "query.set('audioCodecs', supportedAudioCodecs.join(','));",
            "query.set('playbackId', playbackTelemetryId);",
            "function _sendLocalVideoTiming(state, eventName, source = '')",
            "video.requestVideoFrameCallback",
            "_sendLocalVideoTiming(state, 'loadeddata');",
            "'[LOCAL-PLAYBACK] id='",
            "function _getLocalVideoSupportedAudioCodecs(video)",
            "audioCompatibilityRequested: touchClient",
            "state.audioCompatibilityRequested",
            "The tablet-compatible Local stream failed. Check FFmpeg on the RemotePlay host, or choose Play on Server if the video codec is unsupported.",
            "Number(navigator.maxTouchPoints) > 0",
            "async function cancelLocalVideoTranscode()",
            "!state.transcodeProgress?.isTranscoding",
            "state.transcodeCancelPending = true;",
            "function _requestLocalVideoTranscodeCancellation(state)",
            "void _cancelLocalVideoTranscodeOnServer(state).catch((error) =>",
            "'/api/video/transcode-cancel?'",
            "if (!state?.path || mediaError?.code === 1 || state.transcodeCancelPending) return;");
        Assert.DoesNotContain("function enableLocalVideoAudio()", playbackJs, StringComparison.Ordinal);
        Assert.DoesNotContain("audioGestureRequired", playbackJs, StringComparison.Ordinal);

        var cancelStart = playbackJs.IndexOf("async function cancelLocalVideoTranscode()", StringComparison.Ordinal);
        var cancelEnd = cancelStart < 0
            ? -1
            : playbackJs.IndexOf("async function _pollLocalVideoTranscodeStatus", cancelStart, StringComparison.Ordinal);
        Assert.True(cancelStart >= 0 && cancelEnd > cancelStart);
        var cancelHandler = playbackJs[cancelStart..cancelEnd];
        var requestStart = cancelHandler.IndexOf(
            "const cancellationRequest = _cancelLocalVideoTranscodeOnServer(state).then(",
            StringComparison.Ordinal);
        var stopPlayback = requestStart < 0
            ? -1
            : cancelHandler.IndexOf("await stop();", requestStart, StringComparison.Ordinal);
        var awaitCancellation = stopPlayback < 0
            ? -1
            : cancelHandler.IndexOf(
                "const cancellationError = await cancellationRequest;",
                stopPlayback,
                StringComparison.Ordinal);
        Assert.True(
            requestStart >= 0 && stopPlayback > requestStart && awaitCancellation > stopPlayback,
            "The Local player should stop promptly while the server transcode cancellation completes.");

        var stopStart = playbackJs.IndexOf("function stopLocalVideo()", StringComparison.Ordinal);
        var stopEnd = stopStart < 0
            ? -1
            : playbackJs.IndexOf("function _pauseLocalVideoForNavigation()", stopStart, StringComparison.Ordinal);
        Assert.True(stopStart >= 0 && stopEnd > stopStart);
        Assert.Contains(
            "_requestLocalVideoTranscodeCancellation(state);",
            playbackJs[stopStart..stopEnd],
            StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoCodecPreflightIsNonBlockingAndKeepsServerFallbackVisible()
    {
        var playbackJs = ReadWebAsset("app-playback.js");

        AssertContainsAll(
            playbackJs,
            "function _localVideoCompatibilityWarning(video, mediaName)",
            "video.canPlayType(mimeType)",
            "Playback will still be attempted; choose Play on Server if it fails.",
            "audio/mp4; codecs=\"mp4a.40.2\"",
            "video.canPlayType(mimeType)",
            "compatibilityWarning: touchClient ? '' : _localVideoCompatibilityWarning(video, name || path)",
            "Checking browser audio codec support…",
            "Transcoding audio to AAC…",
            "fallback.hidden = !state.errorMessage && !state.compatibilityWarning;",
            "video.addEventListener('error'",
            "This browser cannot play this video format or codec. Choose Play on Server.");

        var localPlayStart = playbackJs.IndexOf("function _playLocalVideo(", StringComparison.Ordinal);
        var localPlayEnd = localPlayStart < 0
            ? -1
            : playbackJs.IndexOf("function stopLocalVideo()", localPlayStart, StringComparison.Ordinal);
        Assert.True(localPlayStart >= 0 && localPlayEnd > localPlayStart);
        var localPlay = playbackJs[localPlayStart..localPlayEnd];
        var sourceAssignment = localPlay.IndexOf("video.src = source;", StringComparison.Ordinal);
        var playAttempt = localPlay.IndexOf("video.play()", StringComparison.Ordinal);
        Assert.True(sourceAssignment >= 0 && playAttempt > sourceAssignment,
            "A negative support hint must not prevent trying the unchanged source.");
    }

    [Fact]
    public void LocalVideoTranscodeEstimateIsPolledAndShownInDiagnostics()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var diagnosticsJs = ReadWebAsset("app-diagnostics.js");

        AssertContainsAll(
            playbackJs,
            "function _formatLocalVideoTranscodeStatus(progress, unavailable = false)",
            "progress.mode === 'finalizing'",
            "'Finalizing seekable video cache…'",
            "progress.progressPercent",
            "progress.estimatedRemainingSeconds",
            "'/api/video/transcode-status?' + query.toString()",
            "state.transcodeProgress = progress;",
            "_scheduleLocalVideoTranscodeStatusPoll(_localVideoState)",
            "_cancelLocalVideoTranscodeStatusPoll(state)",
            "'about ' + _formatLocalVideoTime(Math.ceil(progress.estimatedRemainingSeconds))");
        AssertContainsAll(
            diagnosticsJs,
            "const localVideoTranscodeStatus =",
            "rows.push(['Local transcode', localVideoTranscodeStatus]);",
            "esc(localVideoTranscodeStatus)");
    }

    [Fact]
    public void LocalVideoHeaderOmitsRedundantPlayingLocallyLabel()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var renderStart = playbackJs.IndexOf("function _renderLocalVideoUi()", StringComparison.Ordinal);
        var statusStart = renderStart < 0
            ? -1
            : playbackJs.IndexOf("if (status) {", renderStart, StringComparison.Ordinal);
        var statusEnd = statusStart < 0
            ? -1
            : playbackJs.IndexOf("if (time) {", statusStart, StringComparison.Ordinal);
        Assert.True(renderStart >= 0 && statusStart > renderStart && statusEnd > statusStart);

        var headerStatus = playbackJs[statusStart..statusEnd];
        Assert.DoesNotContain("Playing locally", headerStatus, StringComparison.Ordinal);
        AssertContainsAll(headerStatus, "transcodeStatus", "? 'Paused'", ": '';");
    }

    [Fact]
    public void ProgressiveLocalVideoKeepsTranscodeStatusAndRestrictsUnbufferedSeeking()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var diagnosticsJs = ReadWebAsset("app-diagnostics.js");
        var pollStart = playbackJs.IndexOf(
            "function _shouldPollLocalVideoTranscodeStatus(state)",
            StringComparison.Ordinal);
        var pollEnd = pollStart < 0
            ? -1
            : playbackJs.IndexOf("function _isLocalVideoProgressiveTranscodeActive", pollStart, StringComparison.Ordinal);
        Assert.True(pollStart >= 0 && pollEnd > pollStart);

        AssertContainsAll(
            playbackJs,
            "query.set('progressive', progressiveRequested ? '1' : '0');",
            "query.set('transcodeId', transcodeId);",
            "progressiveRequested,",
            "transcodeId,",
            "if (progress?.errorMessage)",
            "function _canSeekLocalVideoTo(video, state, position)",
            "if (eventName === 'seeking' && _rejectUnbufferedLocalVideoSeek(video, state))",
            "progress?.isTranscoding &&",
            "Seeking outside the buffered video is available after audio conversion completes.");
        Assert.DoesNotContain("state.loading", playbackJs[pollStart..pollEnd], StringComparison.Ordinal);
        Assert.Contains("localVideoState.transcodeProgress?.isTranscoding", diagnosticsJs, StringComparison.Ordinal);
        Assert.Contains("Playing progressively · ", diagnosticsJs, StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoTranscodePollingStopsWhenNoConversionIsRequired()
    {
        var playbackJs = ReadWebAsset("app-playback.js");

        AssertContainsAll(
            playbackJs,
            "!state.transcodeStatusResolved",
            "state.transcodeStatusResolved = Boolean(",
            "state.localVideoMediaReady = true;",
            "state.transcodeStatusNoConversionResponses >= 2",
            "progress?.isComplete ||",
            "progress?.errorMessage ||",
            "const noConversionReported = Boolean(",
            "!progress.isTranscoding &&");
    }

    [Fact]
    public void LocalVideoStatusPollingPreservesBrowserPlaybackState()
    {
        var coreJs = ReadWebAsset("app-core.js");
        var pollStart = coreJs.IndexOf("async function pollStatus()", StringComparison.Ordinal);
        var ownershipStart = coreJs.IndexOf("const localVideoOwnsPlayback =", pollStart, StringComparison.Ordinal);
        var localBranchStart = coreJs.IndexOf("if (localVideoOwnsPlayback)", ownershipStart, StringComparison.Ordinal);
        var serverUiStart = coreJs.IndexOf(
            "const bar = document.getElementById('now-playing-bar');",
            localBranchStart,
            StringComparison.Ordinal);

        Assert.True(
            pollStart >= 0
            && ownershipStart > pollStart
            && localBranchStart > ownershipStart
            && serverUiStart > localBranchStart,
            "Local playback status must be handled before server player UI updates.");

        var localBranch = coreJs[localBranchStart..serverUiStart];
        AssertContainsAll(
            localBranch,
            "updateQueueControls({ queue: localQueue });",
            "_syncLocalVideoAdjacentButtons();",
            "_renderLocalVideoUi();",
            "return s;");
        Assert.DoesNotContain("progress.value", localBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("time-label", localBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("player-title", localBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void VideoQueueCardOnlyAppearsWhenQueueContainsItems()
    {
        var html = ReadWebAsset("index.html");
        var css = ReadWebAsset("styles.css");
        var playbackJs = ReadWebAsset("app-playback.js");
        var methodStart = playbackJs.IndexOf("function updateQueueControls(s)", StringComparison.Ordinal);
        var methodEnd = playbackJs.IndexOf("\nfunction cardIdFor", methodStart, StringComparison.Ordinal);
        Assert.True(methodStart >= 0 && methodEnd > methodStart);

        Assert.Contains("id=\"queue-card\" class=\"control-card queue-empty-hidden\"", html, StringComparison.Ordinal);
        Assert.Contains("#queue-card.queue-empty-hidden{display:none!important}", css, StringComparison.Ordinal);
        AssertContainsAll(
            playbackJs[methodStart..methodEnd],
            "card.classList.toggle('queue-empty-hidden', queue.length === 0);",
            "if (!queue.length)",
            "Queue is empty");
    }

    [Fact]
    public void VideoDisplayControlsIncludeContrastGammaAndFraming()
    {
        var html = ReadWebAsset("index.html");
        var css = ReadWebAsset("styles.css");
        var playbackJs = ReadWebAsset("app-playback.js");
        var coreJs = ReadWebAsset("app-core.js");
        var displayStart = html.IndexOf("<div class=\"display-heading-row\">", StringComparison.Ordinal);
        var displayEnd = html.IndexOf("<div id=\"options-card\"", displayStart, StringComparison.Ordinal);
        Assert.True(displayStart >= 0 && displayEnd > displayStart);

        AssertContainsAll(
            html[displayStart..displayEnd],
            "onclick=\"resetDisplayControls()\">Reset</button>",
            "class=\"control-title media-control-title\">Display</div>",
            "id=\"contrast\"",
            "id=\"gamma\"",
            "aria-label=\"Reset contrast to default\"><svg class=\"control-icon\"",
            "aria-label=\"Reset gamma to default\"><svg class=\"control-icon\"",
            "data-framing=\"fit\"",
            "data-framing=\"fill\"",
            "data-framing=\"original\"",
            "class=\"slider-default-dot slider-default-dot-mid\"",
            "class=\"slider-default-dot slider-default-dot-start\"",
            "class=\"slider-default-dot slider-default-dot-third\"");
        var displayControls = html[displayStart..displayEnd];
        Assert.Equal(6, displayControls.Split("class=\"slider-default-dot", StringSplitOptions.None).Length - 1);
        Assert.DoesNotContain("mid-marker", displayControls, StringComparison.Ordinal);
        Assert.True(
            displayControls.IndexOf("display-framing-row", StringComparison.Ordinal) <
            displayControls.IndexOf("id=\"brightness\"", StringComparison.Ordinal));
        var brightnessIndex = displayControls.IndexOf("id=\"brightness\"", StringComparison.Ordinal);
        var contrastIndex = displayControls.IndexOf("id=\"contrast\"", StringComparison.Ordinal);
        var gammaIndex = displayControls.IndexOf("id=\"gamma\"", StringComparison.Ordinal);
        var sharpnessIndex = displayControls.IndexOf("id=\"sharpness\"", StringComparison.Ordinal);
        Assert.True(brightnessIndex < contrastIndex && contrastIndex < gammaIndex && gammaIndex < sharpnessIndex);
        Assert.True(
            gammaIndex <
            displayControls.IndexOf("id=\"zoom\"", StringComparison.Ordinal));
        AssertContainsAll(
            css,
            ".media-control-title{font-size:.82rem}",
            ".display-slider-wrap{grid-template-columns:7.5rem minmax(0,1fr) 3rem;gap:.28rem;height:30px;min-height:30px}",
            "#media-controls .display-slider-wrap .display-icon-btn{height:24px}",
            "#media-controls .display-slider-wrap input[type=range]{height:24px;min-height:24px}",
            ".zoom-slider-wrap{width:100%;margin-top:0}",
            ".display-framing-row{display:flex",
            "#media-controls .display-slider-wrap>span[id$=\"-label\"]{display:block;width:100%;min-width:0;text-align:left",
            ".range-shell{position:relative;display:flex;align-items:center;width:100%;isolation:isolate}",
            ".slider-default-dot{position:absolute;top:50%;width:7px;height:7px;border-radius:50%;background:#fff;mix-blend-mode:difference",
            ".slider-default-dot-start{left:8px}",
            ".slider-default-dot-mid{left:50%}",
            ".slider-default-dot-third{left:calc(33.333% + 2.667px)}",
            "@media (pointer:coarse){",
            "#media-controls .display-slider-wrap{height:34px;min-height:34px}",
            "#media-controls .display-slider-wrap input[type=range]{height:34px;min-height:34px}",
            "body.phone-remote-only .display-slider-wrap{grid-template-columns:6.25rem minmax(0,1fr) 3rem}",
            "body.phone-remote-only .framing-option{min-height:34px");
        AssertContainsAll(
            playbackJs,
            "async function resetDisplayControls()",
            "async function setContrast(value)",
            "async function setGamma(value)",
            "async function setVideoFraming(value)",
            "'/api/contrast?value='",
            "'/api/gamma?value='",
            "'/api/framing?value='");
        AssertContainsAll(
            coreJs,
            "contrastPendingUntil",
            "gammaPendingUntil",
            "syncVideoFramingButtons(s.videoFraming || 'fit')");
    }

    [Fact]
    public void AppliedPlaybackProfileUsesAnAccentBorder()
    {
        var css = ReadWebAsset("styles.css");

        Assert.Contains(
            ".profile-btn.active{background:var(--player-chip-bg",
            css,
            StringComparison.Ordinal);
        Assert.Contains(
            ".profile-btn.active{background:var(--player-chip-bg,#22263b);border-color:var(--player-accent",
            css,
            StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoTransportControlsUseTheHtmlMediaElementAndKeepServerCommands()
    {
        var html = ReadWebAsset("index.html");
        var playbackJs = ReadWebAsset("app-playback.js");
        var appJs = ReadConcatenatedAppJs();
        Assert.Contains(
            "onpointerdown=\"onSeekDrag()\" onpointerup=\"onSeekCommit()\" ontouchend=\"onSeekCommit()\"",
            html,
            StringComparison.Ordinal);

        var seekStart = playbackJs.IndexOf("async function onSeekCommit()", StringComparison.Ordinal);
        var seekEnd = playbackJs.IndexOf("function updateVolumeIcon", seekStart, StringComparison.Ordinal);
        Assert.True(seekStart >= 0 && seekEnd > seekStart);
        var seek = playbackJs[seekStart..seekEnd];
        AssertContainsAll(
            seek,
            "if (!seekDragging) return;",
            "if (_isLocalVideoActive())",
            "const target = Math.min(Math.max(0, pos), duration);",
            "if (!_canSeekLocalVideoTo(video, _localVideoState, target))",
            "video.currentTime = target;",
            "await api('/api/seek?pos='",
            "finally {",
            "seekDragging = false;");

        var pauseStart = playbackJs.IndexOf("async function togglePause()", StringComparison.Ordinal);
        var pauseEnd = playbackJs.IndexOf("async function skip(", pauseStart, StringComparison.Ordinal);
        Assert.True(pauseStart >= 0 && pauseEnd > pauseStart);
        var pause = playbackJs[pauseStart..pauseEnd];
        AssertContainsAll(pause, "_isLocalVideoActive()", "video.play()", "video.pause();", "await api('/api/pause');");

        var skipStart = playbackJs.IndexOf("async function skip(", StringComparison.Ordinal);
        var skipEnd = playbackJs.IndexOf("async function quickSkip(", skipStart, StringComparison.Ordinal);
        Assert.True(skipStart >= 0 && skipEnd > skipStart);
        var skip = playbackJs[skipStart..skipEnd];
        AssertContainsAll(skip, "_isLocalVideoActive()", "video.currentTime =", "await api('/api/skip?seconds='");

        var volumeStart = playbackJs.IndexOf("async function setVolume(value)", StringComparison.Ordinal);
        var volumeEnd = playbackJs.IndexOf("async function toggleVolumeMute()", volumeStart, StringComparison.Ordinal);
        Assert.True(volumeStart >= 0 && volumeEnd > volumeStart);
        var volume = playbackJs[volumeStart..volumeEnd];
        AssertContainsAll(
            volume,
            "_isLocalVideoActive()",
            "video.volume = volume;",
            "video.muted = volume <= 0.001;",
            "await api('/api/volume?value='");

        var stopStart = appJs.IndexOf("async function stop()", StringComparison.Ordinal);
        var stopEnd = appJs.IndexOf("function loadPlayedVideos()", stopStart, StringComparison.Ordinal);
        Assert.True(stopStart >= 0 && stopEnd > stopStart);
        var stop = appJs[stopStart..stopEnd];
        AssertContainsAll(stop, "_localVideoHasSource()", "stopLocalVideo();", "await api('/api/stop');");

        var localStopStart = stop.IndexOf("if (typeof _localVideoHasSource", StringComparison.Ordinal);
        var localStopPoll = localStopStart < 0
            ? -1
            : stop.IndexOf("await pollStatus();", localStopStart, StringComparison.Ordinal);
        Assert.True(localStopStart >= 0 && localStopPoll > localStopStart);
        var localStop = stop[localStopStart..(localStopPoll + "await pollStatus();".Length)];
        AssertContainsAll(localStop, "stopLocalVideo();", "api('/api/stop')", "fetch('/api/local-playing'");
        Assert.DoesNotContain("setPlayLocal(false)", localStop, StringComparison.Ordinal);
    }

    [Fact]
    public void SeekHoldControlsDeclareTheirTimerAndGestureState()
    {
        var coreJs = ReadWebAsset("app-core.js");
        var playbackJs = ReadWebAsset("app-playback.js");

        AssertContainsAll(
            coreJs,
            "let seekHoldTimer = null,",
            "seekHoldInterval = null,",
            "seekHoldTriggered = false,",
            "suppressNextSeekTap = false;");
        AssertContainsAll(
            playbackJs,
            "function beginSeekHold(event, step)",
            "clearTimeout(seekHoldTimer);",
            "clearInterval(seekHoldInterval);",
            "function endSeekHold()");
    }

    [Fact]
    public void LocalVideoRuntimeErrorsExplainFailureAndKeepTheServerFallbackAvailable()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var messageStart = playbackJs.IndexOf("function _localVideoErrorMessage(error)", StringComparison.Ordinal);
        var messageEnd = playbackJs.IndexOf("function _showLocalVideoError", messageStart, StringComparison.Ordinal);
        Assert.True(messageStart >= 0 && messageEnd > messageStart);
        var message = playbackJs[messageStart..messageEnd];
        AssertContainsAll(
            message,
            "NotAllowedError",
            "NotSupportedError",
            "case 2:",
            "case 3:",
            "case 4:",
            "This browser does not support this video format or codec. Choose Play on Server.");

        var errorStart = playbackJs.IndexOf("video.addEventListener('error', () => {", StringComparison.Ordinal);
        var errorEnd = playbackJs.IndexOf("document.addEventListener('fullscreenchange'", errorStart, StringComparison.Ordinal);
        Assert.True(errorStart >= 0 && errorEnd > errorStart);
        var errorHandler = playbackJs[errorStart..errorEnd];
        AssertContainsAll(
            errorHandler,
            "if (!state?.path || mediaError?.code === 1 || state.transcodeCancelPending) return;",
            "state.loading = false;",
            "_showLocalVideoError(_localVideoErrorMessage(mediaError), state.generation);");
        Assert.Contains(
            "fallback.hidden = !state.errorMessage && !state.compatibilityWarning;",
            playbackJs,
            StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoHandoffKeepsControlsAndQueueClientScoped()
    {
        var coreJs = ReadWebAsset("app-core.js");
        var appJs = ReadConcatenatedAppJs();
        var playbackJs = ReadWebAsset("app-playback.js");
        var diagnosticsJs = ReadWebAsset("app-diagnostics.js");

        AssertContainsAll(
            playbackJs,
            "function _handoffServerVideoToLocal()",
            "async function _handoffLocalVideoToServer(forcePlay = false)",
            "await _handoffLocalVideoToServer(true)",
            "if ((status.isPlaying || status.isPaused) && status.filePath === state.path)",
            "const LOCAL_VIDEO_COMPATIBILITY_HANDOFF_TIMEOUT_MS = 10 * 60 * 1000;",
            "_waitForLocalVideoReady(generation, readinessTimeout)",
            "await _waitForServerPlaybackStatus(",
            "'/api/video/play?path=' + encodeURIComponent(path) + '&pos='",
            "(next) => !next.isPlaying && !next.isPaused",
            "(status) => (status.isPlaying || status.isPaused) && status.filePath === path",
            "state.loading && state.wasPlayingBeforeHandoff",
            "if (_isLocalVideoActive())",
            "if (eventName === 'ended') void _advanceLocalVideoAfterEnd();",
            "function _consumeLocalVideoQueueItem(path)",
            "const LOCAL_VIDEO_HANDOFF_REQUEST_TIMEOUT_MS = 8000;",
            "const LOCAL_VIDEO_STATUS_REQUEST_TIMEOUT_MS = 2500;",
            "controller?.abort();",
            "return await Promise.race([request, timeout]);",
            "Math.min(LOCAL_VIDEO_STATUS_REQUEST_TIMEOUT_MS, remainingMs)",
            "void pollStatus().catch((error) => {",
            "status.textContent = _localVideoHandoffPending",
            "Switching to Server playback…",
            "if (wasPlaying && serverStoppedSafely)",
            "The server could not be stopped safely. Local Video is paused and muted to prevent duplicate audio;",
            "Local Video is paused and muted because server playback may still be active.");
        AssertContainsAll(diagnosticsJs, "localVideoHandoffStatus", "'Switching to Local'", "'Switching to Server'");
        AssertContainsAll(
            coreJs,
            "const localQueue = Array.isArray(s.queue)",
            "_syncLocalVideoAdjacentButtons();",
            "_resolveLocalVideoServerHandoffStatus(s)",
            "const playbackActive = Boolean(s.isPlaying || s.isPaused);",
            "updateStopBtn(playbackActive, isLiveTvMode ? false : hasQueue);",
            "if (playbackActive) {");

        var localQueueStart = appJs.IndexOf("async function playQueueStart()", StringComparison.Ordinal);
        var localQueueEnd = localQueueStart < 0
            ? -1
            : appJs.IndexOf("async function stop()", localQueueStart, StringComparison.Ordinal);
        Assert.True(localQueueStart >= 0 && localQueueEnd > localQueueStart, "The queue-start flow should exist.");
        var localQueue = appJs[localQueueStart..localQueueEnd];
        var localQueueBranchStart = localQueue.IndexOf("if (isPlayLocal())", StringComparison.Ordinal);
        var localQueueBranchEnd = localQueue.IndexOf("  startSse();", localQueueBranchStart, StringComparison.Ordinal);
        Assert.True(
            localQueueBranchStart >= 0 && localQueueBranchEnd > localQueueBranchStart,
            "The Local queue-start branch should remain separate from Server playback.");
        var localQueueBranch = localQueue[localQueueBranchStart..localQueueBranchEnd];
        Assert.Contains("_playLocalVideo(", localQueueBranch, StringComparison.Ordinal);
        Assert.DoesNotContain("/api/adjacent", localQueueBranch, StringComparison.Ordinal);
    }

    [Fact]
    public void ServerToLocalHandoffStopsAtTranscodeStartAndOnlyOnce()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var pollStart = playbackJs.IndexOf("async function _pollLocalVideoTranscodeStatus", StringComparison.Ordinal);
        var pollEnd = pollStart < 0
            ? -1
            : playbackJs.IndexOf("function _isLocalVideoFullscreen", pollStart, StringComparison.Ordinal);
        Assert.True(pollStart >= 0 && pollEnd > pollStart);
        var poll = playbackJs[pollStart..pollEnd];
        AssertContainsAll(
            poll,
            "progress?.isTranscoding",
            "state.handoff === 'server-to-local'",
            "_stopServerPlaybackForLocalHandoff(state)");

        var stopStart = playbackJs.IndexOf("function _stopServerPlaybackForLocalHandoff(state)", StringComparison.Ordinal);
        var handoffStart = stopStart < 0
            ? -1
            : playbackJs.IndexOf("function _handoffServerVideoToLocal()", stopStart, StringComparison.Ordinal);
        Assert.True(stopStart >= 0 && handoffStart > stopStart);
        var stop = playbackJs[stopStart..handoffStart];
        AssertContainsAll(
            stop,
            "if (state.serverStopPromise) return state.serverStopPromise;",
            "state.serverStopRequestStarted = true;",
            "state.serverStopConfirmed = true;");
        Assert.Equal(1, stop.Split("'/api/stop'", StringSplitOptions.None).Length - 1);

        var localHandoffStart = playbackJs.IndexOf(
            "async function _handoffLocalVideoToServer(forcePlay = false)",
            handoffStart,
            StringComparison.Ordinal);
        Assert.True(localHandoffStart > handoffStart);
        var serverHandoff = playbackJs[handoffStart..localHandoffStart];
        var localReadyIndex = serverHandoff.IndexOf("state.localReadyForHandoff = true;", StringComparison.Ordinal);
        var stopAwaitIndex = serverHandoff.IndexOf("await _stopServerPlaybackForLocalHandoff(state);", StringComparison.Ordinal);
        Assert.True(localReadyIndex >= 0 && stopAwaitIndex > localReadyIndex);
        AssertContainsAll(
            serverHandoff,
            "Promise.race([",
            "handoffFailure.then((error) => ({ error }))",
            "_failServerToLocalHandoff(generation, error)");
        Assert.Contains(
            "if (!state.localReadyForHandoff) return;",
            playbackJs,
            StringComparison.Ordinal);
        Assert.Contains(
            "state.serverToLocalHandoffFailed && state.wasPlayingBeforeHandoff",
            playbackJs[localHandoffStart..],
            StringComparison.Ordinal);
        AssertContainsAll(
            playbackJs[localHandoffStart..],
            "serverHandoffVolume",
            "serverHandoffPlaybackSpeed",
            "localIsMuted ? 0 : serverVolume");
    }

    [Fact]
    public void PausedServerToLocalHandoffDoesNotTreatItsStartupAsPlayback()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var eventStart = playbackJs.IndexOf("if (eventName === 'play')", StringComparison.Ordinal);
        var eventEnd = eventStart < 0
            ? -1
            : playbackJs.IndexOf("if (eventName === 'timeupdate')", eventStart, StringComparison.Ordinal);
        Assert.True(eventStart >= 0 && eventEnd > eventStart, "The Local Video play event handler should exist.");

        var playEvent = playbackJs[eventStart..eventEnd];
        var handoffGuard = playEvent.IndexOf("if (state.handoff !== 'server-to-local')", StringComparison.Ordinal);
        var playbackStateUpdate = playEvent.IndexOf("state.wasPlayingBeforeHandoff = true;", StringComparison.Ordinal);
        Assert.True(
            handoffGuard >= 0 && playbackStateUpdate > handoffGuard,
            "The startup play event must not overwrite a paused Server-to-Local handoff.");

        var serverHandoffStart = playbackJs.IndexOf("function _handoffServerVideoToLocal()", StringComparison.Ordinal);
        var localHandoffStart = serverHandoffStart < 0
            ? -1
            : playbackJs.IndexOf(
                "async function _handoffLocalVideoToServer(forcePlay = false)",
                serverHandoffStart,
                StringComparison.Ordinal);
        Assert.True(serverHandoffStart >= 0 && localHandoffStart > serverHandoffStart);
        Assert.Contains(
            "if (!state.wasPlayingBeforeHandoff) video.pause();",
            playbackJs[serverHandoffStart..localHandoffStart],
            StringComparison.Ordinal);
    }

    [Fact]
    public void LocalVideoProgressAndResumeUseTheBrowserPlaybackPosition()
    {
        var playbackJs = ReadWebAsset("app-playback.js");
        var appJs = ReadConcatenatedAppJs();
        var css = ReadWebAsset("styles.css");

        AssertContainsAll(
            playbackJs,
            "const LOCAL_VIDEO_PROGRESS_SAVE_INTERVAL_MS = 15000;",
            "function _saveLocalVideoProgress(state, position, duration, options = {})",
            "'/api/video/local-progress?' + query.toString()",
            "addEventListener('pagehide'",
            "completed: true",
            "function _showLocalVideoResumePrompt(state)",
            "video.currentTime = Math.min(position, duration)",
            "video.currentTime = 0",
            "await fetch('/api/history/clear?' + clearQuery.toString())");
        Assert.DoesNotContain("body.local-video-active #resume-card", css, StringComparison.Ordinal);

        var localPlayStart = playbackJs.IndexOf("function _playLocalVideo(", StringComparison.Ordinal);
        var localPlayEnd = localPlayStart < 0
            ? -1
            : playbackJs.IndexOf("function stopLocalVideo()", localPlayStart, StringComparison.Ordinal);
        Assert.True(localPlayStart >= 0 && localPlayEnd > localPlayStart);
        Assert.DoesNotContain("markPlayed(path);", playbackJs[localPlayStart..localPlayEnd], StringComparison.Ordinal);

        var serverPlayStart = appJs.IndexOf("async function play(p, name, linkPath)", StringComparison.Ordinal);
        var serverPlayEnd = serverPlayStart < 0
            ? -1
            : appJs.IndexOf("function setPlayerPoster", serverPlayStart, StringComparison.Ordinal);
        Assert.True(serverPlayStart >= 0 && serverPlayEnd > serverPlayStart);
        Assert.DoesNotContain("markPlayed(p);", appJs[serverPlayStart..serverPlayEnd], StringComparison.Ordinal);
    }
}
