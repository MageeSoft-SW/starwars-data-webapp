# Ask and SP-4 submissions

## Scope and access

Only when auditing is enabled, after the internal service check and rate limiter accept a complete user turn, ApiService writes the submitted text to `chat.submissions` before invoking the agent. An interrupted answer therefore leaves a record. A repeated submission ID under the same owner cannot refresh or overwrite a record. Returning page-tool results is a continuation. Drafts, rejected requests, imports, title generation, model answers, history, tool payloads, automatically supplied page context, IP addresses and credentials from request headers or settings are excluded. Anything typed into a message becomes part of its text. There is no backfill.

The [internal caller](../adr/017-internal-api-service-token.md) comes from the trusted Frontend. An account subject and a guest browser proof occupy separate hash namespaces. The guest proof is a digest of a random 256-bit Secure, HttpOnly, host-only cookie. Only a second digest is stored. Treat the cookie and proof as secrets. Do not capture request bodies, cookies, identity headers or audit exports in diagnostics.

With auditing enabled, a guest send in Ask or SP-4 sets or renews the cookie for 31 days. The browser sends a same-origin POST to `/chat/guest-cookie` and repeats it for a newly issued cookie to confirm ownership. If verification fails, the draft stays in the composer and no chat request goes to ApiService. Route both POSTs to the same Frontend instance as the Blazor circuit because each instance holds its pending checks in memory. Page visits, account sends, exports and erasure never issue the cookie. Existing guest cookies still work for export and erasure when collection is disabled. Keep `Settings:SubmissionAuditEnabled` in sync on Frontend and ApiService.

The [Privacy page](/src/StarWarsData.Frontend/Components/Pages/Privacy.razor) exports and erases only the current owner's audit via the internal `GET` and `DELETE /api/chat/submissions` actions. Profile export and account deletion also include account submissions. Guest messages remain separate on sign-in. Losing the cookie prevents recovery, and sharing the browser profile shares access. There is no public lookup, bulk export, agent access or admin viewer. Limit Mongo access to the service and authorised operators, exclude this collection from snapshots for developers and analytics, and keep backups within the disclosed retention window. Use [spec 046 metadata](../../specs/046-agent-answer-quality/evals.md) for answer quality.

If Data Protection cannot decrypt a submission, both the submissions export and the profile export show `[Submission text unreadable]` for that row. Its surface and timestamps remain visible. Other submissions and profile data still export normally. Erasure and expiry do not require the key.

## Deployment and rollback

The default is **off** for both images and generated Compose. No new variable or mount is required. Existing chat clients continue working. The Frontend issues no new guest proof and still reads existing cookies for access and erasure. Metadata-only quality traces, history, export, erasure and expiry are independent of the switch.

### Protect existing keys before replacing a container

An image update alone cannot preserve files in a disposable container. Even with auditing off, **before replacing an unmounted ApiService** pause automatic updates, drain traffic and locate the active ASP.NET Core Data Protection ring. Check startup logs and the service user's home (normally `$HOME/.aspnet/DataProtection-Keys` on Linux). Verify the actual path, any encryption dependencies and the application's existing content root. Stop if existing BYOK data has no recoverable ring. A new ring cannot decrypt it.

Run the following in the existing Compose project directory with its usual project name and populated environment file. Adapt the host path to private encrypted durable storage. Use a fresh destination for the first copy only. If the ring already persists, reuse its storage and skip the copy. Never print key contents or put them in a deployment artifact.

On Tower the verified ApiService ring was `/home/app/.aspnet/DataProtection-Keys` under UID `1654`. Recheck the running container before stopping it. If the path or UID differs, reconcile the change before proceeding. Run the copy as a privileged operator with shell tracing disabled. The second read from the stopped container verifies the complete directory byte for byte without displaying key contents.

