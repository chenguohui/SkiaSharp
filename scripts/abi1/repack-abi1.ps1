[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string] $PackagePath,

    [Parameter(Mandatory)]
    [string] $AssetPath,

    [Parameter(Mandatory)]
    [string] $OutputPath,

    [Parameter(Mandatory)]
    [string] $AssetEntry,

    [switch] $RemoveSignature
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$outputDir = Split-Path -Parent $OutputPath
if (-not [string]::IsNullOrEmpty($outputDir)) {
    New-Item -ItemType Directory -Force -Path $outputDir | Out-Null
}

Copy-Item -LiteralPath $PackagePath -Destination $OutputPath -Force

$zip = [System.IO.Compression.ZipFile]::Open(
    $OutputPath,
    [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $existing = $zip.GetEntry($AssetEntry)
    if ($null -ne $existing) {
        $existing.Delete()
    }

    [System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
        $zip,
        $AssetPath,
        $AssetEntry,
        [System.IO.Compression.CompressionLevel]::Optimal) | Out-Null

    if ($RemoveSignature) {
        $signature = $zip.GetEntry('.signature.p7s')
        if ($null -ne $signature) {
            $signature.Delete()
        }
    }
}
finally {
    $zip.Dispose()
}

$packageHash = (Get-FileHash -LiteralPath $OutputPath -Algorithm SHA256).Hash.ToLowerInvariant()
$assetHash = (Get-FileHash -LiteralPath $AssetPath -Algorithm SHA256).Hash.ToLowerInvariant()
$packageSize = (Get-Item -LiteralPath $OutputPath).Length

Write-Output "REPACKED_PACKAGE=$OutputPath"
Write-Output "PACKAGE_SHA256=$packageHash"
Write-Output "PACKAGE_SIZE=$packageSize"
Write-Output "ASSET_SHA256=$assetHash"

if (-not [string]::IsNullOrEmpty($env:GITHUB_STEP_SUMMARY)) {
    @(
        "| Package | Size | SHA256 |"
        "|---|---|---|"
        "| ``$(Split-Path -Leaf $OutputPath)`` | $packageSize | ``$packageHash`` |"
        ""
    ) | Out-File -FilePath $env:GITHUB_STEP_SUMMARY -Append -Encoding utf8
}
