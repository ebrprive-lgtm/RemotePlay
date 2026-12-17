# Codebase Maintainability Plan

- **Status:** In progress; safe structural batches implemented; Windows UI and
  listener-permission validation gates remain open
- **Last reviewed:** 2026-10-25
- **Scope:** Reduce change risk and improve navigation through small, behavior-preserving refactors.

## Goal and approach

The repository already has useful structure: separate application, test,
video-player, and benchmark projects; feature-oriented `WebServer` partials;
several `MainWindow` partials; a Windows CI workflow; a shared web-server test
host; and a validated publish script. The primary maintainability concern is
that some individual files still combine many responsibilities, making
otherwise local changes difficult to review and test.

The target is **lower coupling and safer changes, not a smaller line count**.
Prefer moving cohesive code behind existing boundaries before changing logic.
Keep structural moves separate from behavior changes, and do not remove a file
or asset based only on its size or an incomplete text search.

## Audit snapshot

- [x] At audit time, the only pre-existing worktree modification was
  [`RemotePlay.csproj`](../../RemotePlay.csproj), for the `4.1.0` version bump.
  Preserve this release change; it is not cleanup debt.
- [x] Counted 206 tracked files, including 143 C# files, 48 C# test files, 13
  JavaScript files, and 10 XAML files. No `bin` or `obj` output is tracked.
- [x] Confirmed the repository already has a Windows CI workflow, a common
  web-server test starter, and a publish script that validates the output.
- [x] Verified the `PortableWinX64` publish at version `4.1.0`; the build
  continues to report the existing `WFAC010` high-DPI manifest warning.
- [x] Reviewed the completed
  [`REPOSITORY_CLEANUP_PLAN.md`](../archive/REPOSITORY_CLEANUP_PLAN.md).
  Do not repeat its completed root cleanup, file moves, ignore rules, or
  publish-profile work.
- [x] Noted one stale documentation detail: the archived cleanup plan's opening
  status says phases 5–6 remain, while its phase records mark phases 5–6
  complete.
- [x] The initial TODO/FIXME/HACK scan found no application-source markers;
  the `NotSupportedException` matches were deliberate test-fake members.

### Measured hotspots

Line counts and asset sizes are an audit snapshot, not quality scores. Recheck
them before starting a phase; do not split files mechanically.

