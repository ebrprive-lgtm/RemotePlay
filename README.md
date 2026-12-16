# RemotePlay

RemotePlay is a Windows x64 media library and playback application. It combines
a WPF desktop app, a browser-based remote interface, and an isolated VLC video
player process.

## Supported environment

- Windows x64.
- .NET 10 SDK (10.0.402 was used for the repository baseline); the application
  targets `net8.0-windows`.
- Deno 2.x is optional and is only needed for the browser regression tests.
- FFmpeg and FFprobe on `PATH` are optional; they are used for browser video
  compatibility conversion and media diagnostics.

The `PortableWinX64` publish is framework-dependent and requires the .NET 8
Windows Desktop Runtime on the target machine. `SelfContainedWinX64` includes
the main app's .NET runtime. Both profiles include the x64 LibVLC runtime and
the isolated video player; distribute the complete publish directory.

## Build, test, and run

Run these commands from the repository root in PowerShell:

```powershell
dotnet build .\RemotePlay.slnx --configuration Release
dotnet test .\RemotePlay.Tests\RemotePlay.Tests.csproj --configuration Release
deno test --allow-read=WebAssets/app-live-tv.js --allow-read=WebAssets/app-podcasts.js .\RemotePlay.Tests\WebAssets\app-live-tv.browser.test.mjs .\RemotePlay.Tests\WebAssets\app-podcasts.browser.test.mjs
dotnet run --project .\RemotePlay.csproj
```

VS Code's **Terminal > Run Task** menu also exposes the Release build, both test
suites, and the two x64 publish profiles.

The Deno command is optional when Deno is not installed. `remoteplay.example.json`
is a sanitized configuration reference, not a replacement for the app's
per-user configuration.

## HTTP listener permissions

RemotePlay uses a wildcard HTTP.sys listener to accept connections from other
devices on the LAN, and its application manifest requires administrator
elevation. For VS Code debugging, start VS Code as administrator; the launch
profile starts the apphost executable so Windows applies the manifest. If a
non-elevated DLL host is used intentionally and startup reports **Access is
denied**, the startup error provides a one-time `netsh http add urlacl` command
for the configured scheme and port.

## Codebase map

- `RemotePlay.csproj`, `App.xaml`, `DependencyInjection/`, `UI/`,
  `ViewModels/`, `Controls/`, and `Mvvm/` contain the WPF application and its
  presentation/composition code.
- `Services/`, `Abstractions/`, `Infrastructure/`, `Models/`, and `Helpers/`
  contain application services, shared contracts, and supporting code.
- `Services/Web/` implements the web server; `WebAssets/` contains its browser
  client. The server assembles `/app.js`, so asset names and order are runtime
  contracts.
- `RemotePlay.VideoPlayer/` is the isolated video-player process.
- `RemotePlay.Tests/` contains .NET tests and Deno browser regression tests
  under `WebAssets/`.
- `BenchmarkSuite1/` contains benchmarks. `build/`, `.github/workflows/`, and
  `docs/` contain publishing, CI, and project documentation.

## Publish

From PowerShell, run the portable (framework-dependent) x64 publish:

```powershell
.\build\Publish-RemotePlay.ps1 -Profile PortableWinX64
```

To include the main app's .NET runtime, use:

```powershell
.\build\Publish-RemotePlay.ps1 -Profile SelfContainedWinX64
```

Each successful publish automatically increments the patch version (for example,
`4.1.0` to `4.1.1`) and updates the project version fields. The validated x64
publish output is `V:\@Tools\RemotePlay`; existing files such as `Backups` in
that directory are preserved. Before copying the new build, the script closes
running RemotePlay and RemotePlay.VideoPlayer processes from that publish folder.

## Documentation

- [Certificate help guide](docs/user-guide/CERTIFICATE_HELP_INSTRUCTIONS.md)
- [Isolated video player testing guide](docs/testing/VIDEO_PLAYER_ISOLATION_TESTING.md)
- [Active plans and suggestions](docs/plans/)
- [Completed plans and suggestions archive](docs/archive/)
- [Repository cleanup plan](docs/archive/REPOSITORY_CLEANUP_PLAN.md)
