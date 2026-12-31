# Security

Report a suspected launcher vulnerability privately through
[GitHub private vulnerability reporting](https://github.com/extelonlabs/warlords-launcher/security/advisories/new).
If that feature is unavailable, ask a maintainer to enable a private reporting
channel without posting exploit details, credentials or player data publicly.

Include the launcher version, affected file/function, prerequisites, impact and
minimal reproduction using your own disposable files. Do not probe other
players, public servers or services without their owners' permission. Never
include real credentials or personal data in a report.

The standalone executable has no Windows publisher signature. Launcher updates
are checked against an RSA-signed manifest. Mod catalogs require separate
lane-specific RSA keys, a validity window and a sequence number. Package and
managed file checks use SHA-256. Offline Main verification is limited to an
unexpired signed catalog cached for the installed transaction. Clock and
local account integrity remain assumptions. Public source is not a guarantee
of safety. Keep protections enabled and stop if Windows reports a threat.