| Area | Snapshot | Why it is a candidate |
| --- | ---: | --- |
| [`MainWindow.xaml.cs`](../../UI/Windows/MainWindow.xaml.cs) | 1,261 lines after Phase 2 extractions (rechecked 2026-10-25; before: 5,114) | Window composition, lifecycle, server startup, and shared helpers remain in the main code-behind. |
| [`MainWindow.Links.cs`](../../UI/Windows/MainWindow.Links.cs) | 2,783 lines (new partial, rechecked 2026-10-25) | The dual-browser, link operations, and broken-link workflow now have a dedicated `MainWindow` partial. Further splits require a clear responsibility seam. |
| [`WebServer.Handlers.MusicLibrary.cs`](../../Services/Web/WebServer.Handlers.MusicLibrary.cs) | 1,022 lines after dynamic-folder, lyrics, metadata, and peer-sync extractions (rechecked 2026-10-25; before: 4,648) | Music browsing, search, local covers/status, and M3U cache reset remain. |
| [`WebServer.Handlers.MusicDynamicFolders.cs`](../../Services/Web/WebServer.Handlers.MusicDynamicFolders.cs) | 599 lines (new, 2026-10-25) | Holds the dynamic-folder create/get/save/delete/expand handlers and their audio-extension list. |
| [`WebServer.Handlers.MusicLyrics.cs`](../../Services/Web/WebServer.Handlers.MusicLyrics.cs) | 407 lines (new, 2026-10-25) | Holds the lyrics-offset and peer import/export handlers. |
| [`WebServer.Handlers.MusicMetadata.cs`](../../Services/Web/WebServer.Handlers.MusicMetadata.cs) | 2,252 lines (new, 2026-10-25; includes the Wiki artist-name helper) | Holds album-art caches/providers, M3U scans, Discogs import/status, and the music Wiki handler. |
| [`WebServer.Handlers.MusicSync.cs`](../../Services/Web/WebServer.Handlers.MusicSync.cs) | 410 lines (new, 2026-10-25) | Holds all-peer/full-sync SSE handlers and transfer helpers. |
| [`WebServer.Handlers.Pages.cs`](../../Services/Web/WebServer.Handlers.Pages.cs) | 884 lines after generated-page extraction (rechecked 2026-10-25; before: 2,816) | Route handlers and smaller API/page helpers remain. |
| [`WebServer.Handlers.Pages.Generated.cs`](../../Services/Web/WebServer.Handlers.Pages.Generated.cs) | 1,941 lines (new, 2026-10-25) | Contains health diagnostics, settings template, and setup-page generation. |
| [`MainWindow.Playback.cs`](../../UI/Windows/MainWindow.Playback.cs) | 1,423 lines after preference/settings extraction (rechecked 2026-10-25; before: 2,114) | Playback start, mode handoff, queue, and related lifecycle logic remain high-regression-risk paths. |
| [`MainWindow.Playback.Settings.cs`](../../UI/Windows/MainWindow.Playback.Settings.cs) | 707 lines (new, 2026-10-25) | Owns playback adjustments, preferences, subtitle/audio-track selection, and codec metadata helpers. |
| [`RemotePlay.VideoPlayer/MainWindow.xaml.cs`](../../RemotePlay.VideoPlayer/MainWindow.xaml.cs) | 951 lines after controls extraction (rechecked 2026-10-25; before: 1,651) | Startup, IPC, playback lifecycle, and LibVLC event handling remain together. |
| [`RemotePlay.VideoPlayer/MainWindow.PlaybackControls.cs`](../../RemotePlay.VideoPlayer/MainWindow.PlaybackControls.cs) | 727 lines (new, 2026-10-25) | Owns keyboard/pointer input, seek/volume controls, and XAML control handlers. |
| [`WebServer.cs`](../../Services/Web/WebServer.cs) | 1,364 lines after Live TV catalog extraction (rechecked 2026-10-25; before: 1,859) | Lifecycle, shared indexing/cache state, rate limiting, and common response/assets remain. |
| [`WebServer.LiveTvCatalog.cs`](../../Services/Web/WebServer.LiveTvCatalog.cs) | 511 lines (new, 2026-10-25) | Owns the Live TV catalog cache/provider state and catalog-building methods. |
| [`RemotePlay.VideoPlayer/MainWindow.xaml.cs`](../../RemotePlay.VideoPlayer/MainWindow.xaml.cs) | 1,651 lines (rechecked 2026-10-25; earlier snapshot: 1,454) | The isolated player combines window/input behavior, IPC, media events, and control state. |
| [`WebServerApiTests.cs`](../../RemotePlay.Tests/WebServerApiTests.cs) | 356 lines after Phase 4 split (largest endpoint partial: 639) | Shared fixture/helpers remain here; endpoint areas now have separate partials. |
| [`WebAssetRegressionTests.cs`](../../RemotePlay.Tests/WebAssetRegressionTests.cs) | 52-line shared fixture (largest feature partial: 813) | Source-contract assertions remain grouped by feature; bundle-aware tests protect assembled behavior. |
| [`MusicDynamicFolderTests.cs`](../../RemotePlay.Tests/MusicDynamicFolderTests.cs) | 211-line shared fixture (largest feature partial: 490) | Shared setup remains separate from creation, management, browsing, and expansion tests. |
| [`WebAssets/`](../../WebAssets/) | 20 assets | `app-library.js` is 4,919 lines after extraction; `app-video-library.js` is 1,351 lines. `styles.css` remains about 249 KB, and the geographic JSON files remain data assets. |

## Non-negotiable safety rules

- Keep each structural refactor behavior-neutral. If behavior needs to change,
  describe it and test it in a separate change.
- Before every batch, inspect `git status` and preserve unrelated user changes.
  Never include the `4.1.0` project-version change in an unrelated refactor.
- Make one cohesive extraction at a time. Preserve namespaces, accessibility,
  dependency-injection wiring, event names, resource keys, route names, JSON
  contracts, and asset paths unless an explicit behavior change is approved.
- Use the existing `MainWindow` and `WebServer` partial-class patterns before
  introducing new abstraction layers. Extract a service only when it creates a
  real boundary with independently testable behavior.
- Avoid repository-wide formatting, renaming, package upgrades, and mass
  whitespace changes during file moves. The archived cleanup audit recorded a
  substantial formatter/linter baseline; remeasure it before considering new
  gates.
- Do not change or remove active feature follow-ups in
  [`LIVE_TV_IMPROVEMENT_PLAN.md`](LIVE_TV_IMPROVEMENT_PLAN.md) or
  [`VIDEO_LOCAL_PLAYBACK_PLAN.md`](VIDEO_LOCAL_PLAYBACK_PLAN.md) as part of
  structural cleanup.
- Keep runtime-loaded web asset names and order stable. The `/app.js` endpoint
  is assembled by the server; the asset paths and service-worker cache are
  runtime contracts.
- Treat generated output as disposable only at the exact paths owned by the
  publish script. Keep local configuration and generated `bin`/`obj` outputs
  out of Git.

## Phase 0 — Re-establish a trustworthy baseline

- [x] At the start of a cleanup batch, record the branch and worktree status;
  keep the current version bump separate.
- [x] Run the Release solution build:
  `dotnet build .\RemotePlay.slnx --configuration Release`.
- [x] Run the full .NET suite:
  `dotnet test .\RemotePlay.Tests\RemotePlay.Tests.csproj --configuration Release`.
