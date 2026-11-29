# Security Policy

`pwdmgr`/`Privora` is security-sensitive software. All security-impacting work requires review before release.

## Baseline

- No plaintext secrets in server-side logs, telemetry, database rows, queues or caches.
- No secret-reading backdoors for platform, global, tenant or support admins.
- All authentication credentials must be non-reversibly hashed or externally verified.
- Vault payloads and protected files must remain client-side encrypted.
- Recovery must use explicit multi-party cryptographic controls.

## Implemented controls (MVP, 2026-09-15)

| Area | Control | Where |
|---|---|---|
| Zero knowledge | Passphrase → Argon2id (m=64 MiB, t=3, p=4) → KEK → X25519 private key → vault key → per-version DEK; every blob AAD-bound (tenant, vault, user, secret, version, crypto version); server stores `bytea` only | ADR-0006, ADR-0009, `src/frontend/src/crypto` |
| Login | Argon2id verifier (same parameters), decoy verification for unknown accounts, opaque session token (SHA-256 stored), `HttpOnly; Secure; SameSite=Strict` session cookie, absolute 8 h TTL, immediate revocation, user/tenant status checked per request | ADR-0008 |
| Brute force | Per client+account 10/min, per client 30/min, per account 20 failures/15 min across clients, global Argon2 concurrency gate (503), per-user write token bucket (burst 60, refill 60/min — a steady 1 write/s never hits it, 80 in parallel do) | `LoginThrottle`, `Program.cs` |
| CSRF / headers | `SameSite=Strict` + same-origin check on unsafe methods; CSP `script-src 'self' 'wasm-unsafe-eval'`, nosniff, DENY, no-referrer, HSTS, `Cache-Control: no-store` on the API | `SameOriginMiddleware`, `web.security-headers.conf`, Traefik |
| Tenant isolation | EF global query filter on every tenant-scoped entity + composite `(tenant_id, id)` foreign keys + check constraints in the schema | ADR-0007, migration `IntegrityConstraints` |
| Input | Base64/length/enum validation at the boundary, malformed JSON → 400 without an error log in every environment (`ThrowOnBadRequest` off), 64 KiB payload limit (413), Kestrel body limit 256 KiB, KDF parameter floor/ceiling on client, server and database | endpoints, `KdfLimits`, `Program.cs` |
| Audit | `Pwdmgr.Audit.Auth` / `Pwdmgr.Audit.Vault` events with ids and client address only | `AuditLog` |
| Supply chain | Lockfiles, Dependabot (npm, NuGet, Actions, Docker, Compose), Actions pinned by commit SHA, `npm audit` / `dotnet list package --vulnerable` clean, gitleaks in pre-commit and CI | `.github/` |
| Onboarding (ADR-0010) | Tenant-internal `TenantAdmin` role grants no vault access; composed authorization policies (`SessionOnly` ⊂ default ⊂ `TenantAdmin`) force every `/api/v1` route except `/auth/login\|logout\|me\|password` and `/platform/info` through a pending-password-change check, proven by a route-enumeration test so a new route cannot silently opt out; admins cannot modify their own status/role; the last active `TenantAdmin` of a tenant cannot be disabled or demoted (checked under a per-tenant Postgres advisory lock in one transaction, closing the two-admins-demote-each-other race); one-time passwords (20 chars, 56-symbol unambiguous alphabet, ~116 bit) are server-generated (`RandomNumberGenerator`), returned exactly once in the response body, hashed behind the same Argon2 verifier gate as login, and never logged; a self password change revokes only the caller's other sessions; an admin reset and a disable revoke every session of that user (so re-enabling cannot revive a stolen one); the reset and the first-run bootstrap both create the credential with `must_change_password = true`; the bootstrap password must be ≥ 12 characters; a wrong current password on `POST /auth/password` is `400`, not `401`, so the client's "401 = session gone" handling cannot log a user out while they are correcting a typo. | `AuthPolicies`, `AdminUserEndpoints`, `AuthEndpoints.ChangePasswordAsync`, `TenantProvisioner`, `BootstrapSeeder` |
| Vault sharing | Authorization = membership row with a role (Owner/Editor/Viewer, ADR-0011), capability = wrapped key for the vault's current key version; one query definition (`VaultAccess`) behind every vault/secret route, never `users.role` — a tenant admin who is not a member gets 404; writes need Editor; member management needs Owner; a shared vault keeps ≥ 1 Owner; personal vaults answer 409 on a share attempt; `GET /users/lookup` is exact-match-only and rate-limited under the write bucket | ADR-0011, `VaultAccess`, `VaultMemberEndpoints`, `UserLookupEndpoints` |

## Accepted residual risks (as of the MVP)

