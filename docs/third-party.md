# Licenses and third-party components

Original Glacier source uses the MIT License. Its complete text is in the root `LICENSE` file in both source and beta packages. Third-party components retain their own licenses.

## Native beta

Inter variable font: copyright 2020 The Inter Project Authors, SIL Open Font License 1.1. The unmodified font comes from Google Fonts' `ofl/inter` distribution. Its complete license is included at `Assets/Fonts/OFL.txt` in the application and at `src/Glacier.App/Assets/Fonts/OFL.txt` in source.

The self-contained application includes the .NET runtime, Windows App SDK, CommunityToolkit.Mvvm, Microsoft.Extensions components, and Serilog. Exact dependency versions are recorded in `packages.lock.json`. Packaging collects the restored packages' license files, notices, and metadata into `licenses/` and `THIRD-PARTY-NOTICES.md`, including the self-contained runtime's license and third-party notices. Legacy Windows SDK packages preserve their license URLs; the SDK terms bundled with Microsoft.Windows.SDK.BuildTools.MSIX are also included. Build-only dependencies may appear in that inventory.

Inno Setup creates the installer. Copyright 1997-2026 Jordan Russell, with portions copyright 2000-2026 Martijn Laan. See <https://jrsoftware.org/>. Its license is included in the packaged notice directory.

## Local design references

The supplied community Figma/archive files, SF Symbols disk image, and `web` design sandbox remain on the development machine and are excluded from the GitHub source snapshot and native beta packages. The archive did not include a separate redistribution license. The MIT license for Glacier does not grant rights to those reference materials. No Apple fonts, wallpaper, or application icons are bundled in the native release.
