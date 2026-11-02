# Contributing to Glacier

Use Windows 11 22H2+ and the .NET SDK pinned in `global.json`. Restore locked dependencies and run:

```powershell
.\tools\build.ps1 -Configuration Release -LockedMode
```

Keep changes focused and describe the trigger, resulting behavior, and relevant verification. Preserve real filesystem behavior when changing presentation. File-operation tests should use disposable fixtures. Do not install Glacier, change Windows shell registrations, or enable Explorer takeover as an automated check on a developer's account.

UI automation needs an idle, unlocked interactive desktop. Visual tests opt in using `GLACIER_VISUAL_QA=1` and `GLACIER_APP_EXE` pointing to the app under review. Capture Light/Dark and compact layouts when changing controls; include the viewport and DPI with visual evidence.

Do not commit local SDKs, caches, artifacts, logs, signing keys, design archives, or the independent browser sandbox. Keep distributable application assets with their licenses. Update `packages.lock.json` deliberately if dependencies change.

For bug reports, include the Glacier version, Windows build, steps, expected/actual behavior, and screenshots for appearance issues. Review logs for personal paths before sharing them.

Original Glacier source and contributions are covered by the repository's MIT license.
