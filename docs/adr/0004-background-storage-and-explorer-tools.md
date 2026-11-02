# ADR 0004: Background storage indexing and Explorer operations

Status: implemented October 29, 2026.

## Storage lifetime and persistence

The owner requested a first-launch scan of every mounted drive, saved totals across navigation and restarts, and incremental updates from **all applications**. `PersistentStorageIndex` belongs to the application service container. Tabs and expanded cards read its snapshots; closing or switching a tab never cancels it.

Each mounted drive has a worker and a compressed, atomically replaced directory index under the application's `storage-index` data directory. First launch enumerates all accessible folders. Initial scans checkpoint periodically. A node stores direct file totals by category, child paths, directory identity and aggregate totals. File edits re-enumerate the affected parent and update ancestors. New branches are scanned; deleted branches are removed; observed directory renames retain cached descendants. Each drive can be explicitly paused and resumed. Drive discovery also detects connections and disconnections.

Live `FileSystemWatcher` events include other applications. NTFS journal replay catches changes while Glacier was closed and recovers dropped watcher events. Read-only, unprivileged journal access uses a directory handle on the drive root with `FILE_FLAG_BACKUP_SEMANTICS`, `FSCTL_QUERY_USN_JOURNAL`, and `FSCTL_READ_UNPRIVILEGED_USN_JOURNAL`. Unprivileged records may have empty names; parent-directory IDs still identify the affected folders. A local real-journal test verifies an offline file edit is reconciled with one directory read. No service installation or administrator rights are needed.

Missing, disabled, unsupported or rolled-over journals require metadata reconciliation to detect offline changes. Cached totals stay visible during this recovery. This fallback may enumerate the full drive; it cannot guarantee delta-only recovery where Windows supplies no retained change history. Ordinary tab navigation does no scanning. Inaccessible entries and reparse points are excluded, and file totals are logical bytes rather than allocated disk space. A corrupt cache is rebuilt. A live watcher failure on a volume without a usable journal requires periodic reconciliation.

Desktop tests pass `--storage-root <fixture>` alongside an isolated `--data-dir`; ordinary launches discover all mounted drives. The override prevents a visual test from starting a host-wide scan.

## Operations and tools

Copy, cut/paste, move, Trash and undo open a modeless progress panel. It shows the current file, destination, byte progress for transfers, item counts, errors and estimated transfer rate/time when available. A blue speed curve plots measured byte deltas, retains at most 60 seconds/241 samples, excludes preparation time and falls to zero during stalls. This is actual file-transfer throughput, including network transfers, rather than an internet bandwidth test. Hide and navigation leave the operation running; the toolbar reopens the panel. Copy and cross-volume move support cancellation between asynchronous chunks. Incomplete owned copies/staging folders are removed; completed selected items remain undoable. Cross-volume source deletion begins only after the copy completes. Same-volume moves use filesystem renaming.

Trash uses Windows recycling and reports selected-item progress. A single Windows recycle call is indeterminate and cannot be interrupted by Glacier mid-call; cancellation stops before the next item. Undo is indeterminate. This is an in-app Finder-inspired panel, not a native macOS window or Windows `IFileOperation` integration.

Persistent File/Edit/View/Go menus, toolbar tools, compact Actions and contextual menus expose basic operations throughout the browser. They include New Folder/Tab, Copy, Cut, Paste, Duplicate, Move/Copy to a chosen folder, Rename, Trash, selection, navigation and views. Keyboard shortcuts preserve normal text editing in text fields. Command availability follows selection, location and whether a mutating operation is running.

## References consulted

- [Apple: Customize the Finder toolbar and sidebar](https://support.apple.com/guide/mac-help/customize-the-finder-toolbar-and-sidebar-mac-mchlp3011/mac): toolbar organization and overflow access.
- [Apple: Organize files in folders](https://support.apple.com/guide/mac-help/organize-files-in-folders-on-mac-mh26885/mac): File > New Folder, contextual actions and Duplicate.
- [Ask Different: Copy progress window missing in Finder](https://apple.stackexchange.com/questions/148313/copy-progress-window-missing-when-trying-to-copy-in-finder): the progress window and Finder > Window > Show Progress Window (Monterey answer). This supports a hide/reopen interaction; it is not evidence of current pixel styling or pause/resume parity.

Downloaded reference material is in `artifacts/finder-research`. The Windows SDK control definitions and local diagnostic are in `artifacts/journal-probe`.

## Verification

The x64 Release solution builds with zero warnings/errors. All 84 core tests pass (`artifacts/test-results/core-explorer.trx`), including real and simulated journal replay, zero-read warm cache loading, all-volume startup, external edits, branch updates, cache corruption, rename, pause/resume, byte progress, speed history/stalls, cancellation cleanup and operation lifetime across tabs. Speed uses timestamps captured by the transfer worker, so delayed UI delivery does not distort its measurements. Bursts of small-file notifications retain at most one pending UI delivery, with the latest snapshot preserved for completion.

Desktop evidence and the runnable preview are tracked in [status](../status.md). Broader filesystem, accessibility and performance coverage remains pending. No registry changes, service registration, shell takeover or installer execution are part of this work.