- [x] Run the existing browser regression command:
  `deno test --allow-read=WebAssets/app-live-tv.js .\RemotePlay.Tests\WebAssets\app-live-tv.browser.test.mjs`.
- [x] Re-run formatter/linter checks in verification-only mode and record the
  current baseline. The archived audit recorded 1,735 C# whitespace
  diagnostics, 20 of 22 Deno files not formatted, and 609 Deno lint findings;
  do not mass-fix these as part of a structural extraction.
- [x] No publish was run for this maintenance batch, so no existing output was
  overwritten. The previously validated `4.1.0` publish remains untouched.
- [x] Record any pre-existing failures separately. Do not hide unrelated
  failures by changing behavior during a move.

#### Phase 0 execution record — 2026-10-25

- Branch: `master`; worktree contains the pre-existing `RemotePlay.csproj`
  version bump and this plan. Toolchain: .NET SDK `10.0.402`, Deno `2.9.4`;
  tests use VSTest with xUnit `2.9.2`.
- Commands and results:

  | Command | Result |
  | --- | --- |
  | `dotnet build .\RemotePlay.slnx --configuration Release` | Passed; 0 errors and 2 existing WFAC010 warnings. |
  | `dotnet test .\RemotePlay.Tests\RemotePlay.Tests.csproj --configuration Release` | 510 passed, 219 failed. All 219 failures reported `HttpListenerException: Access is denied` during listener setup; this run preceded code changes. |
  | `deno test --allow-read=WebAssets/app-live-tv.js .\RemotePlay.Tests\WebAssets\app-live-tv.browser.test.mjs` | Passed: 11 passed, 0 failed. |
  | `dotnet test .\RemotePlay.Tests\RemotePlay.Tests.csproj --configuration Release --no-build --no-restore --filter "FullyQualifiedName~RplinkHelperTests"` | Passed: 39 passed, 0 failed. |
  | `dotnet format .\RemotePlay.slnx --verify-no-changes --no-restore --verbosity quiet` | Verification reports 1,735 existing WHITESPACE diagnostics. |
  | `deno fmt --check` | 35 files are not formatted out of 37, including this plan; no mass formatting was applied. |
  | `deno lint` | 609 existing findings. |

**Exit gate:** the baseline and known warnings are recorded. The focused link
tests pass. The full .NET suite currently has listener-setup failures, so keep
that baseline visible and do not attribute it to refactors without a
successful comparison run in a Windows test context where `HttpListener` is
available.

## Phase 1 — Close small documentation and quality gaps

- [x] Correct the status summary in
  [`REPOSITORY_CLEANUP_PLAN.md`](../archive/REPOSITORY_CLEANUP_PLAN.md) so it
  agrees with its completed phase records; retain its historical execution
  notes.
- [x] Explicitly document that `WFAC010` remains unresolved; verify high-DPI
  behavior on the main window and isolated video player before changing
  manifest or project settings.
- [x] Keep the current `.editorconfig` as the formatting baseline. Format only
  files changed by a future refactor until the existing C# and Deno findings
  have been reviewed and deliberately reduced.
- [x] Add a concise architecture map only if it removes a real onboarding
  obstacle; prefer updating the existing README over adding overlapping
  documentation. Added a project and feature-area map to `README.md`.

## Phase 2 — Reduce desktop-window code-behind concentration

- [x] Extract the Links tab and broken-link workflow from
  [`MainWindow.xaml.cs`](../../UI/Windows/MainWindow.xaml.cs) into a
  `MainWindow.Links.cs` partial. Move code without redesigning it: browser
  entries, navigation, context-menu actions, broken-link scanning, and link
  operations should remain in the same `MainWindow` type.
- [x] Before extraction, list the relevant UI and link invariants: normal and
  empty `.rplink` resolution, series-before-movie matching, folder links,
  broken-link diagnosis/retargeting, selection/context-menu behavior, and
  navigation between panes.
  Preserve nested same-name series/movie discovery, existing link targets,
  broken-link scan selection/retarget/delete behavior, and each pane's current
  directory and selection during navigation. The focused `RplinkHelperTests`
  baseline passes all 39 tests; WPF interactions still require a Windows
  smoke check.
- [x] Keep the extraction behavior-neutral; the existing pure link-resolution
  helpers remain covered by the 39 `RplinkHelperTests`, so no new helper or
  reflection-based test was needed for this move.
- [x] Map the remaining responsibilities in `MainWindow.xaml.cs`; split only
  cohesive groups into the existing partial-class pattern. Keep lifecycle,
  event wiring, and shared state visible rather than scattering fields.

#### Pre-extraction contract — playback preferences and player controls (2026-10-25)