```sh
set -eu
umask 077
dc() { docker compose --env-file .env.Production -f docker-compose.yaml "$@"; }
cid=$(dc ps -q apiservice)
uid=$(docker exec "$cid" id -u)
gid=$(docker exec "$cid" id -g)
ring=$(docker exec "$cid" sh -c 'echo "$HOME/.aspnet/DataProtection-Keys"')
# Tower only. Confirm the active repository in startup logs too.
test "$ring" = /home/app/.aspnet/DataProtection-Keys
test "$uid" = 1654
dest=/srv/swdata/api-keys
mkdir -m 700 "$dest"
dc stop apiservice
docker cp "$cid:$ring/." "$dest/"
test -n "$(find "$dest" -type f -name 'key-*.xml' -size +0c -print -quit)"
verify=$(mktemp -d /srv/swdata/api-keys-check.XXXXXXXX)
trap 'rm -rf -- "$verify"' EXIT
docker cp "$cid:$ring/." "$verify/"
diff -qr "$verify" "$dest" >/dev/null
rm -rf -- "$verify"
trap - EXIT
chown -R "$uid:$gid" "$dest"
chmod -R go-rwx "$dest"
```

If any check fails, retain the stopped container and investigate before recreating it. Keep a protected backup of the verified copy. If there was never a ring or protected data, provision an empty private directory with the same ownership instead. Keep the application's Data Protection discriminator (normally derived from the content root) unchanged.

### Stage and enable

1. Copy [compose.api-keys.yaml](compose.api-keys.yaml) alongside the generated `docker-compose.yaml`. Set `API_KEY_DIRECTORY=/srv/swdata/api-keys` and `SUBMISSION_AUDIT_ENABLED=false` in the host's populated `.env.Production`. Keep the overlay in **every** subsequent deployment, including automated updates. On a host managing containers directly, mount that directory read-write at `/var/lib/swdata/keys` on ApiService only and set `DataProtection__KeyDirectory=/var/lib/swdata/keys`. Set `Settings__SubmissionAuditEnabled` identically on Frontend and ApiService.
2. Stage matching images with collection off. Apply migration `0027-create-chat-submissions` through the normal runner. Verify the existing BYOK key still works after recreation. Confirm the mount survives replacement. Production startup checks for an absolute, existing, writable directory when enabled. Only the operator can verify the storage is durable.

```sh
stack() { docker compose --env-file .env.Production -f docker-compose.yaml -f compose.api-keys.yaml "$@"; }
stack config --quiet
stack run --rm mongodb-migrations
stack up -d apiservice frontend
docker inspect --format '{{range .Mounts}}{{println .Source .Destination .RW}}{{end}}' "$(stack ps -q apiservice)"
```

3. Before enabling, review the abuse-investigation purpose, legitimate-interest assessment, notices, access restrictions, backups and retention with the operator. Set `SUBMISSION_AUDIT_ENABLED=true` in the host file and optionally `SUBMISSION_RETENTION_DAYS=30` (1–30, ApiService `Settings__SubmissionRetentionDays`, new records only). Drain traffic and run `stack config --quiet && stack up -d apiservice frontend`. Reload old browser sessions. Check both composers and Privacy, then verify synthetic guest and account messages can be exported after a restart and erased. An enabled API rejects older clients or a Frontend without the enabled notice. Failed audit writes or a conflicting TTL index block the turn with HTTP 503 under a five-second write budget.
4. To stop capture, set `SUBMISSION_AUDIT_ENABLED=false` and repeat the same deployment, retaining the mount and directory setting for BYOK and earlier exports. Erasure works without decryption. Lost keys make exports unreadable.

Expired records disappear from exports immediately. MongoDB deletes them asynchronously via the zero-second TTL index on `expiresAt`. The service ensures the index on first write. Monitor expired counts without retrieving documents and disable collection if the TTL monitor stops. Verify with `SubmissionKeysTests`, `SubmissionAuditTests`, `SubmittedTurnTests`, `GuestChatCookieTests` and `CopilotTraceTests` against synthetic data.
