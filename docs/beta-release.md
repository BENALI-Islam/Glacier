# GitHub beta release preparation

Version: `1.0.0-beta.2`. Tag: `v1.0.0-beta.2`. Clean source branch: `release/1.0.0-beta.2`. Platform: Windows 11 22H2+ x64.

## Local preparation

The release branch contains a complete native-source snapshot based on the initial GitHub commit. It avoids the development branch's oversized design archive without rewriting old commits or deleting files. The development branch, browser sandbox, archives, and diagnostics remain local.

The release branch and annotated tag are prepared locally. No push or GitHub publication is performed during this task. An audit under `artifacts/repository-cleanup/` records preservation hashes and release-history sizes.

Build from the clean tagged source using:

```powershell
.\installer\build-release.ps1 -Platform x64
```

The script uses the version pinned in `Directory.Build.props`, locked NuGet restore, Release build/core tests, runtime-inclusive publishing, Inno Setup, ZIP creation, component licenses, and package/checksum validation. Every run gets a new directory and a `build.json` recording its paths.

The four release assets are:

- `Glacier-Setup-1.0.0-beta.2-x64.exe`
- `Glacier-1.0.0-beta.2-x64.zip`
- `SHA256SUMS.txt`
- `release.json`

Do not upload the raw publish directories, test fixtures, debug files, local reference assets, or SDK caches. Source is provided by GitHub from the clean tag.

## Publishing when authorized

The existing GitHub default branch is named `fevelope`. Before publishing, confirm that it has not advanced since the release branch's initial base. The following command updates it by fast-forward to the clean snapshot, adds the clean release branch, and sends only the beta tag:

```powershell
git push origin release/1.0.0-beta.2:fevelope release/1.0.0-beta.2:release/1.0.0-beta.2 refs/tags/v1.0.0-beta.2
```

This command is documentation only and has not been run. Do not force-push. Do not use `--all` or `--mirror`: the preserved development branch still contains the 445 MB reference blob.

Observe the **Windows build and tests** workflow. Then run **Prepare beta draft** from GitHub Actions with tag `v1.0.0-beta.2`. It builds the tagged source, runs core tests, verifies packages, uploads artifacts, and creates a **draft prerelease** with [the beta notes](releases/1.0.0-beta.2.md). It does not publish automatically.

Alternatively, create a draft release in GitHub Releases, select the existing tag, mark it as a prerelease, paste the beta notes, and upload the four locally verified assets from one build directory. Keep the checksums paired with that exact build.

Review the draft, its CI result, assets, and the pending checks below before choosing **Publish release**. Future development should start from the clean release history.

## Verification limits

Local Release/core, compact Light/Dark, and Storage theme regressions passed. Package validation checks version metadata, required WinUI/font/runtime files, licenses, every ZIP entry, and SHA-256 hashes. The final standalone app is smoke-tested from a new extraction of the actual release ZIP.

These checks do not install Glacier, modify shell registration, mount hardware, or prove a GitHub Actions pass. Run the [owner checklist](version-1-test-plan.md) for installer launch/uninstall, physical drive arrival/removal, Windows folder entry points, Win+E, watchdog recovery, clipboard/drag/drop on the target account, and accessibility/display coverage.

The beta remains unsigned. Native ARM64 is outside this release's verified scope.
