param(
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$AssetDirectory,
    [Parameter(Mandatory)][string]$Version,
    [ValidateSet('x64','arm64')][string]$Architecture = 'x64'
)
$ErrorActionPreference = 'Stop'
$PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path.TrimEnd([char[]]'\/')
$AssetDirectory = (Resolve-Path -LiteralPath $AssetDirectory).Path.TrimEnd([char[]]'\/')
$required = @('Glacier.App.exe','Glacier.App.dll','GlacierLauncher.exe','Glacier.Config.exe',
    'Glacier.App.pri','App.xbf','MainWindow.xbf','Themes\Tokens.xbf',
    'Assets\Fonts\Inter.ttf','Assets\Fonts\OFL.txt','LICENSE','README.md',
    'RELEASE-NOTES.md','BETA-TEST-CHECKLIST.md','THIRD-PARTY-NOTICES.md',
    'INSTALLATION-TERMS.txt','licenses\packages.json','licenses\Inter-OFL.txt','licenses\Inno-Setup.txt','release.json')
foreach ($relativePath in $required) {
    if (-not (Test-Path -LiteralPath (Join-Path $PackageDirectory $relativePath) -PathType Leaf)) { throw "Missing beta file: $relativePath" }
}
$manifest = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PackageDirectory 'release.json') | ConvertFrom-Json
if ($manifest.Version -ne $Version -or $manifest.Architecture -ne $Architecture -or -not $manifest.SelfContained) { throw 'Package metadata does not match the requested release.' }
foreach ($binary in @('Glacier.App.exe','Glacier.App.dll','GlacierLauncher.exe','Glacier.Config.exe')) {
    $versionInfo = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $PackageDirectory $binary))
    $numericVersion = @($versionInfo.FileMajorPart,$versionInfo.FileMinorPart,$versionInfo.FileBuildPart,$versionInfo.FilePrivatePart) -join '.'
    if ($numericVersion -ne $manifest.FileVersion -or -not $versionInfo.ProductVersion.StartsWith($Version)) { throw "Incorrect binary version: $binary" }
}
$files = @(Get-ChildItem -LiteralPath $PackageDirectory -Recurse -File)
$unwanted = @($files | Where-Object { $_.Extension -in @('.pdb','.log','.dmp','.dmg','.fig','.pfx','.p12') -or $_.FullName -match '[\\/]apple-kit[\\/]' })
if ($unwanted.Count) { throw ('Unexpected distribution files: ' + ($unwanted.Name -join ', ')) }
$inventory = @(Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PackageDirectory 'licenses\packages.json') | ConvertFrom-Json)
foreach ($packageName in @('CommunityToolkit.Mvvm','Microsoft.WindowsAppSDK','Microsoft.Windows.SDK.NET.Ref',"Microsoft.NETCore.App.Runtime.win-$Architecture",'Serilog')) {
    if (-not ($inventory | Where-Object { $_.Package -eq $packageName })) { throw "Missing component license: $packageName" }
}
$setupPath = Join-Path $AssetDirectory "Glacier-Setup-$Version-$Architecture.exe"
$zipPath = Join-Path $AssetDirectory "Glacier-$Version-$Architecture.zip"
if (-not (Test-Path -LiteralPath $setupPath) -or -not (Test-Path -LiteralPath $zipPath)) { throw 'Both the installer and ZIP are required.' }
$setupVersion = [Diagnostics.FileVersionInfo]::GetVersionInfo($setupPath)
$setupNumericVersion = @($setupVersion.FileMajorPart,$setupVersion.FileMinorPart,$setupVersion.FileBuildPart,$setupVersion.FilePrivatePart) -join '.'
if ($setupNumericVersion -ne $manifest.FileVersion -or -not $setupVersion.ProductVersion.StartsWith($Version)) { throw 'Incorrect installer version.' }
$checksumEntries = @(Get-Content -LiteralPath (Join-Path $AssetDirectory 'SHA256SUMS.txt'))
foreach ($line in $checksumEntries) {
    if ($line -notmatch '^([a-f0-9]{64})  ([^\\/]+)$') { throw 'Malformed checksum entry.' }
    $expectedHash = $Matches[1]
    $assetName = $Matches[2]
    if ((Get-FileHash -LiteralPath (Join-Path $AssetDirectory $assetName) -Algorithm SHA256).Hash.ToLowerInvariant() -ne $expectedHash) { throw "Checksum mismatch: $assetName" }
}
foreach ($assetName in @((Split-Path $setupPath -Leaf),(Split-Path $zipPath -Leaf),'release.json')) {
    if (-not ($checksumEntries | Where-Object { $_.EndsWith('  ' + $assetName) })) { throw "Asset has no checksum: $assetName" }
}
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
try {
    $entries = @($archive.Entries | Where-Object { $_.Name })
    if ($entries.Count -ne $files.Count) { throw 'ZIP file count differs from the verified package.' }
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        foreach ($file in $files) {
            $relativePath = $file.FullName.Substring($PackageDirectory.Length + 1).Replace('\','/')
            $entry = $archive.GetEntry('Glacier/' + $relativePath)
            if (-not $entry -or $entry.Length -ne $file.Length) { throw "Missing or changed ZIP entry: $relativePath" }
            $stream = $entry.Open()
            try { $hash = [BitConverter]::ToString($sha.ComputeHash($stream)).Replace('-','') } finally { $stream.Dispose() }
            if ($hash -ne (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash) { throw "ZIP content mismatch: $relativePath" }
        }
    }
    finally { $sha.Dispose() }
}
finally { $archive.Dispose() }
Write-Output ('Verified {0} {1}: binary versions, runtime resources, licenses, {2} ZIP files and SHA-256 checksums.' -f $Version,$Architecture,$files.Count)
