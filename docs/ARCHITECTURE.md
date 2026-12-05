# Architecture

- `EAN.Client.Avalonia`: .NET 10 desktop client; authentication, participation, member lists, invitations and notifications implemented in MainWindow partial classes. Platform services handle secure storage, idle, tray/startup and sounds.
- `EAN.Server`: ASP.NET Core/SignalR and SQLite; EVE SSO verification, membership policy, exclusive in-memory sessions, interest stores, invitation store, maintenance and local Linux administration.
- `EAN.ServerManager`: Windows WinUI 3 SSH administration, discovery, installation, verification, backups and updates. Not a member client.
- `ACTEVE-Beta-Packaging`: self-contained Windows/Linux publish and native Linux packaging.

The client obtains EVE tokens using PKCE and loopback callback. The server checks membership and issues an expiring session. SignalR `/activity` uses authenticated sessions and reciprocal-v2 compatibility. Aggregate counts are separated from identity snapshots. Server-side eligibility restricts matching identities to Available members with interests and focus; manual disable clears focus and idle revokes visibility. The invitation feed contains counts and personal responses, with restricted organiser metadata. See PRIVACY.md for inference limitations and data handling.

SQLite persists profiles, interests, invitations and legacy linked-character/capability records; live availability and sessions are not durable history. Legacy ownership is retained until a separately tested migration. The server uses a dedicated data path in production; the Manager operates over SSH rather than an exposed public admin API.