- The vault's security is the user's passphrase: an attacker with the database can run an offline Argon2id search. The client enforces length ≥ 12 and a zxcvbn score ≥ 3 with the user's e-mail/name as inputs; nothing more is possible without a second factor.
- Global primary keys: a caller who already knows another tenant's vault/secret UUID can learn that it exists by getting 409 on reuse (UUIDv4, not guessable). Closing it needs composite primary keys.
- No MFA, no per-tenant storage quota, no HSM-backed pepper yet (ROADMAP).
- The compose stack is a development/evaluation configuration (self-signed certificate, seed admin) and must not be exposed to a network as is (OPERATIONS.md).
- **Bootstrap password in the environment (ADR-0010):** `BOOTSTRAP_ADMIN_PASSWORD` lives in `infra/compose/.env` (git-ignored) or the deploy's secret store until the first tenant exists; a lingering value after that point is inert (the empty-tenants guard makes it a no-op) but is still an operator finding — OPERATIONS.md's "first run" says to remove it.
- **Shared failure budget between login and password change:** `POST /auth/password` records its failures against the same per-account budget as `/auth/login` (`LoginThrottle`), so a hijacked session that repeatedly guesses the current password can lock the victim out of logging in for `Auth:LoginFailureWindow`. Accepted for this wave — the alternative (a second independent budget) adds another tunable without closing a materially different attack, since a hijacked session already has more direct paths to harm the account.
- **One-time password on the admin's clipboard/screen (ADR-0010 A6):** the initial and reset passwords are shown once in the browser response with no server-side re-read path; if the admin's screen or clipboard is itself compromised, that password is exposed. Mitigated by forced rotation on first use and by the reset endpoint healing a lost one-time password without psql. Replaced by e-mail invitations in a later wave.

## Accepted residual risks (vault sharing, ADR-0011)

- **No key rotation on member removal.** Removing (or leaving) a member deletes their `vault_members` row and their `wrapped_keys` rows, but does not rotate the vault key (`Vault.KeyVersion`). A removed member who cached the raw vault key client-side before removal could still decrypt ciphertext written after removal, if the database leaked. Lift: a rotation slice (wave B, #19) that bumps `KeyVersion` and re-wraps DEKs/the vault key for the remaining members.
- **A disabled sole owner leaves a vault ownerless until re-enabled.** The last-owner guard (409 on removing/demoting the only Owner) does not know about a user's `status`; disabling the sole owner of a shared vault (via the onboarding slice's admin `PATCH status`) is not caught, and nobody else can manage the vault until that user is re-enabled. Lift: ownership transfer (wave B) or teaching the guard about `UserStatus`.
- **Fingerprint comparison, not a signature, defends against response substitution.** `POST /users/lookup` is the first place a client trusts a server-provided public key; a compromised API could substitute an attacker's key in that one response. The only defence in this wave is the human comparing SHA-256 key fingerprints (web slice #14) — the recipient's own fingerprint is derived from their AAD-verified unlocked keyring, never from the wire record, but nothing stops a user from skipping the comparison. Lift: Ed25519 signing and pinning (wave D, #25).
- **`POST /users/lookup` is a probing surface**, deliberately the only read route that reveals whether another account exists in the tenant. Mitigated by exact (not prefix) case-insensitive match and the write rate-limit bucket (burst 60, refill 60/min per user), not eliminated — a member can still enumerate exact e-mail guesses slowly.
- **Shares arrive without an accept step.** An Owner who knows a colleague's e-mail can add them to a shared vault; the recipient sees it in their vault list on the next unlock with no invitation, no consent and no notice beyond the list entry (a "shared with you" hint at most). A vault can therefore be pushed onto a user, and a user cannot decline it other than by "Leave vault". Bounded by the tenant (lookup is tenant-scoped and rate-limited) and by the fact that the recipient gains, never loses, access — but the vault name and its secrets are a channel to push content or links at a colleague unasked ("IT support: reset your password" with a link as the secret). Lift: invitations with accept/decline (wave C).
- **The fingerprint comparison is a human step on a truncated value.** The rendered fingerprint is the first 16 bytes of SHA-256 over the public key (8 groups × 4 hex digits, `fingerprint.ts`); a user who compares only some groups, or none, is not stopped by the client. Second pre-image resistance of 128 bits is ample for this purpose; comparing only *k* groups leaves 16·k bits (two groups = 32 bits, brute-forceable in minutes), which is why the UI and the user guide say "all eight groups" — the residual is the human, not the hash. Lift: Ed25519 pinning removes the comparison from the sharing path (wave D, #25).
- **A removed member's unlocked key survives until lock.** Removal is enforced server-side immediately (`VaultAccess` → 404 on the next request), but the removed member's browser still holds the non-extractable vault `CryptoKey` in memory until they lock, reload, close the tab or the idle lock (`IDLE_LOCK_MS`, 10 min) fires — during that window they can decrypt ciphertext they already fetched. No server-side push exists to lock a client. Lift: with vault-key rotation (wave B, #19) the held key stops matching new data; a push channel is out of scope.
- **Client address behind an outer reverse proxy is configuration, not code.** The login throttle partitions by client address; behind an outer proxy that address is only right when `PWDMGR_TRUSTED_PROXIES` names exactly that proxy (Traefik trusts its `X-Forwarded-For`, the API walks the chain through known hops — `ForwardedHeadersTests`). Too broad a value (a network with clients in it) lets any client pick the address the throttle and the audit log see; the per-account budget stays independent of it. Lift: none planned — documented in OPERATIONS.md "Behind an outer reverse proxy" with the check that proves the value.
- **Members list shows e-mails to every member (ADR-0011):** `GET /vaults/{id}/members` returns e-mail + display name of all members to any member, Viewers included — collaboration needs to know who else can read a vault, and the e-mail is tenant-internal and reachable by exact lookup anyway. Open product question whether Viewers should see display names only; the change is a one-line projection if decided.

## Reporting

Security reporting channels are not configured yet.

Before public release, define:

- Security contact.
- Vulnerability disclosure process.
- Supported versions.
- Patch SLA.
- CVE handling.

