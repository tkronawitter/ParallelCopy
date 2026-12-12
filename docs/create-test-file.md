# Create a 25 GB Test File with Random Data

## PowerShell (fastest, no dependencies)

```powershell
$path = "C:\temp\testfile_25gb.bin"
$size = 25GB
$bufferSize = 64MB
$buffer = [byte[]]::new($bufferSize)
$rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()

$fs = [System.IO.File]::Create($path)
$fs.SetLength($size)
$remaining = $size

while ($remaining -gt 0) {
    $chunk = [Math]::Min($remaining, $bufferSize)
    $rng.GetBytes($buffer, 0, $chunk)
    $fs.Write($buffer, 0, $chunk)
    $remaining -= $chunk
    $pct = [Math]::Round(($size - $remaining) * 100 / $size, 1)
    Write-Host "`r  $pct%" -NoNewline
}

$fs.Close()
$rng.Dispose()
Write-Host "`nDone: $path"
```

Writes at roughly disk speed (~500 MB/s on SSD). Takes ~50s on NVMe, ~3 min on spinning disk.

## Verify with ParallelCopy

```powershell
# Copy and verify
.\ParallelCopy.exe --source C:\temp\testfile_25gb.bin --dest D:\temp\testfile_25gb.bin --verify

# Verify-only (after copy)
.\ParallelCopy.exe --source C:\temp\testfile_25gb.bin --dest D:\temp\testfile_25gb.bin --verify-only
```

## Cleanup

```powershell
Remove-Item C:\temp\testfile_25gb.bin, D:\temp\testfile_25gb.bin -ErrorAction SilentlyContinue
```