| Area | Invariants |
| --- | --- |
| Main-window playback | Preserve queue ordering/deduplication, UI-thread dispatch, playback start/stop and handoff, resume/history updates, and current status/IPC contracts. |
| Playback preferences | Preserve existing value clamps, persistence calls, isolated-player updates, subtitle/audio-track selection, and true edge-sharpening behavior. |
| Isolated-player controls | Keep XAML handler names, keyboard routing, pointer auto-hide, seek confirmation/retry, volume behavior, and adjacent-video command strings unchanged. |
| Ownership boundary | Keep startup, IPC dispatch, stop/play lifecycle, and LibVLC events with the isolated-player lifecycle; move only the contiguous control-presentation handlers. |

- [x] Review [`MainWindow.Playback.cs`](../../UI/Windows/MainWindow.Playback.cs)
  and split by stable playback responsibilities only after documenting
  playback start/stop, queue, handoff, and resume invariants. Moved playback
  adjustments, preferences, and subtitle/audio-track helpers into
  [`MainWindow.Playback.Settings.cs`](../../UI/Windows/MainWindow.Playback.Settings.cs);
  queue, handoff, startup, and shared lifecycle remain in the original partial.
- [x] Review the isolated player in
  [`RemotePlay.VideoPlayer/MainWindow.xaml.cs`](../../RemotePlay.VideoPlayer/MainWindow.xaml.cs).
  The contiguous input/control presentation block is now in
  [`MainWindow.PlaybackControls.cs`](../../RemotePlay.VideoPlayer/MainWindow.PlaybackControls.cs);
  IPC dispatch, stop/play lifecycle, and LibVLC events remain in the original
  partial, with message contracts unchanged.
- [x] Defer extracting tabs from `MainWindow.xaml` until code-behind ownership
  is clear. Keep the XAML layout/resources unchanged because no standalone tab
  resource boundary was established and manual WPF validation is unavailable;
  preserve `x:Name` bindings, event handlers, resource lookup, tab order, and
  selection.

#### Phase 2 execution record — 2026-10-25

- Moved the Links browser and broken-link workflow (2,750 source lines plus
  its two scan-state fields) into `MainWindow.Links.cs`. Also moved the
  fullscreen/overlay, log-viewer, and settings sections into dedicated
  `MainWindow` partials; no XAML or playback implementation was changed.
- Release solution builds passed after each extraction with 0 errors and the
  same two WFAC010 warnings.
- `RplinkHelperTests` and `LinkSystemFeatureTests` passed (57 tests). The full
  suite remained at its baseline: 510 passed, 219 failed, all failing during
  `HttpListener` setup with `Access is denied`. The browser regression test
  passed (11 tests).
- Extracted playback adjustment/preference/track helpers to
  `MainWindow.Playback.Settings.cs` and the isolated player's contiguous
  input/control handlers to `MainWindow.PlaybackControls.cs`; queue and
  lifecycle state, IPC dispatch, XAML event names, and message contracts were
  left in place.
- The Release solution build passed after these moves. The focused web-asset
  suite passed 73/73; a later full run again produced 510 passed and 219
  `HttpListenerException: Access is denied` failures, matching the baseline.
- Interactive Windows smoke checks for the Links tab, playback controls, and
  queue/player controls were not available in this tool context; the phase exit
  gate remains open pending that manual validation.

**Exit gate:** the app builds, focused link/playback tests pass, and a Windows
smoke check confirms the Links tab, playback controls, and queue still behave
as before.

## Phase 3 — Split the largest web-server responsibilities

#### Pre-extraction contract — music dynamic folders (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/music/dynamic` | `PUT` creates and returns 200 JSON `{ ok, path }`; invalid JSON or a missing directory returns 400. `POST` saves settings and `DELETE` removes a `.rpDynamic` file; missing path returns 400, missing file returns 404, and success returns 200 JSON. Other methods use the existing GET handler; a missing path returns 400 and a missing file returns 404. |
| `/api/music/dynamic/expand` | Existing handler returns 400 for a missing path, 404 for a missing file, and 200 JSON `{ name, tracks, total }` on success. Track objects include their current name/path fields; filter, ordering, and expansion metadata are covered by `MusicDynamicFolderTests`. |
| `/api/music/browse` | Remains in the existing browse handler. Dynamic folder entries retain `isDynamic`, `dynamicPath`, and `trackCount`; `MusicDynamicFolderTests` covers discovery. |

#### Phase 3 progress — dynamic-folder handlers (2026-10-25)

- [x] Moved the five dynamic-folder handlers and their audio-extension list
  into [`WebServer.Handlers.MusicDynamicFolders.cs`](../../Services/Web/WebServer.Handlers.MusicDynamicFolders.cs).
  Route dispatch, the browse handler, and `.rpDynamic` browse discovery remain
  in place.
- [x] Release solution build passes with the two existing `WFAC010` warnings.
- [ ] Focused `MusicDynamicFolderTests` execution is still blocked: all 59
  tests fail while starting `HttpListener` with `Access is denied`, matching
  the previously recorded full-suite environment baseline.

