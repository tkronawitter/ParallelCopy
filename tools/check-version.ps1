<#
.SYNOPSIS
Fails when the version numbers in the repo disagree.

.DESCRIPTION
Compares <Version> in ParallelCopy/ParallelCopy.csproj with the Version constant in
ParallelCopy/Program.cs (printed by --version). With -Tag (for example v1.2.0, as a release
workflow gets it), the tag's base version must match as well: the tag without its leading "v"
and without a pre-release suffix, so v1.2.0-rc.1 matches <Version> 1.2.0. A release candidate
is built from the same version numbers as the final release. An empty -Tag is an error, so a
release workflow that loses its tag does not skip the check.

Exit codes: 0 all versions match, 1 a mismatch, 2 a version could not be read or -Tag is empty.

.EXAMPLE
pwsh -File tools/check-version.ps1
pwsh -File tools/check-version.ps1 -Tag v1.2.0
pwsh -File tools/check-version.ps1 -Tag v1.2.0-rc.1
#>
param(
    [string] $Tag
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

$csprojPath = Join-Path $root 'ParallelCopy/ParallelCopy.csproj'
$programPath = Join-Path $root 'ParallelCopy/Program.cs'
$checkTag = $PSBoundParameters.ContainsKey('Tag')

try {
    if ($checkTag -and -not $Tag) {
        throw 'empty -Tag'
    }

    [xml] $csproj = Get-Content -LiteralPath $csprojPath -Raw
    $projectVersion = @($csproj.SelectNodes('/Project/PropertyGroup/Version') |
        ForEach-Object { $_.InnerText.Trim() } | Where-Object { $_ })
    if ($projectVersion.Count -ne 1) {
        throw "expected exactly one <Version> in $csprojPath, found $($projectVersion.Count)"
    }
    $projectVersion = $projectVersion[0]

    $match = @(Select-String -LiteralPath $programPath -Pattern '^\s*(private\s+)?const\s+string\s+Version\s*=\s*"([^"]+)"')
    if ($match.Count -ne 1) {
        throw "expected exactly one Version constant in $programPath, found $($match.Count)"
    }
    $programVersion = $match[0].Matches[0].Groups[2].Value
}
catch {
    Write-Output "::error::$($_.Exception.Message)"
    exit 2
}

Write-Output "csproj $projectVersion, Program.cs $programVersion$(if ($checkTag) { ", tag $Tag" })"

$failed = $false
if ($programVersion -ne $projectVersion) {
    Write-Output "::error::Program.cs Version $programVersion does not match csproj <Version> $projectVersion"
    $failed = $true
}
if ($checkTag) {
    $tagVersion = $Tag -replace '^refs/tags/', '' -replace '^v', '' -replace '-(alpha|beta|rc)\.?(0|[1-9][0-9]?)$', ''
    if ($tagVersion -ne $projectVersion) {
        Write-Output "::error::tag $Tag does not match csproj <Version> $projectVersion"
        $failed = $true
    }
}
if ($failed) { exit 1 }
exit 0
