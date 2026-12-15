# Retired HTTPS administration protocol

MIGA-16 retires the separate HTTPS administration service. Installation and update
remove the verified legacy service registration and retain its data and journal.
Old grants confer no control over the embedded administration channel. Ask the
owner for a new administrator invitation and import it in Servers → Administration.
Installation on a new host, reinstallation after removal and emergency recovery
require owner SSH. The download site's HTTPS endpoint and certificates are independent.

The following snapshot documents older clients for migration and troubleshooting.
Do not use these instructions to provision a current server.

## Historical implementation snapshot

The Linux 1.4.0 bundle combines the exzod-ik/miga VPN installer and the Nspection/miga grant service and download mirror. Verify the archive hash against the trusted client asset and run `sha256sum -c SHA256SUMS` in the extracted private directory.

* Root via SSH runs `bash install.sh --install HOST INTERFACE` or `bash install.sh --update HOST`. Both install the mirror tools under `/usr/local/lib/miga-mirror/current`. This does not publish downloads, create a grant, open a listener or change site keys. A failed tools step after VPN success can be retried using `bash install-admin.sh --mirror-only`.
* Only an explicit `bash install-admin.sh HTTPS_PORT` provisions the independent grant service and TLS certificate. Choose 1024 through 65535 outside the control range. Establish the returned SHA-256 certificate pin and installation identity via trusted SSH before any HTTPS request. Use `admin_https.py` with `initialize-first-device` locally to register the first device key. Certificate rotation requires a trusted update of the binding.
* SSH update also runs `bash install-admin.sh --update-existing` after the VPN lock is released. This refreshes an active, enabled grant service with its saved port, database and TLS identity. An inactive or disabled service stays that way. If this step fails, verify the VPN state separately and retry the admin step. An HTTPS server_update runs the VPN updater directly and never restarts its own executor.
* VPN user and UDP administrator roles have no implicit HTTPS grant. Existing HTTPS grants retain the operations listed below. The legacy client_add and client_update schemas exclude role changes. No SSH credentials are part of a grant or invitation.
* The mirror RPCs mirror_status, mirror_check_https, mirror_enable, mirror_disable, mirror_gc and mirror_journal accept actor. mirror_sync also requires origin, channel and upstream. mirror_publish also requires origin, channel and staging. The verifier uses the provisioned public keyring in /etc/miga-mirror/keyring.json. The separate site service uses /etc/miga-site/tls and serves /update/{channel}/v2/manifest.json.

## HTTPS wire for the grant operations

Both endpoints accept an object with string fields installation, device, operation, request_id and body. Body is standard canonical padded Base64 of a UTF-8 JSON object. Device is the canonical unpadded Base64URL of the 32-byte Ed25519 public key. Request ID is 32 lowercase hexadecimal digits. POST /v1/challenge returns a single-use challenge in result.challenge with a 30-second monotonic deadline. POST /v1/execute repeats the original fields and adds the challenge and the canonical unpadded Base64URL 64-byte signature. Success returns result. Expected validation and authorization errors return error. Client clocks play no part in proof freshness or invitation expiry.

The transcript is the bytes MIGA-ADMIN-REQUEST-1 followed by LF, then a compact ASCII JSON array [installation, device, operation, request_id, challenge], LF, then lowercase hexadecimal SHA-256 of the exact decoded body. The current implementation checks both the signed context and the stored challenge before executing one request. Authenticated grant state is checked in the same database transaction as a grant change. Temporary challenge state is discarded on process restart. After an interrupted response the client requests a new challenge and repeats the exact operation ID and body.

| Operation | JSON body fields |
|---|---|
| invite_issue | actor |
| invite_submit | invitation, token, label |
| invite_status | request |
| invite_request_cancel | request |
| invite_active | actor |
| invite_pending | actor, invitation |
| invite_decide | actor, request, device, approve |
| invite_cancel | actor, invitation |
| grant_list | actor |
| grant_revoke | actor, target |

Actor is the grant ID on this installation. The grant must belong to the signing key. The recipient authenticates with their own key for submit and status. Confirmation selects a specific pending request and device key after independent verification of its code. The HMAC-based token derivation key lives in the private installation database. Raw invitation tokens are not stored in rows or routine logs. A repeated invite_issue under the same active grant and operation ID recovers the original invitation. The operation type and exact body digest are bound to the ID. All authenticated grant mutations share the same per-grant scope inside the installation database. Reusing the ID with a different operation or body conflicts, including after restart. Submission prior to authorization has a separate scope keyed by the signing device and operation ID. A revoked actor is denied before returning the original response.