#### Pre-extraction contract — lyrics endpoints (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/music/lyrics/offsets` | `GET` returns the stored JSON or 200 `{}` if absent; `POST` validates and stores JSON, returning 200 `{ ok: true }`. Invalid JSON returns 400, I/O failures return 500, and other methods return 405. |
| `/api/music/lyrics/offsets/export` | `POST` only. Requires an HTTP(S) `targetUrl` and object-valued `offsets`; invalid input returns 400. Success returns 200 `{ ok: true, pushed }`; an empty map returns `pushed: 0`. Peer rejection returns 200 `{ ok: false, error }`; transport failure returns 500 with that shape. |
| `/api/music/lyrics/export` | Accepts a JSON `targetUrl`; invalid JSON or URL returns 400. Missing cache returns 200 zero counts; otherwise returns 200 `{ ok, sent, skipped, failed, total, failSamples }`. |
| `/api/music/lyrics/import` | `GET ?index=1` returns a filename-to-size JSON object. `DELETE ?clear=1` clears all files; `DELETE ?key=...` removes one file (missing key is 400). Other requests import JSON at `?key=...`, limited to 1 byte–2 MiB; missing/invalid input returns 400, success returns 200 `{ ok: true }`, and I/O failures return 500. |

#### Phase 3 progress — lyrics endpoints (2026-10-25)

- [x] Moved the four lyrics endpoint handlers into
  [`WebServer.Handlers.MusicLyrics.cs`](../../Services/Web/WebServer.Handlers.MusicLyrics.cs);
  request dispatch and handler behavior were not changed.
- [x] Release solution build passes with the two existing `WFAC010` warnings.
- [ ] No focused lyrics API tests exist. `AppPaths` writes to shared roaming
  application data, so safe write-path tests need an isolation seam; HTTP
  integration execution also remains blocked by the recorded listener
  permission issue.

#### Pre-extraction contract — album-art and provider routes (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/music/album-art` | Missing `album` returns 400; a cache/provider miss returns 404; a hit returns JPEG bytes with `image/jpeg`. The handler does not restrict the request method. |
| `/api/music/album-art/import` | `GET ?index=1` returns a key-to-size JSON map; `DELETE ?clear=1` or `?key=...` returns `{ ok: true }` on success. Other requests import JPEG bytes at `?key=...`, limited to 1–5 MiB and checked for the JPEG signature; invalid input returns 400, success 200 `{ ok: true }`, and I/O errors 500. |
| `/api/music/album-art/export` | Accepts JSON `targetUrl`; invalid JSON/URL returns 400. Missing cache returns 200 zero counts; otherwise returns 200 `{ ok, sent, skipped, failed, total, failSamples }`. |
| `/api/music/album-art/scan/status` and `/scan/start` | Status returns 200 with `isRunning`, playlist/album counters, current playlist/album, message, timestamps, and elapsed seconds. Start returns 200 `{ ok, started, status, message }`, including when a scan is already running. |
| `/api/music/album-art/discogs-import/status` and `/start` | Status returns 200 with `isRunning`, record/error counters, source/message, timestamps, elapsed seconds, index path, and `hasIndex`. Start returns 400 for a missing path, 404 for a missing file, or 200 `{ ok, started, status, message }`. |
| `/api/music/wiki` | Missing artist returns 400; missing article returns 404; success returns 200 `{ html, pageUrl, imageUrl }`; timeout returns 504 and other fetch errors 502. |

No focused album-art or Wiki route tests were found in `RemotePlay.Tests`.

#### Pre-extraction contract — peer synchronization (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/sync/all` | Returns 200 `text/event-stream`; optional JSON `{ offsets: {...} }` is best-effort. Events use the existing `peer`, `step`, `step_done`, `step_error`, and `done` shapes; no peers produces a `done` event with a message, otherwise the final event includes `{ type, peers, sent, skipped, failed }`. |
| `/api/sync/full` | Same 200 SSE framing and event shapes, but emits a `clear` step before covers/lyrics/offsets. The final event includes `{ type, peers, sent, skipped, failed }`; no peers produces the existing message event. |

No focused peer-sync route tests were found in `RemotePlay.Tests`. The music
status route and M3U cache reset handler are not part of this extraction.

#### Phase 3 progress — peer synchronization (2026-10-25)

- [x] Moved the all-peer/full-sync SSE handlers and transfer helpers into
  [`WebServer.Handlers.MusicSync.cs`](../../Services/Web/WebServer.Handlers.MusicSync.cs).
  The Wiki artist-name helper now sits with the metadata handler; dispatch is
  unchanged.
- [x] Release solution build passes with the two existing `WFAC010` warnings.
- [ ] Focused peer-sync route tests are absent; integration execution remains
  blocked by the listener-permission baseline.

#### Phase 3 progress — album-art and metadata handlers (2026-10-25)

