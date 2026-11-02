param(
    [ValidateSet('Debug', 'Release')][string]$Configuration = 'Debug',
    [ValidateSet('x64', 'ARM64')][string]$Platform = 'x64',
    [switch]$LockedMode,
    [switch]$UiTests,
    [string]$ResultsDirectory = 'artifacts/test-results'
)
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location $projectRoot
try {
    $localDotnet = Join-Path $projectRoot '.tools\dotnet\dotnet.exe'
    $dotnet = if (Test-Path $localDotnet) { $localDotnet } else { 'dotnet' }
    if (Test-Path $localDotnet) { $env:DOTNET_ROOT = Split-Path $localDotnet -Parent }
    $env:DOTNET_CLI_HOME = Join-Path $projectRoot '.dotnet-home'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
    $env:DOTNET_NOLOGO = '1'
    $restoreArguments = @('restore', 'Glacier.sln', "-p:Platform=$Platform")
    if ($LockedMode) { $restoreArguments += '--locked-mode' }
    & $dotnet @restoreArguments
    if ($LASTEXITCODE) { throw 'Dependency restore failed.' }
    & $dotnet build Glacier.sln --no-restore -c $Configuration "-p:Platform=$Platform" -m:1 -nr:false
    if ($LASTEXITCODE) { throw 'Build failed.' }
    & $dotnet test tests/Core.Tests/Core.Tests.csproj --no-build --no-restore -c $Configuration "-p:Platform=$Platform" --logger 'trx;LogFileName=core.trx' --results-directory $ResultsDirectory
    if ($LASTEXITCODE) { throw 'Unit tests failed.' }
    if ($UiTests) {
        $rid = if ($Platform -eq 'ARM64') { 'win-arm64' } else { 'win-x64' }
        $env:GLACIER_APP_EXE = Join-Path $projectRoot "src\Glacier.App\bin\$Platform\$Configuration\net8.0-windows10.0.22621.0\$rid\Glacier.App.exe"
        $env:GLACIER_TEST_ARTIFACTS = Join-Path $projectRoot 'artifacts\ui'
        & $dotnet test tests/UI.Tests/UI.Tests.csproj --no-build --no-restore -c $Configuration "-p:Platform=$Platform" --logger 'trx;LogFileName=ui.trx' --results-directory $ResultsDirectory
        if ($LASTEXITCODE) { throw 'UI tests failed.' }
    }
}
finally { Pop-Location }
