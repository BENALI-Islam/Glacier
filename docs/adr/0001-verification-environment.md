# ADR 0001: Owner performs final Windows integration testing

Status: accepted by the owner on 2026-10-27.

The initial workspace has no registered Windows test VM. The owner explicitly instructed that a VM is unnecessary for this session and offered to test the final product and provide feedback.

Continue local build, unit, isolated integration and safe UI tests. Do not change the host registry, register services, enable folder takeover or install an MSI as part of development. Supply the owner with artifacts and reproducible system integration checks when ready. Mark all deferred evidence as pending rather than passing.

The requirement for a VM in the supplied build request is replaced by this owner instruction. Product safety requirements, exact registry restoration and fallback behavior are unchanged. A local pass is not a GitHub Actions pass or evidence for the full Windows/architecture matrix.
