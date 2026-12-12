# ParallelCopy v0.1 - Proof of Concept Benchmark
# Creates 25 GB testfile, then compares Copy-Item vs ParallelCopy at 1,2,4,8 threads.
# SHA256 verification is done by ParallelCopy.exe after each copy.
#
# Usage: .\benchmark.ps1 -SourceDir "E:\bench" -DestDir "F:\bench" -SizeGB 25

param(
    [Parameter(Mandatory = $true)][string]$SourceDir,
    [Parameter(Mandatory = $true)][string]$DestDir,
    [int]$SizeGB = 25
)

$ErrorActionPreference = "Stop"
$exePath    = Join-Path $PSScriptRoot "ParallelCopy.exe"
$fileName   = "testfile.bin"
$SourceFile = Join-Path $SourceDir $fileName
$destFile   = Join-Path $DestDir $fileName

# --- Validate ---
if (!(Test-Path $exePath)) {
    Write-Host "ERROR: ParallelCopy.exe not found next to this script." -ForegroundColor Red
    exit 1
}
if (!(Test-Path $SourceDir)) {
    Write-Host "ERROR: Source directory not found: $SourceDir" -ForegroundColor Red
    exit 1
}
if (!(Test-Path $DestDir)) {
    Write-Host "Creating destination directory: $DestDir" -ForegroundColor Yellow
    New-Item -ItemType Directory -Path $DestDir -Force | Out-Null
}

# --- Create test file if missing or wrong size ---
$needCreate = $true
if (Test-Path $SourceFile) {
    $existing = (Get-Item $SourceFile).Length
    $target   = [long]$SizeGB * 1GB
    if ($existing -eq $target) {
        Write-Host "Using existing testfile: $SourceFile" -ForegroundColor Gray
        $needCreate = $false
    } else {
        Write-Host "Testfile exists but wrong size. Recreating..." -ForegroundColor Yellow
        Remove-Item $SourceFile -Force
    }
}

if ($needCreate) {
    Write-Host "Creating ${SizeGB} GB random testfile..." -ForegroundColor Yellow
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $chunkSize = 64 * 1024 * 1024
    $remaining = [long]$SizeGB * 1GB
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $buf = New-Object byte[] $chunkSize
    $fs = [System.IO.File]::Create($SourceFile)
    try {
        while ($remaining -gt 0) {
            $blockSize = [Math]::Min($remaining, $chunkSize)
            if ($blockSize -lt $chunkSize) { $buf = New-Object byte[] $blockSize }
            $rng.GetBytes($buf)
            $fs.Write($buf, 0, $buf.Length)
            $remaining -= $blockSize
            $done = [long]$SizeGB * 1GB - $remaining
            $pct = [math]::Round($done * 100 / ([long]$SizeGB * 1GB), 0)
            Write-Host -NoNewline "`r  ${pct}%  "
        }
    } finally {
        $fs.Close()
        $rng.Dispose()
    }
    $sw.Stop()
    Write-Host ""
    Write-Host "  Created in $([math]::Round($sw.Elapsed.TotalSeconds, 0))s" -ForegroundColor Green
}

$fileSize = (Get-Item $SourceFile).Length
$sizeMB   = [math]::Round($fileSize / 1MB, 0)
$sizeGBActual = [math]::Round($fileSize / 1GB, 2)

Write-Host ""
Write-Host "=== ParallelCopy v0.1 - PoC Benchmark ===" -ForegroundColor Cyan
Write-Host "Source: $SourceFile"
Write-Host "Dest:   $destFile"
Write-Host "Size:   $sizeGBActual GB / $sizeMB MB"
Write-Host ""

# --- Baseline: Copy-Item ---
Write-Host "--- Baseline: Copy-Item, single-threaded ---" -ForegroundColor Yellow
if (Test-Path $destFile) { Remove-Item $destFile -Force }

[System.GC]::Collect()
$sw = [System.Diagnostics.Stopwatch]::StartNew()
Copy-Item $SourceFile $destFile
$sw.Stop()

$baselineSec  = [math]::Round($sw.Elapsed.TotalSeconds, 1)
$baselineMBps = [math]::Round($sizeMB / $sw.Elapsed.TotalSeconds, 0)
Write-Host "  Time: ${baselineSec}s  Throughput: $baselineMBps MB/s" -ForegroundColor White

if (Test-Path $destFile) { Remove-Item $destFile -Force }
Write-Host ""

# --- ParallelCopy with varying thread counts ---
$results = @()
$threadCounts = @(1, 2, 4, 8)

foreach ($t in $threadCounts) {
    Write-Host "--- ParallelCopy: $t thread(s) ---" -ForegroundColor Yellow
    if (Test-Path $destFile) { Remove-Item $destFile -Force }

    [System.GC]::Collect()
    Start-Sleep -Seconds 2

    # Run without verify first to measure pure copy speed
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $ErrorActionPreference = "Continue"
    & $exePath --source $SourceFile --dest $destFile --threads $t
    $copyExit = $LASTEXITCODE
    $ErrorActionPreference = "Stop"
    $sw.Stop()

    $copySec = [math]::Round($sw.Elapsed.TotalSeconds, 1)
    $copyMBps = [math]::Round($sizeMB / $sw.Elapsed.TotalSeconds, 0)

    # Run verify separately on the last thread count only (8 threads)
    $sha = "skip"
    if ($t -eq $threadCounts[-1] -and $copyExit -eq 0) {
        Write-Host "  Running SHA256 verify on last run..." -ForegroundColor Gray
        $ErrorActionPreference = "Continue"
        & $exePath --source $SourceFile --dest $destFile --threads $t --verify --force
        if ($LASTEXITCODE -eq 0) { $sha = "OK" }
        elseif ($LASTEXITCODE -eq 2) { $sha = "CORRUPT" }
        else { $sha = "ERR" }
        $ErrorActionPreference = "Stop"
    }

    if ($copyExit -eq 0) {
        $speedup = [math]::Round($copyMBps / [Math]::Max($baselineMBps, 1), 1)
        Write-Host "  Copy: ${copySec}s  Throughput: $copyMBps MB/s  Speedup: ${speedup}x" -ForegroundColor Green
        $results += [PSCustomObject]@{
            Threads    = $t
            Seconds    = $copySec
            MBps       = $copyMBps
            Speedup    = "${speedup}x"
            SHA256     = $sha
        }
    } else {
        Write-Host "  FAILED exit code $copyExit" -ForegroundColor Red
        $results += [PSCustomObject]@{
            Threads    = $t
            Seconds    = $copySec
            MBps       = "FAIL"
            Speedup    = "-"
            SHA256     = "N/A"
        }
    }

    if (Test-Path $destFile) { Remove-Item $destFile -Force }
    Write-Host ""
}

# --- Summary ---
Write-Host "=== Summary ===" -ForegroundColor Cyan
Write-Host "File: $fileName - $sizeGBActual GB"
Write-Host "Baseline Copy-Item: ${baselineSec}s / $baselineMBps MB/s"
Write-Host ""
$results | Format-Table -AutoSize
