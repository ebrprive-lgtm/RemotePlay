param(
    [ValidateSet('PortableWinX64', 'SelfContainedWinX64')]
    [string]$Profile = 'PortableWinX64'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'RemotePlay.csproj'
$releaseOutputRoot = Join-Path $repoRoot 'bin\Release\net8.0-windows'
$videoPlayerOutputRoot = Join-Path $repoRoot 'RemotePlay.VideoPlayer\bin\Release\net8.0-windows'
$publishRoot = 'V:\@Tools\RemotePlay'
$publishDir = $publishRoot + [System.IO.Path]::DirectorySeparatorChar
$runtimeIdentifier = 'win-x64'
$selfContained = $Profile -eq 'SelfContainedWinX64'
$selfContainedArgument = $selfContained.ToString().ToLowerInvariant()

$projectXml = [System.IO.File]::ReadAllText($project)
$versionMatches = [regex]::Matches($projectXml, '<Version>\s*(?<value>\d+\.\d+\.\d+)\s*</Version>')
if ($versionMatches.Count -ne 1) {
    throw "Expected exactly one numeric major.minor.patch Version in $project."
}

$currentVersion = [Version]::Parse($versionMatches[0].Groups['value'].Value)
$nextVersion = '{0}.{1}.{2}' -f $currentVersion.Major, $currentVersion.Minor, ($currentVersion.Build + 1)
$nextAssemblyVersion = "$nextVersion.0"

function Set-ProjectVersionValue([string]$xml, [string]$property, [string]$value) {
    $escapedProperty = [regex]::Escape($property)
    $pattern = "(<$escapedProperty>)[^<]*(</$escapedProperty>)"
    $matches = [regex]::Matches($xml, $pattern)
    if ($matches.Count -ne 1) {
        throw "Expected exactly one <$property> element in RemotePlay.csproj."
    }

    $match = $matches[0]
    $replacement = $match.Groups[1].Value + $value + $match.Groups[2].Value
    return $xml.Substring(0, $match.Index) + $replacement + $xml.Substring($match.Index + $match.Length)
}

function Stop-ProcessForPublish([System.Diagnostics.Process]$process) {
    $process.Refresh()
    if ($process.HasExited) {
        return
    }

    Write-Host "Closing $($process.ProcessName) (PID $($process.Id))..."
    $closeRequested = $process.CloseMainWindow()
    if (-not $closeRequested -or -not $process.WaitForExit(10000)) {
        Stop-Process -Id $process.Id -Force -ErrorAction Stop
        if (-not $process.WaitForExit(10000)) {
            throw "Could not stop $($process.ProcessName) (PID $($process.Id)) before publishing."
        }
    }
}

$updatedProjectXml = Set-ProjectVersionValue $projectXml 'Version' $nextVersion
$updatedProjectXml = Set-ProjectVersionValue $updatedProjectXml 'AssemblyVersion' $nextAssemblyVersion
$updatedProjectXml = Set-ProjectVersionValue $updatedProjectXml 'FileVersion' $nextAssemblyVersion

if (-not (Test-Path -LiteralPath 'V:\' -PathType Container)) {
    throw 'Publish destination drive V: is not available.'
}
New-Item -ItemType Directory -Path $publishRoot -Force | Out-Null

Write-Host "Publishing RemotePlay ($Profile, $runtimeIdentifier) version $nextVersion to $publishRoot..."

foreach ($outputDirectory in @($releaseOutputRoot, $videoPlayerOutputRoot)) {
    if (Test-Path -LiteralPath $outputDirectory) {
        Remove-Item -LiteralPath $outputDirectory -Recurse -Force
    }
}

$publishArguments = @(
    $project,
    '--configuration', 'Release',
    '--runtime', $runtimeIdentifier,
    '--self-contained', $selfContainedArgument,
    "/p:Version=$nextVersion",
    "/p:AssemblyVersion=$nextAssemblyVersion",
    "/p:FileVersion=$nextAssemblyVersion",
    "/p:PublishDir=$publishDir"
)

foreach ($processName in @('RemotePlay', 'RemotePlay.VideoPlayer')) {
    $targetExecutable = if ($processName -eq 'RemotePlay.VideoPlayer') {
        Join-Path $publishRoot 'RemotePlay.VideoPlayer\RemotePlay.VideoPlayer.exe'
    } else {
        Join-Path $publishRoot 'RemotePlay.exe'
    }
    foreach ($process in @(Get-Process -Name $processName -ErrorAction SilentlyContinue)) {
        $processPath = $process.Path
        if (
            -not [string]::IsNullOrWhiteSpace($processPath) -and
            -not [string]::Equals(
                [System.IO.Path]::GetFullPath($processPath),
                [System.IO.Path]::GetFullPath($targetExecutable),
                [System.StringComparison]::OrdinalIgnoreCase)
        ) {
            continue
        }

        Stop-ProcessForPublish $process
    }
}

& dotnet publish @publishArguments
$publishExitCode = $LASTEXITCODE
if ($publishExitCode -ne 0) {
    throw "dotnet publish failed with exit code $publishExitCode."
}

$versionFile = Join-Path $publishRoot 'version.txt'
if (-not (Test-Path -LiteralPath $versionFile -PathType Leaf)) {
    throw "Publish output is missing version.txt: $versionFile"
}

$publishedVersion = (Get-Content -LiteralPath $versionFile -Raw).Trim()
if ($publishedVersion -ne $nextVersion) {
    throw "Published version '$publishedVersion' does not match expected version '$nextVersion'."
}

$requiredFiles = @(
    'RemotePlay.exe',
    'RemotePlay.dll',
    'RemotePlay.runtimeconfig.json',
    'RemotePlay.VideoPlayer\RemotePlay.VideoPlayer.exe',
    'libvlc\win-x64\libvlc.dll',
    'libvlc\win-x64\libvlccore.dll',
    'RemotePlay.VideoPlayer\libvlc\win-x64\libvlc.dll',
    'RemotePlay.VideoPlayer\libvlc\win-x64\libvlccore.dll'
)
foreach ($relativePath in $requiredFiles) {
    $path = Join-Path $publishRoot $relativePath
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Publish output is missing required file: $path"
    }
}

foreach ($libVlcRoot in @(
    (Join-Path $publishRoot 'libvlc'),
    (Join-Path $publishRoot 'RemotePlay.VideoPlayer\libvlc')
)) {
    foreach ($unsupportedArchitecture in @('win-x86', 'win-arm64')) {
        $path = Join-Path $libVlcRoot $unsupportedArchitecture
        if (Test-Path -LiteralPath $path) {
            throw "Unexpected LibVLC architecture in x64 publish: $path"
        }
    }
}

$utf8WithBom = [System.Text.UTF8Encoding]::new($true)
[System.IO.File]::WriteAllText($project, $updatedProjectXml, $utf8WithBom)

Write-Host "Publish output root: $publishRoot"
Write-Host "Published version: $publishedVersion"
Write-Host "Project version bumped to: $nextVersion"
