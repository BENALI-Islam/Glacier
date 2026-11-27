# Security policy

## Supported versions

Only the latest published beta receives fixes.

## Reporting a vulnerability

Please do not open a public issue for a security problem. Use GitHub's private
[security advisory form](https://github.com/BENALI-Islam/Glacier/security/advisories/new)
and include the Glacier version, Windows build, and steps to reproduce.

You can expect an acknowledgement within a few days. Fixes ship in the next beta, and
reporters are credited unless they ask not to be.

## Scope notes

- Glacier runs unelevated. Its one privileged step, reading the NTFS file table for fast
  search, runs in a separate helper that is started only after a Windows administrator
  prompt (UAC).
- Betas are unsigned. Verify downloads against `SHA256SUMS.txt` on the release page.
