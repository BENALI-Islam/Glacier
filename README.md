<p align="center"><img src="docs/assets/glacier-icon.svg" width="128" alt="Glacier icon"></p>

<h1 align="center">Glacier</h1>

Glacier is a native file manager for Windows 11 with a Finder-inspired glass interface and real Windows file operations.

**Second beta: 1.0.0-beta.2 · Windows 11 22H2+ · x64 · MIT licensed.**

## Try the beta

Download the installer or standalone ZIP from [GitHub Releases](https://github.com/BENALI-Islam/Glacier/releases). Release packages are prepared locally until the beta is published.

The installer runs per user without administrator privileges. **Make Glacier my default file manager** is unchecked by default. The ZIP needs no installation: extract the entire archive, run `Glacier/Glacier.App.exe`, and keep its files together.

The beta is unsigned. Windows may display a publisher or SmartScreen prompt. Compare the download's SHA-256 hash with `SHA256SUMS.txt`.

See [release notes and known limits](docs/releases/1.0.0-beta.2.md) and [the beta test checklist](docs/version-1-test-plan.md).

## Features

- Light, Dark, and System themes, adjustable glass opacity, and motion preferences.
- Tabs, individual back/forward histories, editable addresses, breadcrumbs, tags, and live folder refresh.
- Instant search as you type from a background file-name index (wildcards `*` `?`, `folder\name` paths, and `content:text` to search inside files). It searches only where you are: the current folder, or the current drive.
- Icons, List, Columns, and Gallery layouts, with adaptive compact previews and centered search/labels.
- Copy, move, rename, duplicate, new folder, Recycle Bin deletion with undo (items are restored from the bin), and undo for other supported operations.
- Sort by name (natural order), date, size or kind from the column headers or the Sort by menu; folders always list first and the choice is remembered.
- Windows file clipboard and drag/drop, cancellable transfers, progress, and measured transfer speed.
- Text/image Quick Look, Get Info, folder sizes, and persistent Storage Stats with drill-down, pause/resume and Move-to-Recycle-Bin removal of large folders, and instant Everything-style file search from a background name index.
- Connected-drive discovery above Storage Stats, keeping C: and D: first.
- Single-instance folder forwarding and optional reversible per-user shell registration with an Explorer fallback launcher.

Fast indexing reads each NTFS drive's file table directly (a one-time Windows administrator prompt; the app itself never runs elevated) and falls back to a folder scan if declined.

True Miller columns, richer media/PDF thumbnails (currently off by default), native shell context menus, and a dedicated Trash view remain planned. Storage reports logical file bytes and skipped entries; capacity/free space come from Windows. Hardware, shell integration, accessibility, and ARM64 still need broader testing.

## Build from source

Install the .NET SDK pinned in [global.json](global.json), or run `python tools/bootstrap.py` for a workspace-local SDK. On Windows:

```powershell
.\tools\build.ps1 -Configuration Release -LockedMode
```

To build verified beta packages, install Inno Setup 6 or newer or provide an existing compiler:

```powershell
.\installer\build-release.ps1 -Platform x64
```

Each packaging run creates fresh installer/ZIP assets under `artifacts/releases/1.0.0-beta.2/x64/`. See [packaging](installer/README.md) and [GitHub release preparation](docs/beta-release.md).

UI tests need an unlocked interactive desktop and explicit opt-in for visual automation. [Verification status](docs/status.md) distinguishes passing checks from pending owner tests.

## Contribute and report issues

Read [CONTRIBUTING.md](CONTRIBUTING.md). Report bugs through [GitHub Issues](https://github.com/BENALI-Islam/Glacier/issues) with the version, Windows build, reproduction steps, and screenshots for appearance problems.

`Glacier.Core` contains contracts/models; Shell, Indexing, Ipc, and Registration implement infrastructure; App owns WinUI presentation. See [native design notes](docs/native-web-design.md) and [the architecture specification](Finder%20for%20Windows%20Concept%20and%20Architecture%20Spec.pdf).

Original Glacier source uses the [MIT License](LICENSE). Bundled components retain [their own licenses](docs/third-party.md). Local design archives, the browser design sandbox, and generated files stay on disk but are excluded from release source; see [repository cleanup](docs/repository.md).
