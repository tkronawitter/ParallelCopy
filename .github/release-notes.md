ParallelCopy @TAG@, built by the release workflow from this tag.

ParallelCopy copies one very large file at high throughput by splitting it into parallel
byte-range streams. See the [README](https://github.com/tkronawitter/ParallelCopy#readme).

## Files

| File | What it is |
| --- | --- |
| `ParallelCopy-@VERSION@.zip` | The program: `ParallelCopy.exe`, `ParallelCopy.exe.config`, the six libraries it loads, `LICENSE` and `THIRD-PARTY-NOTICES.txt`. Needs Windows with .NET Framework 4.8 |
| `SHA256SUMS` | SHA-256 of the zip |

Extract the zip into one folder and keep all files together: the exe needs the `.config` and
the libraries next to it. A release candidate (a tag ending in `-rc.N`) is built with the final
release's version number, so its `ParallelCopy --version` shows the version without the suffix.

## Not signed

The files in this release are **not code-signed**. Windows SmartScreen may warn when the zip comes
from the internet, and Smart App Control, where it is switched on, may block the exe.

Why the files are unsigned and how they will be signed:
[Code signing policy](https://github.com/tkronawitter/ParallelCopy#code-signing-policy).

Check the download against `SHA256SUMS` before use (prints `True` when the hashes match):

```powershell
(Get-FileHash ParallelCopy-@VERSION@.zip -Algorithm SHA256).Hash -eq ((Get-Content SHA256SUMS) -split ' ')[0]
```

With the GitHub CLI, check that the zip was built by this repository's release workflow from this
tag on a GitHub-hosted runner (first command), that this release is published and immutable
(second) and that the zip is the file this release holds (third):

```sh
gh attestation verify ParallelCopy-@VERSION@.zip -R tkronawitter/ParallelCopy \
  --signer-workflow tkronawitter/ParallelCopy/.github/workflows/release.yml \
  --source-ref refs/tags/@TAG@ --deny-self-hosted-runners
gh release verify @TAG@ -R tkronawitter/ParallelCopy
gh release verify-asset @TAG@ ParallelCopy-@VERSION@.zip -R tkronawitter/ParallelCopy
```
