# Installer and beta packaging

Build the x64 beta from the repository root:

```powershell
.\installer\build-release.ps1 -Platform x64
```

The version defaults to `Directory.Build.props` (`1.0.0-beta.2`). `-Version` accepts a stable numeric version or a numbered beta/rc. The script maps `1.0.0-beta.1` to numeric Windows file version `1.0.0.1`, while retaining the prerelease product version.

Prerequisites: the SDK pinned in `global.json`, access to NuGet for locked restore, and Inno Setup 6 or newer. The compiler is discovered on PATH, in `.tools/inno`, or in the normal Program Files installation folders. You can pass `-InnoCompiler` explicitly. Packaging uses existing tools and does not install or register anything.

The script restores locked dependencies, builds Release, runs core tests, publishes App/Launcher/Config with their runtimes, checks generated XAML/font resources, collects dependency licenses, and creates an installer, standalone ZIP, metadata, and SHA-256 checksums. `-SkipVerification` is for a build already verified by CI; it still publishes and validates the complete packages.

Every invocation writes a fresh directory under `artifacts/releases/<version>/<architecture>/<run>/`. `build.json` records the application and asset paths. Previous packages and local files stay intact. PDBs, logs, dumps, and local design references are excluded from distribution.

The installer requires Windows 11 22H2+, is per-user, and needs no administrator privileges. **Make Glacier my default file manager** is unchecked by default. If selected, Glacier.Config backs up HKCU folder/drive registrations before pointing them at GlacierLauncher. Uninstall invokes the same helper to restore backed-up values with a stable `RunOnceId`.

This beta is unsigned. Packaging does not execute the installer, alter shell registration, or validate uninstall restoration. Follow [the real-test checklist](../docs/version-1-test-plan.md) for those owner checks. Native ARM64 packaging is supported by the scripts but is outside this verified x64 beta.

See [GitHub beta release preparation](../docs/beta-release.md) for the clean release branch and draft-release workflow.