- [x] Moved the metadata/provider state and handlers into
  [`WebServer.Handlers.MusicMetadata.cs`](../../Services/Web/WebServer.Handlers.MusicMetadata.cs).
  Request dispatch and the music-scan/peer-sync section remain in place.
- [x] Release solution build passes with the two existing `WFAC010` warnings.
- [ ] Focused album-art/Wiki route tests are absent; integration execution is
  still subject to the listener-permission baseline.

#### Pre-extraction contract — generated diagnostic/setup pages (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/health` | Returns 200 JSON with the existing server, playback/index, thumbnail-cache, scan-status, preferences, and runtime fields. |
| `/health` | Returns 200 `text/html; charset=utf-8`; the page includes the diagnostic dashboard and runtime details. Existing API tests assert 200 and the HTML doctype. |
| `/settings` | Returns 200 `text/html; charset=utf-8` with `Cache-Control: no-store`; dynamic values are substituted into the existing settings template. |
| `/setup` | Returns 200 `text/html; charset=utf-8` with local and discovered-peer connection cards. |
| `/qr.svg` | Returns 200 `image/svg+xml`; uses the `url` query value or the existing local-host default. |
| `/setup-code.png` | Dispatch deliberately returns 404; preserve that behavior even though a private PNG handler exists. |

#### Phase 3 progress — generated pages (2026-10-25)

- [x] Moved health diagnostics, settings-template generation, runtime-health
  JSON, and setup-page handlers into
  [`WebServer.Handlers.Pages.Generated.cs`](../../Services/Web/WebServer.Handlers.Pages.Generated.cs).
  Request dispatch and the existing `/setup-code.png` 404 remain unchanged.
- [x] Updated the music-queue source-contract test to delimit the playlist
  method at its new in-file successor after the dynamic-folder extraction;
  assertions about playlist behavior are unchanged.
- [x] Release build and focused `WebAssetRegressionTests` pass (73/73).
- [ ] `/health` HTTP integration tests remain blocked by the listener-permission
  baseline.

#### Pre-extraction contract — Live TV catalog core (2026-10-25)

| Route | Existing dispatch and response contract |
| --- | --- |
| `/api/live-tv/catalog` | Returns 200 `{ ok: true, savedAt, channels }`; if loading fails, returns 200 `{ ok: false, savedAt, channels: [], error }`. |
| `/api/live-tv/reindex` | `POST` only; other methods return 405. Success returns the catalog shape above; failure returns 200 `{ ok: false, savedAt, channels: [], error }`. |
| `/api/live-tv/diagnostics` | Returns 200 JSON with `lastAttemptUtc`, `lastSuccessUtc`, `lastSavedAtUtc`, `channelCount`, channels/streams status codes, `fetchDurationMs`, and `lastError`. |

Catalog/cache state and methods are separable from playback-request
cancellation state: the latter remains in `WebServer.cs` because `Stop`,
request dispatch, and live-TV playback all share it. Existing pure catalog
tests cover channel filtering and host/port deduplication; HTTP route tests
still depend on `HttpListener`.

- [x] Mapped `WebServer.cs` shared state and methods. Extracted the cohesive
  Live TV catalog fields/provider/cache methods; retained listener lifecycle,
  common index/cache state, playback cancellation, rate limiting, and shared
  response/asset helpers in the core partial.
- [x] Release solution build and focused `LiveTvCatalogTests` pass (2/2).

- [x] Map the route and method groups in
  [`WebServer.Handlers.MusicLibrary.cs`](../../Services/Web/WebServer.Handlers.MusicLibrary.cs).
  Separate cohesive areas (for example, dynamic folders, lyrics, album-art
  lookup, and scan status) into additional `WebServer` partial files; do not
  change route dispatch or response contracts in the extraction. Music status
  and M3U cache reset remain with the browsing/indexing handlers because they
  directly use the shared library index state.
- [x] Review
  [`WebServer.Handlers.Pages.cs`](../../Services/Web/WebServer.Handlers.Pages.cs)
  and separate generated diagnostic/setup HTML from unrelated API handlers
  where a clear boundary exists. Keep the emitted HTML and endpoint behavior
  unchanged in the move.
- [x] Reduce
  [`WebServer.cs`](../../Services/Web/WebServer.cs) only after mapping which
  state and methods are true server lifecycle/orchestration responsibilities.
  Do not duplicate fields across partials or move shared state just to shorten
  the file; the remaining shared state is intentionally kept with lifecycle
  and cross-cutting server responsibilities.
- [x] Recorded each extracted route’s method/path and response contract before
  moving it. Existing dynamic-folder and health test coverage remains in place;
  absent lyrics/art/sync API tests and listener-blocked execution are documented
  above rather than silently treated as passing.

**Exit gate:** endpoint paths, HTTP methods, status codes, response payloads,
asset routes, and server startup/shutdown behavior are unchanged.

## Phase 4 — Make tests easier to navigate without weakening them

