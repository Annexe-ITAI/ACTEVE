# Beta.3 publication gates

Status: documentation and repository preparation. The maintainer reported local functional testing and generated Windows, portable Linux, Debian and Arch packages. On 4 December 2026 all three NuGet direct/transitive vulnerability queries reported no known vulnerable packages. These are not independent verification or full native dependency scans.

Before publishing:
- Remove EAN.Server/ean.db and all local data from the public copy; review tracked files and history, not just .gitignore. Rotate any historically exposed secrets.
- Review full dependency and runtime redistribution notices, AI sound generator terms, Windows template assets and CCP terms. See THIRD-PARTY-NOTICES.md.
- Verify actual release packages, including licence/notice files, corresponding source and checksums; ensure exact build provenance. Rebuild if needed, especially if updating embedded notice text or package metadata.
- Verify Linux desktop compatibility, architecture, install/uninstall, keyring, idle and tray fallbacks; test server update/rollback on a disposable network.
- Enable private vulnerability reporting, secret scanning/push protection where available and review Git history before making repository public.
- Confirm public release source URL and offer matching corresponding source to users, including for modified network versions as required by AGPL.

No live deployment is part of this documentation patch. Historical S8.8 release-candidate notes are retained as historical records, not current instructions.
