# Antivirus and EDR false positives

Antivirus or EDR heuristics may flag ParallelCopy. Two things can contribute:

- A packed single-exe build. The `Release` configuration uses Costura to embed the DLLs in the exe.
- The APIs the tool calls. It adjusts its own token to enable `SeManageVolumePrivilege` and pre-allocates files with `SetFileValidData`.

Do not treat a detection as false until you have checked where your copy came from.

## Use the unpacked build

The release zip holds the unpacked build: the exe with its DLLs beside it, built with `-c ReleaseDeploy`. To build it yourself:

```powershell
dotnet build ParallelCopy.sln -c ReleaseDeploy
```

The unpacked build calls the same APIs, so it can still be flagged.

## Verify the download

Download `ParallelCopy-<version>.zip` and `SHA256SUMS` from the [releases page](https://github.com/tkronawitter/ParallelCopy/releases). Compare the hash of the zip with the line in `SHA256SUMS`:

```powershell
Get-FileHash .\ParallelCopy-<version>.zip -Algorithm SHA256
```

With the GitHub CLI you can also confirm that the zip was built by this repository's workflow:

```powershell
gh attestation verify .\ParallelCopy-<version>.zip --repo tkronawitter/ParallelCopy
```

The releases are not code signed yet.

## If it is still flagged

1. Ask your security team before you add an exclusion or restore a quarantined file.
2. Report the false positive to your antivirus vendor. Include the version, the SHA256 hash of the flagged file and the detection name.
