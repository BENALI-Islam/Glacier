# Glacier implementation and verification status

Updated November 27, 2026. The native Windows application is prepared as the unsigned x64 `1.0.0-beta.2` release. The full architecture specification remains larger than this beta's implemented scope.

## Current native behavior

The application uses the web design's warm Light and charcoal Dark glass surfaces with real filesystem services. Tabs, histories, addresses, breadcrumbs, search, tags, all four layouts, file operations, clipboard/drag/drop, transfer progress, previews, Get Info, and Storage Stats remain available.

Search and labels are centered; rounded controls and the footer have corrected spacing. Compact Columns/Gallery previews keep long filenames inside their containers and expose Quick Look. Sidebar drive discovery refreshes every three seconds, keeps C: and D: first, and lists added roots above Storage Stats without resetting navigation or selection.

The reproduced Storage theme-switch crash is fixed. Expanded Storage details survive repeated Light/Dark/System changes. See [native design and regression evidence](native-web-design.md).

## Passing local checks

| Check | Result |
| --- | --- |
| x64 Release solution | Zero warnings/errors |
| Core regression suite | 127 passing tests (see ADR 0005) |
| Compact native Light/Dark checks | 32 captured states at 390x844, including selected-file Quick Look |
| Storage theme preservation | Repeated Light/Dark/System changes with collapsed and expanded Storage retain folder details |
| XAML behavior audit | 74 handlers and 61 automation IDs retained, no duplicate IDs |
| Beta packaging | Numeric Windows versions, required runtime/XAML/font resources, dependency licenses, every ZIP entry, and SHA-256 checksums are verified |

Recent evidence remains on disk under ignored `artifacts/test-results/`, `artifacts/ui-preview-polish/`, and `artifacts/ui-storage-appearance-preservation/`. Each beta packaging run records its assets and source revision in `artifacts/releases/<version>/x64/<run>/build.json`, with isolated core results when it runs verification.

Earlier incomplete desktop/clipboard runs remain separate evidence and are not counted as passing suites. A local pass does not prove a GitHub Actions pass.

## Owner checks still pending

- Installer launch/uninstall and exact restoration of optional per-user shell registrations.
- Folder/drive entry points, Win+E behavior on the target Windows build, and watchdog/Explorer recovery.
- Physical USB arrival/removal and disconnected-drive behavior.
- Clipboard/drag/drop and installed file associations on an idle target desktop.
- Narrator, keyboard accessibility across every flow, HiDPI, multiple monitors, broader filesystem/storage accuracy, and large-folder performance.
- Native ARM64 build/runtime verification and code signing.

Under [ADR 0001](adr/0001-verification-environment.md), automated QA does not install Glacier, change the host registry, register services, or enable shell takeover. Follow [the owner beta checklist](version-1-test-plan.md).

## Scope still planned

| Area | Remaining work |
| --- | --- |
| Browsing | Per-tab selection/view state, real shell icons, streaming/diff updates, performance evidence |
| File operations | Native IFileOperation/conflict dialogs, undo of deletion/replacement, native context menus, dedicated Trash browser, virtual items and link transfers |
| Views/previews | True Miller columns, richer media/PDF thumbnails and Gallery previews, grouping/sorting |
| Storage | Actual allocated-size measurement, disk map; the NTFS file-table import is done (see ADR 0005); IndexService is a placeholder host |
| Search | Windows Search scope management, tray/hotkey/Spotlight; Tray is a placeholder host. Persistent indexed name search, wildcards and `content:` search are done |
| Distribution | Observed GitHub CI result, signed binaries, native ARM64, full Windows/display/accessibility matrix |

Storage measures logical bytes and exposes skipped/inaccessible entries. Missing/reset journals can require metadata reconciliation. A Windows Recycle Bin call is indeterminate; cancellation stops before the next item. Virtual files and symbolic-link/junction transfers are unsupported.

## Repository and release

Original Glacier source is MIT licensed. Local design archives, the independent browser sandbox, diagnostics, and generated packages remain on disk but are excluded from source tracking. The clean beta branch avoids the historical 445 MB reference blob while preserving the development history.

See [repository cleanup](repository.md), [release notes](releases/1.0.0-beta.2.md), and [GitHub draft-release preparation](beta-release.md). No push or GitHub publication has been performed.

## Known issue: real file thumbnails are switched off

Photo, video and PDF thumbnails in the file icons are implemented (`ThumbnailService`) but disabled by default. With them enabled, reading the window through UI Automation while they load intermittently crashes the app with a WinUI fail-fast (`E_UNEXPECTED`, code `0x8000FFFF`), reproducible in the functional audit's Navigation section. With thumbnails off it never occurred in 8 runs. Ruled out: file type, the `Image` control (replaced by `ImageBrush`), stream lifetime (now a file cache), and visibility changes (now opacity only). Not yet found. Opt in with `GLACIER_ENABLE_THUMBNAILS=1`; diagnostics: `GLACIER_TRACE_EXCEPTIONS=1`, `GLACIER_THUMBNAIL_MODE=work-only|static`.
