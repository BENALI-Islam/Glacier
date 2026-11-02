param(
    [ValidateSet('x64', 'ARM64')][string]$Platform = 'x64',
    [string]$Version,
    [string]$InnoCompiler,
    [switch]$SkipVerification
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
[xml]$buildProperties = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $projectRoot 'Directory.Build.props')
if ([string]::IsNullOrWhiteSpace($Version)) { $Version = [string]$buildProperties.Project.PropertyGroup.Version }
if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(?:-(?:beta|rc)\.(\d+))?$') {
    throw 'Use a numeric version or a numbered beta/rc, such as 1.0.0-beta.1.'
}
$versionParts = @([int]$Matches[1], [int]$Matches[2], [int]$Matches[3])
$revision = if ($Matches[4]) { [int]$Matches[4] } else { 0 }
if (@($versionParts + $revision | Where-Object { $_ -gt 65535 }).Count) { throw 'Windows version components must be at most 65535.' }
$fileVersion = ($versionParts + $revision) -join '.'
$assemblyVersion = ($versionParts + 0) -join '.'
$runtime = if ($Platform -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
$archFolder = if ($Platform -eq 'ARM64') { 'arm64' } else { 'x64' }

if ([string]::IsNullOrWhiteSpace($InnoCompiler)) {
    $command = Get-Command iscc.exe -ErrorAction SilentlyContinue
    if ($command) { $InnoCompiler = $command.Source }
    $candidates = @((Join-Path $projectRoot '.tools\inno\ISCC.exe'))
    foreach ($programRoot in @([Environment]::GetEnvironmentVariable('ProgramFiles(x86)'), $env:ProgramFiles)) {
        if ($programRoot -and (Test-Path -LiteralPath $programRoot)) {
            $candidates += @(Get-ChildItem -LiteralPath $programRoot -Directory -Filter 'Inno Setup*' |
                Sort-Object Name -Descending | ForEach-Object { Join-Path $_.FullName 'ISCC.exe' })
        }
    }
    if (-not $InnoCompiler) {
        $InnoCompiler = $candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
    }
}
if (-not $InnoCompiler -or -not (Test-Path -LiteralPath $InnoCompiler)) {
    throw 'Inno Setup 6 or newer is required. Pass -InnoCompiler or use .tools\inno\ISCC.exe.'
}
$InnoCompiler = (Resolve-Path -LiteralPath $InnoCompiler).Path
$dotnet = Join-Path $projectRoot '.tools\dotnet\dotnet.exe'
if (Test-Path -LiteralPath $dotnet) { $env:DOTNET_ROOT = Split-Path $dotnet -Parent } else { $dotnet = 'dotnet' }
$env:DOTNET_CLI_HOME = Join-Path $projectRoot '.dotnet-home'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

# Fresh output preserves every previous package and local file.
$runId = (Get-Date -Format 'yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8)
$releaseRoot = Join-Path $projectRoot "artifacts\releases\$Version\$archFolder\$runId"
$appOutput = Join-Path $releaseRoot 'publish\app'
$launcherOutput = Join-Path $releaseRoot 'publish\launcher'
$configOutput = Join-Path $releaseRoot 'publish\config'
$packageRoot = Join-Path $releaseRoot 'package'
$packageDirectory = Join-Path $packageRoot 'Glacier'
$assetDirectory = Join-Path $releaseRoot 'assets'
New-Item -ItemType Directory -Force -Path $appOutput,$launcherOutput,$configOutput,$packageDirectory,$assetDirectory | Out-Null

Push-Location $projectRoot
try {
    if (-not $SkipVerification) {
        & (Join-Path $projectRoot 'tools\build.ps1') -Configuration Release -Platform $Platform -LockedMode -ResultsDirectory (Join-Path $releaseRoot 'test-results')
    }
    $sourceRevision = ''
    $sourceDirty = $null
    if (Test-Path -LiteralPath (Join-Path $projectRoot '.git')) {
        $sourceRevision = (& git rev-parse HEAD).Trim()
        if ($LASTEXITCODE) { throw 'Cannot read the source revision.' }
        & git -c core.safecrlf=false diff --quiet HEAD --
        if ($LASTEXITCODE -gt 1) { throw 'Cannot inspect source changes.' }
        $sourceDirty = $LASTEXITCODE -ne 0
    }
    foreach ($target in @(
        @{ Project='Glacier.App'; Output=$appOutput },
        @{ Project='GlacierLauncher'; Output=$launcherOutput },
        @{ Project='Glacier.Config'; Output=$configOutput }
    )) {
        $publishArgs = @('publish', (Join-Path $projectRoot ("src\" + $target.Project + '\' + $target.Project + '.csproj')),
            '-c', 'Release', "-p:Platform=$Platform", "-p:Version=$Version", "-p:FileVersion=$fileVersion",
            "-p:AssemblyVersion=$assemblyVersion", "-p:SourceRevisionId=$sourceRevision",
            '-r', $runtime, '--self-contained', 'true', '--no-restore', '-m:1', '-nodeReuse:false', '-o', $target.Output)
        & $dotnet @publishArgs
        if ($LASTEXITCODE) { throw ($target.Project + ' publish failed.') }
    }
    foreach ($resource in @('Glacier.App.pri','App.xbf','MainWindow.xbf','Themes\Tokens.xbf','Assets\Fonts\Inter.ttf','Assets\Fonts\OFL.txt')) {
        if (-not (Test-Path -LiteralPath (Join-Path $appOutput $resource))) { throw "Missing application resource: $resource" }
    }
    $excludedExtensions = @('.pdb','.log','.dmp','.ilk','.tmp')
    foreach ($file in Get-ChildItem -LiteralPath $appOutput -File -Recurse) {
        if ($excludedExtensions -contains $file.Extension.ToLowerInvariant()) { continue }
        $destination = Join-Path $packageDirectory $file.FullName.Substring($appOutput.Length + 1)
        New-Item -ItemType Directory -Force -Path (Split-Path $destination -Parent) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $destination
    }
    Copy-Item -LiteralPath (Join-Path $launcherOutput 'GlacierLauncher.exe'),(Join-Path $configOutput 'Glacier.Config.exe') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $projectRoot 'LICENSE') -Destination $packageDirectory
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'portable-readme.md') -Destination (Join-Path $packageDirectory 'README.md')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\third-party.md') -Destination (Join-Path $packageDirectory 'third-party.md')
    $notesPath = Join-Path $projectRoot "docs\releases\$Version.md"
    if (-not (Test-Path -LiteralPath $notesPath)) { throw "Release notes are required: $notesPath" }
    Copy-Item -LiteralPath $notesPath -Destination (Join-Path $packageDirectory 'RELEASE-NOTES.md')
    Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\version-1-test-plan.md') -Destination (Join-Path $packageDirectory 'BETA-TEST-CHECKLIST.md')
    & (Join-Path $projectRoot 'tools\collect-notices.ps1') -ProjectRoot $projectRoot -PackageDirectory $packageDirectory -Runtime $runtime -InnoCompiler $InnoCompiler

    $manifest = [ordered]@{
        Version=$Version; FileVersion=$fileVersion; Architecture=$archFolder
        MinimumWindowsBuild=22621; SelfContained=$true; Signed=$false
        SourceRevision=$sourceRevision; SourceHasTrackedChanges=$sourceDirty
        BuiltAtUtc=[DateTime]::UtcNow.ToString('o')
    }
    $manifest | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $packageDirectory 'release.json') -Encoding UTF8
    & $InnoCompiler "/DMyArch=$archFolder" "/DMyVersion=$Version" "/DMyFileVersion=$fileVersion" "/DMySourceRoot=$packageDirectory" "/DMyOutputDir=$assetDirectory" (Join-Path $PSScriptRoot 'Glacier.iss')
    if ($LASTEXITCODE) { throw 'Installer compilation failed.' }
    $zipPath = Join-Path $assetDirectory "Glacier-$Version-$archFolder.zip"
    & (Join-Path $projectRoot 'tools\create-release-zip.ps1') -PackageRoot $packageRoot -OutputFile $zipPath
    Copy-Item -LiteralPath (Join-Path $packageDirectory 'release.json') -Destination $assetDirectory
    @(Get-ChildItem -LiteralPath $assetDirectory -File | Sort-Object Name | ForEach-Object {
        (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant() + '  ' + $_.Name
    }) | Set-Content -LiteralPath (Join-Path $assetDirectory 'SHA256SUMS.txt') -Encoding ASCII
    & (Join-Path $projectRoot 'tools\verify-release.ps1') -PackageDirectory $packageDirectory -AssetDirectory $assetDirectory -Version $Version -Architecture $archFolder
    [ordered]@{ Version=$Version; PackageDirectory=$packageDirectory; AssetDirectory=$assetDirectory; SourceRevision=$sourceRevision } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $releaseRoot 'build.json') -Encoding UTF8
    Write-Output "Verified release assets: $assetDirectory"
}
finally { Pop-Location }