- [x] Split
  [`WebServerApiTests.cs`](../../RemotePlay.Tests/WebServerApiTests.cs) by
  endpoint area. Reuse
  [`WebServerTestServer.cs`](../../RemotePlay.Tests/WebServerTestServer.cs),
  which already provides a random-port startup helper and retries port
  conflicts; preserve per-test cache cleanup and disposal.
- [x] Split
  [`MusicDynamicFolderTests.cs`](../../RemotePlay.Tests/MusicDynamicFolderTests.cs)
  by behavior (creation, update/filtering, expansion) and share only fixtures
  that reduce setup without obscuring test intent.
- [x] Split
  [`WebAssetRegressionTests.cs`](../../RemotePlay.Tests/WebAssetRegressionTests.cs)
  by feature to make failures local and readable.
- [x] Keep source-contract assertions when they protect an important boundary,
  such as a generated asset path. Where possible, replace implementation-text
  assertions with behavior tests gradually; do not delete a guard until an
  equal or stronger test covers the behavior.
- [x] Extend the existing Deno/browser regression coverage one critical flow at
  a time. Prioritize real user-visible contracts already exercised or
  protected in the repository: movie-card playback, music queue handoff,
  podcast discovery, and the browser playback controls. Avoid introducing a
  new test dependency until the existing harness is shown to be insufficient.
- [x] Keep test names focused on externally visible behavior rather than
  private method names or source layout.

**Exit gate:** splitting test files changes discovery and organization only;
the same tests still run, temporary files are cleaned up, and flaky network or
port behavior is not masked.

#### Phase 4 execution record — 2026-10-25

- Split the API tests into core, Live TV, other API, podcast-discovery, and
  podcast-feed partials; the dynamic-folder tests into create, management,
  browse, and expand partials; and the web-asset tests into feature partials.
  Shared fixtures, cleanup, disposal, and test names were preserved.
- Test discovery remained 80 API, 59 dynamic-folder, and 73 web-asset tests
  (212 total). The focused web-asset suite passed 73/73.
- Added a Deno runtime test for cached podcast entry content and topic-scoped
  discovery. Both browser regression files pass 12/12; the command and required
  asset permissions are wired into CI, README, and the VS Code task.
- Source-contract tests that span the extracted browser modules now read the
  same concatenated `/app.js` module sequence; focused module-specific tests
  read `app-video-library.js` directly.
- The full .NET run remains at the recorded baseline: 510 passed, 219 failed,
  all 219 due to `HttpListenerException: Access is denied` during test-server
  setup. No listener failures were masked or skipped.

## Phase 5 — Organize browser assets incrementally

- [x] Split
  [`app-library.js`](../../WebAssets/app-library.js) only at cohesive
-  responsibility boundaries. Update the server-generated bundle in
  [`WebServer.cs`](../../Services/Web/WebServer.cs) in the same change and
  verify dependency/order assumptions.
- [x] Assess splitting
  [`styles.css`](../../WebAssets/styles.css). Defer it because selectors,
  responsive overrides, and feature cascade rules remain interleaved; no
  cascade-safe boundary was established. Preserve stylesheet order, responsive
  behavior, and grid/list separation; do not mass-format the file.
- [x] Preserve all `WebAssets` file names, HTTP paths, and service-worker cache
  behavior unless a separate change explicitly migrates them.
- [x] Keep the geographic JSON assets unless their routes and provenance are
  deliberately retired. Preserve the documentation in
  [`WEB_ASSET_PROVENANCE.md`](../WEB_ASSET_PROVENANCE.md).

**Exit gate:** the assembled `/app.js`, stylesheet cascade, static asset
routes, and service-worker behavior remain stable; relevant browser tests pass.

#### Phase 5 execution record — 2026-10-25

- Extracted the cohesive video-library section (1,351 lines, from its
  command-bar state through the shared `setStatus` boundary) into
  [`app-video-library.js`](../../WebAssets/app-video-library.js). The module is
  placed before `app-library.js` in the server's `/app.js` concatenation and
  the test mirror; script URL, stylesheet, static routes, service-worker cache,
  and geographic data assets are unchanged.
- The extracted module's top-level code is limited to video-state
  initialization; event wiring and network/timer setup remain in the other
  modules, so there are no new load-time side effects from the ordering change.
- Updated the two video-library source-contract tests to target the new module.
  Playback and Live TV contract tests that span modules now inspect the
  concatenated bundle instead of assuming those functions stay in
  `app-library.js`. The focused web-asset suite passes 73/73.
- The assembled bundle passed a JavaScript parse check; the Release solution
  build passed with 0 errors and the same two WFAC010 warnings. The new asset
  is copied to the Release `WebAssets` output.
- The Deno browser suite passes 12/12. CSS remains unsplit because the cascade
  boundary is not safe to demonstrate without behavior risk.