The requester may sign `invite_request_cancel` with the original device key. It cancels only that device's pending, unexpired request and returns the same fields as `invite_status`. Repeated calls return the current terminal state, including an approval that completed before cancellation. A different requester receives `request_not_found`. The invitation and other requests remain valid until their own lifecycle changes.

An authorized administrator may use `invite_active` to enumerate the newest 128 open, unexpired invitations across administrator devices. Each result carries `id`, `expires`, `installation`, `token` and a `pending` count of unexpired requests. The signing issuer receives its invitation token. Other administrators receive null for that field and can use the invitation ID for pending, decision or cancellation. Older listeners reject the two added operations with `unsupported_operation`.

## Privileged operations and outstanding platform work

The state layer also records a durable accepted operation ID and body digest under an authorization check. The operation record and point of revocation share a write transaction. Revocation before acceptance rejects the operation. The internal executor may finalize a previously accepted operation after revocation. Accepted IDs are not executed again on retry. The optional VPN CLI executor is enabled with both --server-cli and --server-config. Executable and configuration paths come from the operator and are absolute. Normal responses are recorded durably. Returning a receipt checks the grant again. A retry while the operation has no terminal receipt returns accepted without invoking the CLI again. After the exclusive service executor starts, it closes orphaned accepted IDs as unknown with reason executor_restarted and never executes them again. A later request can use the exact ID to recover this terminal result. No automatic determination of the interrupted side effect is attempted.

| VPN operation | JSON body fields |
|---|---|
| client_list | actor, after (null for the first page) |
| client_add | actor, name, limit |
| client_update | actor, client, name, limit |
| client_disconnect | actor, client |
| client_revoke | actor, client |
| settings_get | actor |
| settings_set | actor, max_sessions |

The reply contains state and reply. A successful CLI return produces succeeded. A validated CLI failure produces failed. A timeout or unparseable response produces unknown. The adapter uses a fixed argument vector without a shell and a grant-scoped request ID for client add. Deployment must bind the configured CLI and configuration paths to the same pinned installation. The production service checks the installed public identity before dispatch.

Executor design for review: use explicitly typed adapters over the existing MIGA commands and scripts. Do not permit arbitrary command execution. Preserve the grant store during installation updates. Observe installed identity immediately before mutations and resolve interrupted commands by existing receipts or inspection. For removal, a separate receipt may report the observed outcome for the specific operation. This receipt grants no access to the removed installation and cannot be used for other commands. If a trustworthy result cannot be obtained, report unknown. A lost connection alone cannot establish removal success.

## Installed lifecycle and removal receipt

Start and restart confirm a running process with a stable PID, an available MIGA TUN interface and a valid settings response from the Unix peer with that same PID. Stop confirms an inactive unit and the disappearance of that interface. Both read the systemd unit result and main exit status under the existing maintenance lock. A failed unit or a nonzero main exit is reported as failed. An unconfirmed transition is reported as unknown. In the VPN unit installed or updated by install-v2.sh, systemd sends the initial stop signal only to the main process so its startup and cleanup helpers can finish. Forced termination at the stop timeout still applies to the whole unit. Lifecycle recognizes exactly the two stock VPN unit templates and still rejects modified fragments and drop-ins.

Acceptance of server_remove durably disables other management requests for this installation before the first external change. The block survives a management daemon restart and restoring the old VPN configuration or identity. If the lifecycle script proves it rejected the request before attempting removal, the operation becomes rolled_back and normal access resumes. A partial or unknown removal keeps the block in place. A restored VPN installation needs a deliberate, separately trusted management initialization.

The server_remove_receipt body contains actor and operation_id. The endpoint requires the original actor's signing key and matches the recorded removal ID. It remains available for 24 hours from acceptance according to the server clock. Receipt expiry never restores access. The receipt returns state and reply and cannot read grants or run commands. One previously recorded removal is retained as a durable reason to reject normal management, independently of its receipt deadline.

Windows and Android clients must store their own private keys and operation IDs. A failing delegated path must not automatically use independent system SSH. For usual SSH management, the first protected action may establish SSH on demand with the saved credential. With no saved password the action waits for explicit input and the Connect button, then resumes the original command.
