#Requires -RunAsAdministrator
<#
.SYNOPSIS
    ParallelCopy manual test runbook - local machine + storage server.

.DESCRIPTION
    Creates a 50 GB random file, copies it with ParallelCopy.exe, verifies integrity.
    Run each section interactively (select + F8 in VS Code / ISE).
    Compatible with PowerShell 5.1 on Windows Server 2012 R2.

.NOTES
    Prerequisites:
      - dotnet build -c Release (produces ParallelCopy\bin\Release\net48\ParallelCopy.exe)
      - Admin shell (for SetFileValidData pre-allocation)
      - ~110 GB free on C:\temp\ (50 GB source + 50 GB dest + headroom)
      - Copy ParallelCopy.exe to C:\temp\ before running
#>

# ============================================================================
# CONFIG - edit paths per environment
# ============================================================================

# --- Local machine (same drive, different filename) ---
$Exe        = "C:\temp\ParallelCopy.exe"
$SourceFile = "C:\temp\testfile-50gb.bin"
$DestFile   = "C:\temp\testfile-50gb-copy.bin"
$LogFile    = "C:\temp\parallelcopy-test.log"
$CheckpointFile = "$DestFile.parallelcopy.checkpoint"
$SizeGB     = 50

# --- Storage server - uncomment and adjust the paths for your volumes ---
# $Exe        = "C:\temp\ParallelCopy.exe"
# $SourceFile = "E:\bench\testfile-50gb.bin"   # e.g. iSCSI LUN
# $DestFile   = "F:\bench\testfile-50gb.bin"   # e.g. VMDK on an NFS datastore
# $LogFile    = "C:\temp\parallelcopy-test.log"
# $CheckpointFile = "$DestFile.parallelcopy.checkpoint"
# $SizeGB     = 50

# ============================================================================
# STEP 0: Build + deploy exe to C:\temp\ (run from repo root on dev machine)
# ============================================================================

Write-Host "=== STEP 0: Build + deploy exe to C:\temp\ ===" -ForegroundColor Cyan
dotnet clean "$PSScriptRoot\ParallelCopy.sln" -c Release -v q
dotnet build "$PSScriptRoot\ParallelCopy.sln" -c Release
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
if (-not (Test-Path "C:\temp")) { New-Item -ItemType Directory -Path "C:\temp" -Force | Out-Null }
Copy-Item "$PSScriptRoot\ParallelCopy\bin\Release\net48\ParallelCopy.exe" $Exe -Force
Write-Host "Deployed: $Exe" -ForegroundColor Green

# ============================================================================
# STEP 2: Generate 50 GB random file
# ============================================================================

Write-Host "`n=== STEP 2: Generating $SizeGB GB random file ===" -ForegroundColor Cyan
Write-Host "This will take several minutes..."

$bufferSize = 64MB
$totalBytes = [long]$SizeGB * 1GB
$rng        = New-Object System.Security.Cryptography.RNGCryptoServiceProvider
$buffer     = New-Object byte[] $bufferSize
$sw         = [System.Diagnostics.Stopwatch]::StartNew()

try {
    $fs = New-Object System.IO.FileStream($SourceFile, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None, $bufferSize)
    $written = 0L

    while ($written -lt $totalBytes) {
        $remaining = $totalBytes - $written
        if ($remaining -lt $bufferSize) {
            # Last partial chunk: fill only what we need
            $partialBuf = New-Object byte[] $remaining
            $rng.GetBytes($partialBuf)
            $fs.Write($partialBuf, 0, $remaining)
            $written += $remaining
        } else {
            $rng.GetBytes($buffer)
            $fs.Write($buffer, 0, $bufferSize)
            $written += $bufferSize
        }

        $pct = [Math]::Round(($written / $totalBytes) * 100, 1)
        $mbps = [Math]::Round(($written / 1MB) / $sw.Elapsed.TotalSeconds, 0)
        $line = "`r  {0}% ({1:N1} GB) @ {2} MB/s   " -f $pct, ($written / 1GB), $mbps
        Write-Host $line -NoNewline
    }
    Write-Host ""
} finally {
    if ($fs) { $fs.Dispose() }
    $rng.Dispose()
}

$sw.Stop()
$fileSizeGB = [Math]::Round((Get-Item $SourceFile).Length / 1GB, 2)
Write-Host "Created: $SourceFile ($fileSizeGB GB) in $([Math]::Round($sw.Elapsed.TotalSeconds,1))s" -ForegroundColor Green

# ============================================================================
# STEP 3: Compute source SHA256 (baseline)
# ============================================================================

Write-Host "`n=== STEP 3: Computing source SHA256 ===" -ForegroundColor Cyan
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$sourceHash = (Get-FileHash -Path $SourceFile -Algorithm SHA256).Hash
$sw.Stop()
$hashMbps = [Math]::Round(($totalBytes / 1MB) / $sw.Elapsed.TotalSeconds, 0)
Write-Host "SHA256:     $sourceHash" -ForegroundColor Green
Write-Host "Hash speed: $hashMbps MB/s ($([Math]::Round($sw.Elapsed.TotalSeconds,1))s)"

# ============================================================================
# STEP 4: Dry run (validate chunk plan)
# ============================================================================

Write-Host "`n=== STEP 4: Dry run ===" -ForegroundColor Cyan
& $Exe --source $SourceFile --dest $DestFile --dry-run  --verbose
Write-Host "Exit code: $LASTEXITCODE"

# ============================================================================
# STEP 5: Copy - 8 threads (default)
# ============================================================================