- The full .NET suite remains 510 passed / 219 failed; all failures are the
  baseline listener-permission error recorded in Phase 0.

## Phase 6 — CI, publish, and cleanup safeguards

- [x] Keep the Windows CI workflow's Release build, .NET tests, and Deno browser
  tests as minimum gates. CI, README, and the VS Code task now invoke both
  browser regression files. Defer adding a CI publish step until its clean-runner
  duration and output isolation are measured; retain the existing manual
  publish task and previously validated `4.1.0` output.
- [x] Review publish cleanup: the script removes only the two explicit
  generated Release output roots and still validates version metadata, required
  executables, LibVLC architecture, and the isolated player. No publish was run
  in this maintenance batch.
- [x] Keep formatting/lint enforcement incremental. A targeted formatter check
  across 36 changed C# files still reports 841 WHITESPACE diagnostics, so no
  mass formatting or CI-wide format gate was added; the changed Deno test files
  pass `deno fmt --check`.
- [x] Do not add blanket warning suppression or `TreatWarningsAsErrors`; the
  Release build still reports only the known two WFAC010 warnings.
- [x] Keep `bin`, `obj`, test results, publish output, local configuration, and
  crash dumps untracked; the build output and local configuration remain
  ignored.

#### Phase 6 review record — 2026-10-25

- The Windows workflow remains a read-only CI job with explicit .NET 8/10 SDKs,
  a Release solution build, the .NET suite, and Deno browser tests. Both Deno
  regression files are wired into CI, README instructions, and VS Code tasks.
- The publish script's cleanup targets are constrained to
  `bin\\Release\\net8.0-windows` and
  `RemotePlay.VideoPlayer\\bin\\Release\\net8.0-windows`; output checks remain
  intact. No GitHub release, upload, or new publish was performed.
- The Release build's two WFAC010 warnings remain unsuppressed. No new global
  formatting/lint gate was added against the repository's recorded baseline.
- `git status` shows only source, test, workflow, task, README, and plan files;
  generated build/publish outputs and local configuration are not staged or
  tracked.

## Remaining validation gates

- **Windows UI smoke test:** manually exercise the Links tab, server/local
  playback, queue handoff, and isolated-player controls. This tool context
  cannot interact with the WPF UI, so Phase 2's exit gate remains open.
- **HTTP integration tests:** rerun the full .NET suite in a Windows test
  context where `HttpListener` can bind. The last full run had 510 passed and
  219 failed because HTTP.sys denied wildcard listener registration without a
  matching URL reservation in the non-elevated test host. The app manifest
  already requires administrator elevation, but the VS Code launch profile was
  starting the DLL directly and bypassing it; the profile now launches the
  apphost executable. Run VS Code elevated for interactive debugging. Startup
  still reports the optional one-time `netsh http add urlacl` command for
  intentionally non-elevated hosting; no machine-level reservation was added
  here. Lyrics, peer-sync, album-art, and Wiki routes also lack focused API
  tests; lyrics file tests need an isolated `AppPaths` seam.
- **Publish before distribution:** the previously validated local `4.1.0`
  publish was intentionally left untouched and predates these maintenance
  changes. Run the documented publish validation after the remaining smoke and
  CI gates; no GitHub release or upload has been performed.
- **Deferred CSS/XAML work:** stylesheet extraction remains deferred because a
  cascade-safe boundary has not been established; XAML tab extraction remains
  deferred until its resource/event ownership can be validated interactively.

## Per-batch checklist (reusable workflow)

Use this sequence for each implementation batch:

- [ ] Confirm a clean or understood worktree; identify unrelated changes to
  preserve.
- [ ] State the behavior that must not change and select focused tests before
  editing.
- [ ] Make a mechanical extraction first; avoid simultaneous renames,
  formatting, API changes, and package changes.
- [ ] Build and run focused tests immediately after the move.
- [ ] Run the full relevant suite at the phase boundary and inspect the
  resulting diff for accidental behavior or generated-file changes.
- [ ] Perform the relevant Windows UI/browser smoke check; record any manual
  validation that automation cannot cover.
- [ ] Update this checklist only after the acceptance gate is met.

## Definition of done

- [x] The selected high-risk mixed-responsibility areas have smaller, coherent
  files without duplicating shared state; remaining hotspots and deferrals are
  documented above.
- [ ] Existing API, playback, IPC, asset-path, and user-interface behavior is
  preserved unless separately approved and tested; manual WPF and listener-
  dependent integration validation remain open.
- [ ] Release build, full .NET tests, browser regressions, and the documented
  portable publish validation pass from the documented workflow. The build,
  focused .NET asset tests, and browser regressions pass; the full suite and
  post-refactor publish validation remain open for the reasons above.
- [x] No generated output, local configuration, or unverified deletion is
  introduced into Git.
- [x] The archived cleanup plan's status is internally consistent.
- [ ] Archive this plan only after all applicable validation gates are complete.
