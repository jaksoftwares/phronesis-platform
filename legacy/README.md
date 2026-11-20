# Legacy implementation (reference only)

This folder holds the backend as it was before the 2026-11-20 rebuild (Git tag `legacy-v0`, commit `3a143f2`).

- It is **not** in `Phronesis.slnx`, is not built, tested or deployed, and must not be patched.
- Its known defects are documented in the [audit](../docs/audit/2026-11-20-platform-audit.md).
- During each module's rebuild, the matching legacy code is reviewed first (implementation plan §3.4, "Module rebuild protocol"), then deleted from this folder in the same pull request that delivers the new module.
- When every module has been rebuilt, this folder is removed. The history remains available through the `legacy-v0` tag.
