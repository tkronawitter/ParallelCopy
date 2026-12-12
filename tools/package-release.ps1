<#
.SYNOPSIS
Packs the ReleaseDeploy build into the release zip and checks it.

.DESCRIPTION
Takes the unpacked ReleaseDeploy build output (exe, .config and the six DLLs it loads), adds
LICENSE and THIRD-PARTY-NOTICES.txt from the repo root and writes ParallelCopy-<Label>.zip with
all files at the top level. The pdb stays out. -Version is the version the exe carries; -Label
names the zip and defaults to -Version. A release candidate has the final release's version
numbers, so its zip is labelled with the tag (1.2.0-rc.1) while the exe says 1.2.0.

Fails when:
- the build output holds anything other than the expected files plus the pdb (a stale publish/
  folder, satellite folders, a new dependency that THIRD-PARTY-NOTICES.txt does not cover yet);
- ParallelCopy.exe.config does not ask for .NET Framework 4.8 (without it, the exe could start on
  an older 4.x runtime and fail at run time instead of asking for 4.8);
- the exe's product version is not -Version or -Version+<commit>;
- the finished zip does not hold exactly the expected files.

Exit codes: 0 the zip is written and checked, 1 a check failed.

.EXAMPLE
pwsh -File tools/package-release.ps1 -Version 1.2.0 -Output dist
pwsh -File tools/package-release.ps1 -Version 1.2.0 -Label 1.2.0-rc.1 -Output dist
#>
param(
    [Parameter(Mandatory)] [string] $Version,
    [Parameter(Mandatory)] [string] $Output,
    [string] $Label,
    [string] $BuildDir
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $Label) { $Label = $Version }
if ($Label -notmatch '^[0-9A-Za-z.+-]+$') { Write-Output "::error::-Label '$Label' has characters a file name should not carry"; exit 1 }
if (-not $BuildDir) { $BuildDir = Join-Path $root 'ParallelCopy/bin/ReleaseDeploy/net48' }

# The shipped files. A change here needs THIRD-PARTY-NOTICES.txt and the release notes checked too.
$buildFiles = @(
    'Newtonsoft.Json.dll'
    'ParallelCopy.exe'
    'ParallelCopy.exe.config'
    'System.Buffers.dll'
    'System.CommandLine.dll'
    'System.Memory.dll'
    'System.Numerics.Vectors.dll'
    'System.Runtime.CompilerServices.Unsafe.dll'
)
$repoFiles = @('LICENSE', 'THIRD-PARTY-NOTICES.txt')
$ignored = @('ParallelCopy.pdb')

function Fail([string] $message) {
    Write-Output "::error::$message"
    exit 1
}

function Compare-List([string] $what, [string[]] $expected, [string[]] $actual) {
    if (-not $actual) {
        $expected | ForEach-Object { Write-Output "  missing: $_" }
        Fail "$what is empty"
    }
    $diff = Compare-Object ($expected | Sort-Object) ($actual | Sort-Object)
    if ($diff) {
        $diff | ForEach-Object { Write-Output ("  {0} {1}" -f ($(if ($_.SideIndicator -eq '<=') { 'missing:' } else { 'unexpected:' })), $_.InputObject) }
        Fail "$what differs from the expected file list"
    }
}

if (-not (Test-Path -LiteralPath $BuildDir -PathType Container)) { Fail "build output not found: $BuildDir" }

# Build output: exactly the expected files plus the pdb, no folders
$entries = @(Get-ChildItem -LiteralPath $BuildDir -Force | ForEach-Object {
    if ($_.PSIsContainer) { "$($_.Name)/" } else { $_.Name }
} | Where-Object { $ignored -notcontains $_ })
Compare-List "build output $BuildDir" $buildFiles $entries

# .config: supportedRuntime must name .NET Framework 4.8
[xml] $config = Get-Content -LiteralPath (Join-Path $BuildDir 'ParallelCopy.exe.config') -Raw
$runtime = @($config.SelectNodes('/configuration/startup/supportedRuntime'))
if ($runtime.Count -ne 1 -or $runtime[0].GetAttribute('version') -ne 'v4.0' -or $runtime[0].GetAttribute('sku') -ne '.NETFramework,Version=v4.8') {
    Fail 'ParallelCopy.exe.config does not hold exactly one supportedRuntime v4.0 with sku .NETFramework,Version=v4.8'
}

# Exe version: ProductVersion is <Version> or <Version>+<commit>
$productVersion = (Get-Item -LiteralPath (Join-Path $BuildDir 'ParallelCopy.exe')).VersionInfo.ProductVersion
if ($productVersion -ne $Version -and -not $productVersion.StartsWith("$Version+")) {
    Fail "ParallelCopy.exe product version $productVersion does not match $Version"
}

foreach ($f in $repoFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $root $f) -PathType Leaf)) { Fail "$f not found in the repo root" }
}

# Stage and zip
New-Item -ItemType Directory -Force -Path $Output | Out-Null
$zip = Join-Path (Resolve-Path -LiteralPath $Output) "ParallelCopy-$Label.zip"
$stage = Join-Path ([IO.Path]::GetTempPath()) ("parallelcopy-stage-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage | Out-Null
try {
    foreach ($f in $buildFiles) { Copy-Item -LiteralPath (Join-Path $BuildDir $f) -Destination $stage }
    foreach ($f in $repoFiles) { Copy-Item -LiteralPath (Join-Path $root $f) -Destination $stage }
    if (Test-Path -LiteralPath $zip) { Remove-Item -LiteralPath $zip }
    Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
}
finally {
    Remove-Item -LiteralPath $stage -Recurse -Force
}

# Check the written zip itself
$archive = [IO.Compression.ZipFile]::OpenRead($zip)
try { $zipEntries = @($archive.Entries | ForEach-Object { $_.FullName }) }
finally { $archive.Dispose() }
Compare-List "zip $zip" ($buildFiles + $repoFiles) $zipEntries

Write-Output "$zip ($($zipEntries.Count) files, exe product version $productVersion)"
$zipEntries | Sort-Object | ForEach-Object { Write-Output "  $_" }
exit 0
