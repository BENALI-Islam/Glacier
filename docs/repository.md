# Repository and local files

The GitHub source distribution contains the native Windows application, its tests, build scripts, documentation, and the bundled Inter font with its license.

Local SDKs, NuGet caches, build outputs, screenshots, diagnostics, signing keys, the supplied design archives, and the independent `web` design sandbox are ignored. Cleanup removes their tracking entries only. Every existing file stays on disk, including local browser-preview changes. The architecture PDF is tracked under `docs/specs/` as a small project specification and the branding source under `docs/assets/`.

## Release history

The development branch contains a 445 MB reference archive in its history. Removing its tracking entry does not remove the old blob, and GitHub rejects blobs above 100 MiB.

Release work uses a separate branch (currently `release/1.0.0-beta.1`, which also carries beta.2; see the branch note in the pull request) based on the initial commit already on GitHub. Its next commit is a complete snapshot of the cleaned native source. The original development branch and all its commits remain intact locally. Only the clean release branch and its beta tag should be pushed when publishing is authorized. Pushing all branches would also send the oversized development history.

Release binaries belong in GitHub release assets, rather than in source commits. The packaging script writes them under ignored `artifacts/`. See [beta release preparation](beta-release.md) for the publishing procedure and verification limits.
