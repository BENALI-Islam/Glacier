param(
    [Parameter(Mandatory)][string]$PackageRoot,
    [Parameter(Mandatory)][string]$OutputFile
)
$ErrorActionPreference = 'Stop'
$PackageRoot = (Resolve-Path -LiteralPath $PackageRoot).Path.TrimEnd([char[]]'\/')
if (Test-Path -LiteralPath $OutputFile) { throw 'ZIP output already exists; choose a new path to preserve it.' }
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::Open($OutputFile, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    $files = @(Get-ChildItem -LiteralPath $PackageRoot -File -Recurse | Sort-Object FullName)
    foreach ($file in $files) {
        # Explicit forward slashes also work on Windows PowerShell/.NET Framework.
        $relativePath = $file.FullName.Substring($PackageRoot.Length + 1).Replace('\','/')
        [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
            $archive, $file.FullName, $relativePath, [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
}
finally { $archive.Dispose() }
Write-Output ('Created ZIP with ' + $files.Count + ' files: ' + $OutputFile)
