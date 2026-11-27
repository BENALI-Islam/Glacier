# ADR 0005: Storage Stats scale, resource use and folder removal

Status: implemented November 27, 2026. Extends [ADR 0004](0004-background-storage-and-explorer-tools.md).

## Problems found

Large drives and folders with very many entries could stall the app, exhaust memory or keep the CPU/disk busy:

| Area | Problem | Fix |
| --- | --- | --- |
| Per-file cost | Each file cost three syscalls plus a `FileInfo` and path string (`GetAttributes` + `new FileInfo().Length`). | One shared `DirectoryTally` (`FileSystemEnumerator`) reads size/attributes already returned by the directory listing. Zero per-file allocations, 64 KB buffer, errors via `ContinueOnError` instead of first-chance exceptions. Used by the index, `LocalSizeService` and `StorageStatsService`. |
| Roll-up | After every directory scan, ancestors were re-summed from all their children: O(n²) for a folder with many subfolders. | Delta propagation up the parent chain: O(depth). |
| Work queue | `HashSet.First()` + `Remove()` is quadratic as the set empties. | FIFO queue with O(1) de-duplication and lazy removal. |
| Move/remove | Scanned every node of the drive per event. | Subtree traversal through parent/child links. |
| Memory | Each node kept a `HashSet<string>` of child paths. | `List<DirectoryNode>` (null for leaves) plus parent link. Cache loads in O(n log n), off-lock. |
| Event storms | Unbounded `ConcurrentQueue` of watcher events. | Per-path coalescing buffer capped at 50,000 paths; overflow requests one reconcile. |
| Worker crash | Any exception other than I/O/JSON silently ended a drive worker (stuck "Scanning"). | Per-iteration catch with exponential backoff and reconcile; `Changed` subscribers cannot fault the worker. |
| Resource use | Tight loop on a normal-priority thread-pool thread, every drive in parallel. | 150 ms slices on `THREAD_MODE_BACKGROUND_BEGIN` (lowers CPU, I/O and memory priority), 60 ms rest, at most `ProcessorCount/4` drives at a time, adaptive checkpoint interval, 5-minute minimum between unavoidable full reconciles. Network drives wait for **Resume**. |
| UI | Every snapshot rebuilt every row; a folder with 100k children produced 100k view models. | Only the 300 largest children are returned plus "N smaller folders" (count and bytes); rows are diffed in place and refreshed at most every 2 s while indexing. |
| Size service | Tree view re-measured subtrees, cache never evicted, nested sync-over-async. | Single recursive builder, 256-entry cache, background priority. |

Measured on a real tree (297k files, 49k folders, 134 GB logical): old size walk 42–86 s CPU, new 5.0–6.5 s CPU with identical totals. A full background index took 9.8 s wall, 6.6 s CPU, 84 MB peak working set, 674 KB cache.

## Folder removal

Each real folder row in Storage Stats has a **Move to Recycle Bin** button. It asks for confirmation, runs through the existing cancellable Trash operation (progress panel, undo list) and notifies the index so totals update. `StoragePathSafety` refuses drive roots, the Windows directory, Program Files, ProgramData, the user profile and AppData, anything that contains them, and system folders such as `$Recycle.Bin` and `System Volume Information`.

Known limit: Windows permanently deletes, without a prompt, items larger than the Recycle Bin's size limit when Glacier's existing Trash call passes `OnlyErrorDialogs`. The confirmation dialog says so. Use of a native `IFileOperation` call remains planned.

## Not done

Reading the NTFS Master File Table directly (what WizTree does) is the fastest known approach but needs elevation, which ADR 0004 excludes. The USN journal remains the unprivileged change source.

## References