Write-Host "`n=== STEP 5: Copy with 8 threads ===" -ForegroundColor Cyan
$sw = [System.Diagnostics.Stopwatch]::StartNew()
& $Exe --source $SourceFile --dest $DestFile --force --log $LogFile --verify --verbose
$exitCode = $LASTEXITCODE
$sw.Stop()

$copyMbps = [Math]::Round(($totalBytes / 1MB) / $sw.Elapsed.TotalSeconds, 0)
$color = if ($exitCode -eq 0) { 'Green' } else { 'Red' }
Write-Host "`nExit code:  $exitCode"
Write-Host "Total time: $([Math]::Round($sw.Elapsed.TotalSeconds,1))s (copy + verify)"
Write-Host "Throughput: $copyMbps MB/s" -ForegroundColor $color

# ============================================================================
# STEP 6: Independent hash verification
# ============================================================================

Write-Host "`n=== STEP 6: Independent SHA256 verification ===" -ForegroundColor Cyan
$destHash = (Get-FileHash -Path $DestFile -Algorithm SHA256).Hash
Write-Host "Source: $sourceHash"
Write-Host "Dest:   $destHash"
if ($sourceHash -eq $destHash) {
    Write-Host "MATCH - file integrity verified" -ForegroundColor Green
} else {
    Write-Host "MISMATCH - DATA CORRUPTION DETECTED" -ForegroundColor Red
}

# ============================================================================
# STEP 7: Thread sweep (optional - compare 1/2/4/8/16 threads)
# ============================================================================

Write-Host "`n=== STEP 7: Thread sweep ===" -ForegroundColor Cyan
$results = @()

foreach ($t in @(1, 2, 4, 8, 16)) {
    Write-Host "`n--- $t thread(s) ---"
    if (Test-Path $DestFile) { Remove-Item $DestFile -Force }
    if (Test-Path $CheckpointFile) { Remove-Item $CheckpointFile -Force }

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    & $Exe --source $SourceFile --dest $DestFile --force --threads $t --quiet
    $exitCode = $LASTEXITCODE
    $sw.Stop()

    $mbps = [Math]::Round(($totalBytes / 1MB) / $sw.Elapsed.TotalSeconds, 0)
    $results += [PSCustomObject]@{
        Threads    = $t
        Seconds    = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
        MBps       = $mbps
        Speedup    = ""
        ExitCode   = $exitCode
    }
    Write-Host ("  {0}s @ {1} MB/s (exit {2})" -f $sw.Elapsed.TotalSeconds.ToString('F1'), $mbps, $exitCode)
}

# Calculate speedup relative to 1-thread
$baseline = ($results | Where-Object { $_.Threads -eq 1 }).Seconds
foreach ($r in $results) {
    $r.Speedup = "$([Math]::Round($baseline / $r.Seconds, 1))x"
}

Write-Host "`n=== Thread Sweep Results ===" -ForegroundColor Cyan
$results | Format-Table -AutoSize

# ============================================================================
# STEP 8: Resume test (interrupt + resume)
# ============================================================================

Write-Host "`n=== STEP 8: Resume test ===" -ForegroundColor Cyan
if (Test-Path $DestFile) { Remove-Item $DestFile -Force }
if (Test-Path $CheckpointFile) { Remove-Item $CheckpointFile -Force }

Write-Host "Starting copy (will kill after 10 seconds)..."
$proc = Start-Process -FilePath $Exe -ArgumentList "--source",$SourceFile,"--dest",$DestFile,"--force","--quiet" -PassThru -NoNewWindow
Start-Sleep -Seconds 10
if (-not $proc.HasExited) {
    $proc.Kill()
    $proc.WaitForExit()
    Write-Host "Process killed (PID $($proc.Id))."
} else {
    Write-Host "WARNING: Copy finished before kill - increase sleep or file size."
}
Write-Host "Checkpoint file exists: $(Test-Path $CheckpointFile)"

# Confirm orphaned process is gone
$orphan = Get-Process -Name "ParallelCopy" -ErrorAction SilentlyContinue
if ($orphan) {
    Write-Host "WARNING: Orphaned ParallelCopy.exe still running! Killing..."
    $orphan | Stop-Process -Force
    Start-Sleep -Seconds 1
}

Write-Host "Resuming copy..."
$sw = [System.Diagnostics.Stopwatch]::StartNew()
& $Exe --source $SourceFile --dest $DestFile --force --verify
$exitCode = $LASTEXITCODE
$sw.Stop()
$color = if ($exitCode -eq 0) { 'Green' } else { 'Red' }
Write-Host "Resume exit code: $exitCode, time: $([Math]::Round($sw.Elapsed.TotalSeconds,1))s" -ForegroundColor $color

# ============================================================================
# STEP 9: Verify-only mode
# ============================================================================

Write-Host "`n=== STEP 9: Verify-only ===" -ForegroundColor Cyan
& $Exe --source $SourceFile --dest $DestFile --verify-only --verbose
Write-Host "Exit code: $LASTEXITCODE"

# ============================================================================
# STEP 10: Cleanup
# ============================================================================

Write-Host "`n=== STEP 10: Cleanup ===" -ForegroundColor Yellow
Write-Host "To remove test files, run:"
Write-Host "  Remove-Item -Force '$SourceFile', '$DestFile', '$LogFile'"

# ============================================================================
# RESULTS SUMMARY
# ============================================================================

Write-Host "`n============================================" -ForegroundColor Cyan
Write-Host "  Test Runbook Complete" -ForegroundColor Cyan
Write-Host "  Source hash:  $sourceHash"
Write-Host "  Dest file:    $DestFile"
Write-Host "  Log file:     $LogFile"
Write-Host "============================================`n" -ForegroundColor Cyan
