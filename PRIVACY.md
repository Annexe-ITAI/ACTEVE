# Privacy — ACTEVE beta.3

ACTEVE networks are independently hosted. Choose a trusted operator; contact that operator for their retention policy, data access or deletion. This document describes the supplied source, not a guarantee about modified servers.

## Authentication

EVE Online handles your password. The selected server receives an EVE access token to verify identity and membership. No additional ESI scopes are requested. Refresh credentials are sent to EVE Online for renewal; they are kept in memory or, if remembered sign-in is selected, Windows Credential Manager or Linux Secret Service via secret-tool. No plaintext fallback is implemented. ACTEVE sessions are held in server memory and last approximately one hour; membership changes may not take effect until reauthentication and ESI caching permits. Logout attempts session revocation and removal of saved credentials; it does not delete your server profile.

## Participation and visibility

Hidden is the initial presence. Enabled may publish Available, Notifications Only publishes Standby and Disabled publishes Hidden. Interests persist independently. Available members with interests and an activity focus may receive matching available member identities. Other viewers receive anonymous counts, not interested member lists. Counts in small networks can permit inference. Invitation feeds transmit participant counts and the viewer's own response, not recipient identity lists. Organiser identity and message are shown to the organiser, available viewers with interests and relevant Standby recipients; other viewers receive anonymous summaries. Invitations may outlive availability. Other users can retain information already received; availability is voluntary, not proof of physical presence.

Optional desktop idle detection uses local inactivity counters or threshold events, never input content. Only effective presence is transmitted, not raw idle time. ACTEVE does not detect EVE processes, inspect foreground applications or use hardware fingerprints for network identity. Linux idle and audio behaviour depend on the environment.

## Stored information and external services

The server stores verified character profiles, interests, legacy linked characters/capabilities, invitation records and creation limits. Operators with administrative access can inspect stored data and current connections even for hidden users. Hosting infrastructure can record IP addresses; server request rate limiting uses IP addresses, not player identity. Public portraits and affiliation logos are fetched from images.evetech.net using public IDs, exposing the requesting IP but not authentication tokens; the client holds images in memory for the sign-in.

Local settings include server address, notice acknowledgement by version/address, participation preferences, interests, disable deadlines, remembered sign-in preference and notification preferences. Expiring notification receipts include network address, member ID, invitation ID, type and expiry. Sounds play locally. The supplied client does not implement notification telemetry. Developer build tools may have separate telemetry policies.

## Retention and choices

New networks default to seven-day operational log and automatic backup retention, retaining the newest successful backup. Manual backups, recovery snapshots, migration archives, OS and proxy logs can persist longer and need operator-specific schedules. Ask the operator about deletion and backup expiry. Local acknowledgement is not a server-side consent record. For application concerns contact Annexe in-game; never send credentials or another member's private information.
