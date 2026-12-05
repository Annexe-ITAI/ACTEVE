# Hosting an ACTEVE network

Use a supported Linux x64 host (ARM64 experimental), a DNS hostname, HTTPS certificate, SSH key and a matching server package. Server Manager is a Windows WinUI application managing Linux through SSH. Ubuntu 22.04/24.04 preparation is supported in source; other hosts require verification.

1. Verify the host fingerprint independently, connect using Server Manager, inspect the host and select the intended network (corporation or alliance and positive EVE organisation ID).
2. Configure public DNS, trusted TLS, the production data path and matching public EVE SSO application ID. Use the trusted matching Linux server package; do not reuse a development database.
3. Keep the service under a dedicated account, data outside application files and only the HTTPS proxy publicly exposed (plus restricted SSH). Port 5080 should be loopback-only for the local proxy. Trust only the immediate proxy address in Security:TrustedProxies. Never expose local administration publicly.
4. Verify service, database, external TLS and unauthenticated rejection, then authenticate with an eligible test character.

For manual configuration use an administrator-owned JSON file outside the application directory, with absolute `ACTEVE_CONFIG_FILE`. Required settings: `Network:Type` (alliance/corporation), `Network:OrganizationId` (positive), `Network:Name` (fallback), `EveSso:ClientId`, `Storage:DataDirectory` (absolute, outside app directory), `AllowedHosts` (actual DNS hostname), `Security:TrustedProxies` (immediate trusted proxy only). Distributed defaults intentionally do not configure a network. The EVE SSO ID is public, not a secret. Forks need consistent client/server/manager configuration and registered callback `http://127.0.0.1:18743/callback/`.

For a configured hostname, an unauthenticated POST to `https://YOUR-HOST/activity/negotiate?negotiateVersion=1` should return 401. This verifies reachability and rejection, not full functionality. Test authenticated workflows too.

## Updates and backups

Before updating, verify a fresh database backup, retain existing configuration and binaries, and plan downtime and rollback. Use the Manager's package update, not uninstall; ensure the installation is freshly verified. Test recovery on a disposable copy first. Confirm external connectivity, membership, settings, invitations and privacy after upgrade. Beta.3 requires matching clients. Maintain separate retention for manual backups and recovery snapshots. Do not publish any production data.

## Source availability

Identify the exact corresponding source version to network users. Modified network-serving AGPL versions must offer corresponding source as required by section 13. See LICENSE; third-party terms remain separate.
