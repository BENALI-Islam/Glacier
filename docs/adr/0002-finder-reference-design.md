# ADR 0002: Follow the owner's Finder reference images

Status: accepted, 2026-10-27.

The owner supplied two visual references: “How to Use Tags to Organize Files and Folders in macOS” and “5 easy ways to turn MacOS Finder into a way better file manager - ZDNET”. These establish the visual target for Glacier: narrow translucent sidebar, compact neutral toolbar, blue original folder artwork, colored tag dots, and slim bottom path/status bars. The supplied images are reference material, not redistributed product assets.

Remove the temporary welcome screen. Use left-side circular close/minimize/maximize buttons to match the references, overriding the spec's default right-side caption order. Use WinUI AppWindow APIs; the UI still does not call Win32. Window drag/resize and Windows keyboard shortcuts remain available. The native maximize hover Snap Layout flyout is not provided by these custom controls; the M3/M7 chrome pass must address that gap or expose the native-caption alternative, and test accessibility/focus feedback.

M0 originally retained an empty sidebar and content area. On 2026-10-27 the owner changed the delivery order: complete the Finder visual language before implementing browsing behavior. The shell may therefore show static sidebar destinations, tags, view controls, and representative home folders as design fixtures. They do not claim filesystem functionality; live data and interaction still arrive in the functional milestones.

The first testable Version 1 uses a self-contained .NET single-file watchdog launcher instead of delaying delivery for a dependency-free native rewrite. It preserves forwarding, missing-app fallback, argument preservation and crash-loop fallback. A native size/startup optimization can replace it without changing the shell-registration contract.
