# Native Glacier web design

The Windows application now uses the web preview's warm Light and charcoal Dark palette, inset translucent sidebar, rounded navigation groups, outline toolbar icons, blue gradient folders, and matching dialog and preview surfaces. It remains a WinUI application backed by Glacier's existing filesystem, clipboard, indexing, transfer, and settings services.

Tabs, the editable address, all four file views, search, tags, file operations and progress, Quick Look, Get Info, Storage Stats, keyboard shortcuts, and window controls remain available. Compact screens keep Actions, Appearance, search, and the complete view switcher accessible. Yellow and Purple join the existing tag colors.

Search text and its placeholder are centered. Navigation groups have enough height for their rounded edges. The footer reserves space for the full icon-size slider and centers its status labels vertically. Icon resizing updates the grid cells as well as the artwork and keeps the selected file in view. Breadcrumbs navigate through real Windows folders and reveal the nearest ancestors on long paths.

Run `artifacts/native-web-design-preview/Glacier.App.exe`. Keep the whole preview directory together: it includes the self-contained runtime, generated WinUI resources, and existing Inter font. The browser wallpaper and Dock belong to the separate web preview; native translucency uses Windows acrylic with the existing accessibility fallbacks.

## Verification

- Release solution build and self-contained publish succeed with zero warnings or errors.
- All 84 existing core regression tests pass: `artifacts/test-results/core-native-web-design.trx`.
- A control audit retains all 71 existing XAML handlers and 60 existing automation IDs, with no duplicate resource keys: `artifacts/design-implementation/contract-audit.json`.
- The full Light desktop check passes at 1280x800, including folder navigation in each view, search, Rename, Get Info, text/image/fallback Quick Look, appearance Save/reopen, and Storage drill-down: `artifacts/test-results/ui-native-web-design-Light-final.trx`.
- The final compact Light check passes at 390x844, including all four views, real breadcrumb navigation, matching search, icon-size changes that retain selection, sidebar restoration, and Storage: `artifacts/test-results/ui-native-web-design-spacing-Light.trx`.
- The same focused compact check passes in Dark: `artifacts/test-results/ui-native-web-design-spacing-Dark-focused.trx`. Each theme session captures 11 states with the corrected search row and footer.

Screenshots and manifests are under `artifacts/ui-native-web-design-final` and `artifacts/ui-native-web-design-spacing`. Earlier broader desktop/compact sessions contain failed cases and are retained separately. Their later captures were interrupted by unexpected window resizing; they are not passing suites. The focused final sessions use one viewport per process. These checks do not claim the complete Windows integration, accessibility, or hardware matrix described in `docs/status.md`.

## Connected storage devices

The sidebar discovers mounted drives on startup and refreshes them every three seconds while the window is open. Reading device metadata runs on a worker. C: and D: stay first; other drives follow by drive letter inside Locations, immediately above Storage Stats. Device removal removes its row. Unchanged rows retain their identity, and refresh never resets tabs, the current folder, or selected files. Temporary discovery failures retain the previous rows. Closing the window stops the timer and cancels outstanding discovery.

All **88 core tests pass**, including controlled arrival/removal snapshots, ordering after D:, duplicate suppression, preserved file selection/navigation, enumeration failure recovery, and cancellation: `artifacts/test-results/core-drive-discovery.trx`. Physical USB hot-plug and drive-specific hardware behavior remain manual checks.

The final self-contained application also passes the compact Light UI check at 390x844 after drive discovery was added: `artifacts/test-results/ui-drive-discovery.trx`. Its 11 captured states and manifest are under `artifacts/ui-drive-discovery`; the search capture confirms the centered text and complete rounded controls.

## Storage theme changes

The Storage theme-switch crash previously described in `docs/status.md` is resolved in this preview. The acrylic backdrop uses the live configuration registered when its target connects. Configuration-change notifications update the tint without querying the notification's expired target or invoking the inherited callback that queries it. Windows activation and accessibility configuration continue to be managed by XAML.

The original failing sequence now passes at 1280x800 in a single Light/Dark session after exercising all four file views, search, breadcrumbs, and icon sizing: `artifacts/test-results/ui-appearance-fixed.trx`. A focused regression also passes repeated Light, Dark, and System changes with Storage collapsed and expanded, retaining the current address, volume summary, and folder rows, then returning to browsing: `artifacts/test-results/ui-storage-appearance-preservation.trx`. Captures and manifests are under `artifacts/ui-appearance-fixed` and `artifacts/ui-storage-appearance-preservation`. Enable the focused regression with `GLACIER_STORAGE_APPEARANCE_QA=1` alongside the existing visual QA opt-in.

## Compact preview layouts

Columns centers its preview heading and empty-state labels. At compact widths, the selected file's artwork sits beside its name, kind, and size, leaving the Quick Look button visible in the inspector. The full name remains available through its tooltip and accessibility label. Columns and Gallery show one empty-state icon when nothing is selected; unused file artwork and the selected-file action are hidden.

The Release solution builds with zero warnings or errors. The source audit preserves all 74 current XAML handlers and 61 existing automation IDs, with no duplicate IDs: `artifacts/diagnostics/preview-contract.json`. Final compact UI verification is prepared in `artifacts/diagnostics/verify-preview-polish.ps1`; use `-Commit` to stage only this update and create its local commit after all checks pass. The verifier never pushes.

The prepared verifier passes the Release build, self-contained publish, core regression suite, and compact Light/Dark preview checks, including the selected-file Quick Look action: `artifacts/test-results/core-preview-polish.trx` and `artifacts/test-results/ui-preview-polish.trx`. Captures are under `artifacts/ui-preview-polish`.
