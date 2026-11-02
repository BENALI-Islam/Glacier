# Glacier beta for Windows

Requires Windows 11 22H2 (build 22621) or newer. This beta package targets x64 and includes the .NET and Windows App SDK runtimes.

Extract the entire ZIP, then run `Glacier/Glacier.App.exe`. Keep all its files and directories together. The ZIP creates no shortcuts and changes no Windows shell registrations. Settings, tags, storage indexes, and logs are stored under `%LOCALAPPDATA%\Glacier`; this is a standalone package rather than a fully portable settings profile.

Alternatively, use the per-user installer. **Make Glacier my default file manager** is unchecked by default. Enable it only when you intend to use the optional Windows integration. You can later use the installed Glacier.Config helper with `--disable-default` to restore backed-up Explorer registrations; uninstall invokes the same restoration.

This first beta is unsigned. Windows may show a publisher or SmartScreen prompt. Match the download's SHA-256 hash against `SHA256SUMS.txt` before running it.

See `RELEASE-NOTES.md` for features and known limits and `BETA-TEST-CHECKLIST.md` for testing with disposable files. Report issues at https://github.com/BENALI-Islam/Glacier/issues with the beta version, Windows build, reproduction steps, and relevant logs. Review logs for personal paths before sharing them.

Original Glacier source is MIT licensed. Bundled dependencies retain their licenses. Using the distribution is subject to the applicable terms in `INSTALLATION-TERMS.txt`, `THIRD-PARTY-NOTICES.md`, and `licenses/`.
