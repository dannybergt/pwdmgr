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

## Accepted residual risks (as of the MVP)

- The vault's security is the user's passphrase: an attacker with the database can run an offline Argon2id search. The client enforces length ≥ 12 and a zxcvbn score ≥ 3 with the user's e-mail/name as inputs; nothing more is possible without a second factor.
- Global primary keys: a caller who already knows another tenant's vault/secret UUID can learn that it exists by getting 409 on reuse (UUIDv4, not guessable). Closing it needs composite primary keys.
- No MFA, no per-tenant storage quota, no HSM-backed pepper yet (ROADMAP).
- The compose stack is a development/evaluation configuration (self-signed certificate, seed admin) and must not be exposed to a network as is (OPERATIONS.md).
- **Bootstrap password in the environment (ADR-0010):** `BOOTSTRAP_ADMIN_PASSWORD` lives in `infra/compose/.env` (git-ignored) or the deploy's secret store until the first tenant exists; a lingering value after that point is inert (the empty-tenants guard makes it a no-op) but is still an operator finding — OPERATIONS.md's "first run" says to remove it.
- **Shared failure budget between login and password change:** `POST /auth/password` records its failures against the same per-account budget as `/auth/login` (`LoginThrottle`), so a hijacked session that repeatedly guesses the current password can lock the victim out of logging in for `Auth:LoginFailureWindow`. Accepted for this wave — the alternative (a second independent budget) adds another tunable without closing a materially different attack, since a hijacked session already has more direct paths to harm the account.
- **One-time password on the admin's clipboard/screen (ADR-0010 A6):** the initial and reset passwords are shown once in the browser response with no server-side re-read path; if the admin's screen or clipboard is itself compromised, that password is exposed. Mitigated by forced rotation on first use and by the reset endpoint healing a lost one-time password without psql. Replaced by e-mail invitations in a later wave.

## Reporting

Security reporting channels are not configured yet.

Before public release, define:

- Security contact.
- Vulnerability disclosure process.
- Supported versions.
- Patch SLA.
- CVE handling.

