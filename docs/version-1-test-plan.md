# Glacier 1.0.0-beta.1 real-test checklist

Use disposable files on a normal Windows 11 22H2+ x64 account. The first beta is unsigned; these owner checks complement the automated suites and do not certify a production release.

## Install

1. Verify the download's SHA-256 hash and run `Glacier-Setup-1.0.0-beta.1-x64.exe` as a standard user.
2. Confirm **Make Glacier my default file manager** starts unchecked. Leave it unchecked for the first application smoke check; select it only for the separate Windows integration checks below.
3. Confirm Glacier launches and opens the home folder.
4. Expect a Windows SmartScreen warning because this test build is not code-signed.

## Storage Stats

1. Launch Glacier with no saved storage index. Confirm indexing starts for all mounted drives before opening **Storage Stats**.
2. Confirm every mounted, readable drive shown in Windows **This PC** has a card.
3. Compare total and free space with Windows; these values should match apart from display rounding.
4. Confirm the colored category bar and category list render without clipping in light and dark themes.
5. Attach a USB drive and confirm its sidebar row appears within a few seconds after D: and before Storage Stats; confirm its Storage card appears within 30 seconds.
6. Remove the USB drive and confirm Glacier reports it disconnected without crashing.
7. Click a colored bar segment or category. Confirm cached details expand and an active initial scan offers **Pause indexing**. The scan includes hidden folders and skips links/inaccessible entries.
8. After scanning, compare a small known folder's logical byte total with its files. Click that folder to see its children, then use Up. Category clicks show only matching file types within each folder; files directly in the current folder have their own row.
9. Switch tabs during indexing and return; the job must continue. After completion, switching tabs must reuse the totals. **Open folder** returns to browsing at the displayed path.
10. Add, edit, move and delete disposable files using both Glacier and Windows Explorer. Confirm only affected folder totals and ancestors update. Pause explicitly, make a change, then Resume and verify it is caught.
11. Close Glacier, edit a test file, and reopen it. Saved totals should appear immediately, then update using the NTFS journal. Missing or reset journals may require metadata reconciliation without clearing cached results.

EFI, recovery, offline, and other partitions without a Windows mount point are intentionally hidden, like they are in normal phone storage screens.

## Browsing and file operations

1. Open folders from the sidebar, address field, and double-click navigation.
2. Open and close several tabs, then test back, forward, and parent-folder navigation.
3. In a disposable test folder, create a folder; copy, move, rename, and delete files; then test Undo.
4. Confirm deletion goes to the Windows Recycle Bin.
5. Test search, Get Info, Quick Look, tags, and all four view layouts.
6. From Storage, click Home, Desktop, a drive, or a view-mode button. Confirm the folder content and active tab agree. Back/forward histories must survive switching tabs.
7. Double-click a folder and a file in each layout. Confirm only the clicked item opens, including when another item was selected previously.
8. At narrow window widths, select long filenames in all four layouts. Names and drive paths must stay inside their containers, wrap or ellipsize, and retain full-name tooltips where provided.
9. Start a substantial copy or cross-drive move. Confirm the progress panel shows current file, bytes, transfer speed in bytes/s, and a changing speed curve. The graph reflects actual transfer throughput, including network transfers, rather than an internet bandwidth test.
10. Hide the panel, switch tabs, and reopen it using **File operations**. Cancel an unfinished copy; verify the source remains intact, unfinished owned output is removed, and completed items remain undoable. A single Windows Trash call can only stop before the next item.
11. Verify File/Edit/View/Go menus, compact Actions and context menus expose the same basic tools. Test Duplicate, Move/Copy to a chosen folder, New/Open in tab, and shortcuts while retaining normal text editing in address/search fields.

## Appearance

1. Open **Appearance → Glass and motion**. Preview 5%, 50%, and 100%; text/icons remain opaque while the surfaces change.
2. Cancel and confirm the previous opacity returns; Save and restart to confirm persistence. Restore original opacity resets to 100%.
3. Check light, dark, and system themes in both restored and maximized windows. Verify toolbar controls remain reachable and the address field fits.
4. Disable animations and confirm view transitions stop. Windows reduced-motion/high-contrast settings take precedence; Windows may substitute an opaque backdrop when desktop transparency is unavailable.

## Clipboard and drag/drop

1. Copy files in Explorer and paste them into Glacier, then repeat in the opposite direction.
2. Cut a disposable file in Explorer and paste it into Glacier; confirm it moved. Repeat from Glacier to Explorer.
3. Drag files in both directions. Within Glacier, drop onto a folder item and onto empty space in each of the four layouts.
4. Confirm same-volume drops move and cross-volume drops copy. Hold Ctrl or Alt to copy, or Shift to move. Sources that permit only copying must never be moved.
5. Copy a file where its name already exists; confirm both files remain. Move a file into its own parent; confirm it is not renamed.
6. Try dropping a folder into itself or a descendant; confirm an error and intact source contents.
7. Select a file, then edit the address/search field using Copy, Paste, Delete and Space. Confirm these keys only edit text. Navigate elsewhere and confirm Copy does not export the old selection.
8. Exercise Undo after copy/move. A failure should leave the undo operation available for retry once its conflict is resolved.

These transfers support local filesystem storage items. Virtual files must be saved to a folder first; symbolic-link/junction transfers remain unsupported.

## Windows integration and recovery

1. Open a folder or drive through the registered Windows shell actions and confirm it reaches Glacier.
2. Test `Win+E` and normal Explorer entry points. This behavior must be validated on the target machine because Windows shell policy varies by build.
3. End Glacier unexpectedly and confirm the watchdog does not trap the desktop in a crash loop.
4. Uninstall Glacier from Windows Settings.
5. Confirm Explorer folder/drive handling is restored exactly and Glacier no longer launches for shell actions.

If shell restoration fails, do not reinstall repeatedly. Record `%LOCALAPPDATA%\Glacier\logs`, the Windows build number, and the action that failed.

## Standalone ZIP

1. Verify the ZIP checksum, extract the whole archive, and run `Glacier/Glacier.App.exe` with its neighboring files intact.
2. Confirm navigation, search, Quick Look, and Light/Dark/Storage theme changes work from that extracted folder.
3. Confirm no shell registration or shortcuts are created by extraction/launch. Settings and logs still use `%LOCALAPPDATA%\Glacier`.

## Known beta limits

- The installer is unsigned.
- Storage uses a persistent background index and incremental filesystem/journal updates. Missing or reset journals require metadata reconciliation for offline changes. Unclassified usage is not identified as system/app data. Links and inaccessible entries are reported as skipped. Logical sizes may differ from allocated disk usage due to compression, sparse files, hard links and filesystem metadata.
- Gallery/PDF/media previews, true Miller columns, native context menus, and a dedicated Trash view remain planned improvements.
- The optional privileged NTFS index service and ARM64 installer are not part of this x64 test build.