- Microsoft, [SetThreadPriority](https://msdn.microsoft.com/en-us/library/ms686277.aspx): `THREAD_MODE_BACKGROUND_BEGIN` lowers CPU, I/O and memory priority, current thread only.
- Raymond Chen, [When should I use FIND_FIRST_EX_LARGE_FETCH?](https://devblogs.microsoft.com/oldnewthing/20131024-00/?p=2843): larger buffers reduce round trips for whole-directory enumeration.
- Visual Assist, [How to query file attributes 50x faster on Windows](https://www.wholetomato.com/blog/how-to-query-file-attributes-50x-faster-on-windows/): read attributes from the enumeration itself instead of per-file calls.
- Microsoft, [EnumerationOptions](https://learn.microsoft.com/dotnet/api/system.io.enumerationoptions) (`BufferSize`, `IgnoreInaccessible`).

## Verification

`tests/Core.Tests/StorageScaleTests.cs` checks incremental totals against a brute-force walk after deletes and renames, the child cap, a 120,000-event storm, network opt-in, the size service and the path guard. All 113 core tests pass and the solution builds with zero warnings. The new Remove button has not been exercised in the desktop UI.

## Instant file search (Everything-style)

Search used to walk the disk on every query and stopped at the first 250 loose "fuzzy" matches in directory order, so it was slow (4.2 s for `readme` on a 297k-file tree) and could miss the best match. It now reads a persistent in-memory file-name index maintained by the same scanner, watcher and USN-journal pipeline as Storage Stats:

- `FileNameIndex` keeps names back to back in large `char` chunks (each ended by `\0`) plus two ints per entry. A query is one vectorised, case-insensitive `IndexOf` over contiguous memory, run in parallel across ranges; a match position maps back to its entry by binary search. A bounded top-N heap ranks as it scans (exact, prefix, then substring by position; shorter names first), so a limit of 250 returns the best 250, not the first.
- Syntax: space-separated terms must all match; `"quoted phrase"`; `*` and `?` wildcards match the whole name (`*.pdf`); a term with `\` matches the full path (`archive\report`). Folders are searchable too. Size and date are read only for the rows returned, in parallel, and files that vanished are dropped.
- Folders own slots; rescanning one tombstones its old entries and appends new ones. Chunks are compacted when mostly tombstones. Moves only update a path, deletes free the slot.
- Persistence: `<volume>.json.names.gz`, written before the directory cache and tied to it by a stamp. Warm start loads names with zero directory reads; a missing, old or inconsistent file is rebuilt in the background while search keeps working through the live walk.
- `IndexedSearchService` uses the index when the volume has finished indexing and the scope folder is listed; otherwise it uses `LocalSearchService`, which now ranks everything it visits, reads names without per-file syscalls, runs at background priority and stops after 6 s.
- Memory: about 2 bytes per name character plus 8 bytes per entry (`StorageIndexOptions.IndexFileNames = false` turns it off).

Measured (Release, this machine):

| Tree | Files | Index build (one time) | Typical query | Miss |
| --- | --- | --- | --- | --- |
| `AppData\Local` | 297k | 12 s wall / 8.8 s CPU | 15–50 ms (old: 4,181 ms) | 0.4 ms |
| `C:\` | 1.07 M files, 237k folders | 127 s wall / 64 s CPU, background | 8–50 ms | 2 ms |

C: used about 243 MB of managed heap in total (directory index plus names) and 17 MB of names on disk. Remaining query time is mostly the per-result file stat and scoring of very common substrings such as `e`.

Not done: search-as-you-type (the box still searches on Enter), content search, and reading the MFT directly (needs elevation).

## Direct NTFS file-table reading (supersedes the "no administrator" limit in ADR 0004 for first builds)

The first build of an NTFS drive can read the Master File Table directly. Raw volume access needs administrator rights, but elevating the whole UI would break drag and drop from Explorer, the single-instance pipe from the launcher and UI automation. So only a small helper is elevated:

- `Glacier.Config.exe --mft-dump C:\ D:\ --out-dir <dir>` (already shipped in the package) is started by the app with the normal Windows consent prompt (`runas`), once for every drive that needs a first build. It reads `$MFT` sequentially, applies update-sequence fixups, merges extension records, keeps every hard link, skips 8.3 DOS twins, deleted records and NTFS metafiles, lists reparse points without following them, and writes a compressed snapshot (`<letter>.gmf`: per folder its direct category totals, file-reference id and entry names).
- The app imports the snapshot off to the side and swaps it in only if it is valid. Folder identity comes from the file reference, so no per-folder `CreateFile` is needed. The USN journal position is captured before the read, so changes made during it are replayed. A declined prompt, a missing helper, a non-NTFS volume or a bad snapshot silently falls back to the folder scanner. After an import no reconcile scan is run.
- Cancel marker and parent-process check let the helper stop if the app closes. The setting **Fast indexing of all drives** (Settings, default on) and `--no-elevation` turn it off. Declining the prompt disables it for the session.
- Measured here: D: (1.05 M files) imported in 1.7 s with 0 folder reads versus 63.5 s and 166,140 reads for the scanner; dumping took 6 s. C: (1.07 M files) dumped in 7.6 s versus about 127 s. Every ordinary folder matched the scanner to the byte; the extra bytes are folders ordinary users cannot read (other users' `$RECYCLE.BIN`, `WindowsApps`, `System Volume Information`).
- The parser is covered by tests on hand-built records (fixups, DOS twins, hard links, extension records, junctions, torn records, data runs). The elevated read itself is verified only by the manual runs above.

## Content search

`content:invoice 2024` searches inside files. The file list comes from the name index (or a live walk before it exists), files are read in parallel at background priority with a 32 MB cap, binary files (known binary extensions, NUL bytes) are skipped, UTF-8/UTF-16 are detected by BOM, and every term must occur somewhere in the file (case-insensitive). Quoted phrases and `\` path terms work as in name search. Results stream as found and stop at the limit or on cancel.

## Search scope

Search runs only where the user is: inside a folder only that folder's subtree; at a drive root only that drive; with no location, every indexed drive. A scope the index cannot answer (network drive, not yet indexed) uses the live walk. Fixed a crash when the current location was empty.

## Production polish (November 27, 2026)

Found by the functional UI audit (`tests/UI.Tests/FunctionalAuditTests.cs`, opt in with `GLACIER_FUNCTIONAL_AUDIT=1`) and fixed one by one:

- Space opens Quick Look even when a list has focus (claimed during tunnelling, because a focused list consumes Space).
- Status banners are transient (errors 8 s, information 3 s) and navigation clears them; the progress panel hides itself 5 s after a successful operation and stays for failures.
- Storage details scroll into view on narrow windows (again after the rows load); "1 file" wording; "<0.1%" instead of "0%"; accent-coloured, rounded progress bars.
- Sorting with natural name order (`StrCmpLogicalW`), clickable column headers, Sort by menus in Actions and View, remembered in settings. The settings snapshot now keeps every field (it used to drop Fast indexing).
- Folder sizes in a listing come from the index instantly while the drive is indexed (no per-subfolder disk walk).
- Undo after Move to Trash restores items through the shell's Recycle Bin.
- Search as you type (200 ms debounce; `content:` waits 700 ms and needs two characters).
- The compact layout hides the menu bar to give the file list the space.
- The helper's package lock file records its Indexing reference, which the locked-mode release restore requires.

Audit result after these changes: 70 of 73 checks pass, 2 are manual-only (drag and drop between apps, opening a file in its default program); the visual matrix passes at 390x844 and 1440x900 in Light and Dark.
