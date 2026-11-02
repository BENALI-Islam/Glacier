param(
    [Parameter(Mandatory)][string]$ProjectRoot,
    [Parameter(Mandatory)][string]$PackageDirectory,
    [Parameter(Mandatory)][string]$Runtime,
    [Parameter(Mandatory)][string]$InnoCompiler
)
$ErrorActionPreference = 'Stop'
$licenseRoot = Join-Path $PackageDirectory 'licenses'
New-Item -ItemType Directory -Force -Path $licenseRoot | Out-Null
$dependencies = @{}
foreach ($project in @('Glacier.App','GlacierLauncher','Glacier.Config')) {
    $assets = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $ProjectRoot "src\$project\obj\project.assets.json") | ConvertFrom-Json
    $packageFolders = @($assets.packageFolders.PSObject.Properties.Name)
    foreach ($library in $assets.libraries.PSObject.Properties) {
        if ($library.Value.type -ne 'package') { continue }
        foreach ($folder in $packageFolders) {
            $path = Join-Path $folder $library.Value.path
            if (Test-Path -LiteralPath $path) { $dependencies[$library.Name] = $path; break }
        }
    }
    foreach ($framework in $assets.project.frameworks.PSObject.Properties) {
        foreach ($download in $framework.Value.downloadDependencies) {
            $version = $download.version.Trim([char[]]'[]').Split(',')[0].Trim()
            $key = $download.name + '/' + $version
            foreach ($folder in $packageFolders) {
                $path = Join-Path $folder $key.ToLowerInvariant()
                if (Test-Path -LiteralPath $path) { $dependencies[$key] = $path; break }
            }
        }
    }
}
$publishedDependencies = Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $PackageDirectory 'Glacier.App.deps.json') | ConvertFrom-Json
foreach ($library in $publishedDependencies.libraries.PSObject.Properties) {
    if (-not $library.Name.StartsWith('runtimepack.')) { continue }
    $key = $library.Name.Substring('runtimepack.'.Length)
    foreach ($folder in $packageFolders) {
        $path = Join-Path $folder $key.ToLowerInvariant()
        if (Test-Path -LiteralPath $path) { $dependencies[$key] = $path; break }
    }
    if (-not $dependencies.ContainsKey($key)) { throw "Runtime license package is missing: $key" }
}
$inventory = [System.Collections.Generic.List[object]]::new()
$terms = [System.Text.StringBuilder]::new()
$termHashes = @{}
[void]$terms.AppendLine('Glacier: original source under MIT. Bundled components retain the licenses below and in the licenses directory.')
[void]$terms.AppendLine((Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $ProjectRoot 'LICENSE')))
foreach ($key in $dependencies.Keys | Sort-Object) {
    $packagePath = $dependencies[$key]
    $specPath = Get-ChildItem -LiteralPath $packagePath -Filter '*.nuspec' -File | Select-Object -First 1
    if (-not $specPath) { throw "Package metadata missing: $key" }
    [xml]$spec = Get-Content -Raw -Encoding UTF8 -LiteralPath $specPath.FullName
    $metadata = $spec.package.metadata
    $licenseType = [string]$metadata.license.type
    $licenseValue = [string]$metadata.license.'#text'
    $destination = Join-Path $licenseRoot ($key -replace '/', '-')
    New-Item -ItemType Directory -Force -Path $destination | Out-Null
    Copy-Item -LiteralPath $specPath.FullName -Destination $destination
    $licenseFiles = @(Get-ChildItem -LiteralPath $packagePath -File -Recurse | Where-Object {
        $_.Name -match '^(LICENSE|LICENCE|NOTICE|THIRD-PARTY-NOTICES|sdk_license)(\.|$)'
    })
    if ($licenseType -eq 'file') {
        $declaredLicense = Join-Path $packagePath $licenseValue
        if (-not (Test-Path -LiteralPath $declaredLicense)) { throw "Declared license missing: $key/$licenseValue" }
        if ($licenseFiles.FullName -notcontains $declaredLicense) { $licenseFiles += Get-Item -LiteralPath $declaredLicense }
    }
    foreach ($file in $licenseFiles) {
        $targetPath = Join-Path $destination $file.FullName.Substring($packagePath.Length + 1)
        New-Item -ItemType Directory -Force -Path (Split-Path $targetPath -Parent) | Out-Null
        Copy-Item -LiteralPath $file.FullName -Destination $targetPath
    }
    if ($licenseType -eq 'expression' -and $licenseValue -eq 'MIT' -and -not $licenseFiles.Count) {
        $copyright = [string]$metadata.copyright
        if (-not $copyright) { $copyright = 'Copyright ' + [string]$metadata.authors }
        (Get-Content -Raw -Encoding UTF8 -LiteralPath (Join-Path $ProjectRoot 'LICENSE')).Replace('Copyright (c) 2026 Glacier contributors', $copyright) |
            Set-Content -LiteralPath (Join-Path $destination 'LICENSE.txt') -Encoding UTF8
    }
    elseif ($licenseType -eq 'expression' -and $licenseValue -eq 'Apache-2.0') {
        Copy-Item -LiteralPath (Join-Path $ProjectRoot 'installer\licenses\Apache-2.0.txt') -Destination $destination
    }
    $inventory.Add([ordered]@{
        Package=[string]$metadata.id; Version=[string]$metadata.version
        Authors=[string]$metadata.authors; Copyright=[string]$metadata.copyright
        LicenseType=$licenseType; License=$licenseValue; LicenseUrl=[string]$metadata.licenseUrl
        Repository=[string]$metadata.repository.url; FilesDirectory=('licenses/' + ($key -replace '/', '-'))
    })
    if ($licenseType -eq 'file') {
        $termsPath = Join-Path $packagePath $licenseValue
        $termsHash = (Get-FileHash -LiteralPath $termsPath -Algorithm SHA256).Hash
        if (-not $termHashes.ContainsKey($termsHash)) {
            $termHashes[$termsHash] = $true
            [void]$terms.AppendLine([Environment]::NewLine + [string]$metadata.id + ' ' + [string]$metadata.version)
            [void]$terms.AppendLine((Get-Content -Raw -Encoding UTF8 -LiteralPath $termsPath))
        }
    }
}
$innoLicense = Join-Path (Split-Path $InnoCompiler -Parent) 'license.txt'
if (-not (Test-Path -LiteralPath $innoLicense)) { throw 'Inno Setup license file is missing.' }
Copy-Item -LiteralPath $innoLicense -Destination (Join-Path $licenseRoot 'Inno-Setup.txt')
Copy-Item -LiteralPath (Join-Path $ProjectRoot 'src\Glacier.App\Assets\Fonts\OFL.txt') -Destination (Join-Path $licenseRoot 'Inter-OFL.txt')
$inventory | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $licenseRoot 'packages.json') -Encoding UTF8
$notice = [System.Collections.Generic.List[string]]::new()
$notice.Add('# Bundled dependency notices')
$notice.Add('')
$notice.Add('Original Glacier source: MIT. Inter: SIL OFL 1.1. Inno Setup: see licenses/Inno-Setup.txt. Dependencies retain their own terms; the inventory also includes build-only packages. Legacy Windows SDK packages retain their license URLs; the Windows SDK terms are included with Microsoft.Windows.SDK.BuildTools.MSIX.')
$notice.Add('')
foreach ($item in $inventory) {
    $notice.Add('## ' + $item.Package + ' ' + $item.Version)
    $notice.Add('')
    $notice.Add('Authors: ' + $item.Authors + '. ' + $item.Copyright)
    $notice.Add('License: ' + $item.License + '. ' + $item.LicenseUrl)
    $notice.Add('Source: ' + $item.Repository)
    $notice.Add('Bundled metadata and terms: ' + $item.FilesDirectory)
    $notice.Add('')
}
$notice | Set-Content -LiteralPath (Join-Path $PackageDirectory 'THIRD-PARTY-NOTICES.md') -Encoding UTF8
$terms.ToString() | Set-Content -LiteralPath (Join-Path $PackageDirectory 'INSTALLATION-TERMS.txt') -Encoding UTF8
Write-Output ('Collected license metadata for ' + $inventory.Count + ' packages.')
