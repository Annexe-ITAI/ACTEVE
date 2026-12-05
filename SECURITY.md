# Security policy

Supported development line: 0.1.0-beta.3. Earlier beta clients are incompatible with the reciprocal-v2 protocol. Beta software is not independently certified.

## Reporting vulnerabilities

Contact Annexe privately in EVE Online to arrange a secure reporting channel. Do not post exploits with real member data, tokens, passwords, private keys or production configuration in public issues. Include affected version, platform, reproduction on a disposable network and impact. A dedicated private GitHub reporting channel should be enabled before publication; do not assume it already exists.

## Operator responsibilities

Use trusted HTTPS, explicitly configured immediate reverse proxies, membership checks, key-based SSH with verified host fingerprints, least privilege, and a non-public data directory. Keep port 5080 loopback-only when using a local proxy. Keep production config, databases, backups and logs out of Git. Test recovery with a disposable database before upgrading. Maintain retention for manual snapshots and infrastructure logs separately from the automatic seven-day defaults. Restrict administrator access.

The server uses EVE SSO, expiring sessions, server-side member visibility and local Linux administration. Remembered credentials use Windows Credential Manager or Linux Secret Service; no plaintext fallback. See PRIVACY.md for limitations. On 4 December 2026 the maintainer reported zero known vulnerable direct/transitive NuGet packages for all three projects using configured sources. This is a point-in-time result, not a native runtime or penetration test. Signing, independent review and final package checks remain outstanding.
