# Ask and SP-4 submissions

## Scope and access

After the internal service check and rate limiter accept a complete user turn, ApiService writes the submitted text to `chat.submissions` before invoking the agent. An interrupted answer therefore leaves a record. A repeated submission ID under the same owner cannot refresh or overwrite a record. Returning page-tool results is a continuation. Drafts, rejected requests, imports, title generation, model answers, history, tool payloads, automatically supplied page context, IP addresses and credentials from request headers or settings are excluded. Anything typed into a message becomes part of its text. There is no backfill.

The [internal caller](../adr/017-internal-api-service-token.md) comes from the trusted Frontend. An account subject and a guest browser proof occupy separate hash namespaces. The guest proof is a digest of a random 256-bit Secure, HttpOnly, host-only cookie, refreshed for 31 days during guest visits. Only a second digest is stored. Treat the cookie and proof as secrets. Do not capture request bodies, cookies, identity headers or audit exports in diagnostics.

The [Privacy page](/src/StarWarsData.Frontend/Components/Pages/Privacy.razor) exports and erases only the current owner's audit via the internal `GET` and `DELETE /api/chat/submissions` actions. Profile export and account deletion also include account submissions. Guest messages remain separate on sign-in. Losing the cookie prevents recovery, and sharing the browser profile shares access. There is no public lookup, bulk export, agent access or admin viewer. Limit Mongo access to the service and authorised operators, exclude this collection from snapshots for developers and analytics, and keep backups within the disclosed retention window. Use [spec 046 metadata](../../specs/046-agent-answer-quality/evals.md) for answer quality.

## Before rollout

- Review the abuse investigation purpose, legitimate-interest assessment, notice and retention with the operator before enabling collection.
- Apply migration `0027-create-chat-submissions` using the normal migration runner. The service also ensures the identical TTL index on first write. A conflicting index, missing permission or failed write blocks that turn with HTTP 503 after a maximum five-second write budget. The Frontend and ApiService should roll out together. Older clients without an exact prompt boundary cannot submit while auditing is enabled.
- Set `API_KEY_DIRECTORY` in the deploy host environment to an absolute, private directory writable by the ApiService container user. The compose template requires it and mounts it only on ApiService. Preserve the existing ASP.NET Core Data Protection key ring there before replacing a container, including keys needed for BYOK. Protect the directory with host permissions and encrypted storage. Keep it separate from Mongo and retain the keys while protected rows exist. Lost keys make exports unreadable. Erasure works without decryption.
- Outside compose use `DataProtection:KeyDirectory` for a persistent ring or the platform Data Protection default for local development. Protection uses a dedicated purpose bound to owner, record ID, surface and UTC timestamps.

| Host setting | ApiService setting | Effect |
| --- | --- | --- |
| `SUBMISSION_AUDIT_ENABLED` | `Settings:SubmissionAuditEnabled` | Defaults to true. False stops new audit writes. Existing exports, deletion, expiry, history and telemetry operate independently. |
| `SUBMISSION_RETENTION_DAYS` | `Settings:SubmissionRetentionDays` | Defaults to 30. Startup rejects values outside 1–30. Applies only to new records. |

Expired records disappear from exports immediately. MongoDB deletes them asynchronously via the zero-second TTL index on `expiresAt`. Verify the TTL index and monitor expired counts without retrieving documents. Disable collection and investigate if the TTL monitor stops. Verify changes with `SubmissionAuditTests`, `SubmittedTurnTests`, `GuestChatCookieTests` and `CopilotTraceTests` against synthetic data.
