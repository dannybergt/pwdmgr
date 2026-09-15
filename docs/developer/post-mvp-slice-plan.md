# Post-MVP Slice Plan — wave A: onboarding without the dev seed, shared vaults

Status: **rev. 3, 2026-09-15 — Tor K passed: `critic` round 1 = ÜBERARBEITEN (6 Major, 11
Minor, all plan text, none architectural), all ten conditions worked in and marked `[K-n]`;
round 2 = ANNEHMEN MIT VORBEHALT (6 Minor text corrections R1–R6, worked in and marked `[R-n]`,
no further round required). Verdict recorded in STATE.md.** Continues [`mvp-slice-plan.md`](mvp-slice-plan.md)
(slices #1–#9, merged as `b96b089`); slice numbers and catalogue IDs continue at **#10** so
`docs/verification/zielkatalog.md` rows stay unique (`P10-…`). Product design source of truth
remains [`docs/architecture/product-plan.md`](../architecture/product-plan.md) (ADR-0005).

Housekeeping found on the way: `docs/developer/work-packages.md` lists **AP-015 = "Ciphertext-only
Secret CRUD"** (done in MVP slice #6); STATE.md's "AP-015 = onboarding" was a mislabel. This plan
assigns **AP-020 onboarding, AP-021 sharing, AP-022 lint gate** (added to `work-packages.md` in
the same docs commit as this plan).

## Goal

A tenant admin creates a second user without psql or the dev seed; that user signs in, replaces
the initial password, enrols a keyring; the first user shares a vault with them by wrapping the
vault key for their public key; the recipient reads a secret from it in a second browser — all
enforced server-side (role, membership, tenant), the server still only ever holding ciphertext
(ADR-0002). Provable on the compose stack by the `verifier` with two browser contexts.

## Non-goals (this wave — §2.5)

- E-mail invitations / SMTP (initial password shown once to the admin instead — ADR-0010).
- Platform-level roles and cross-tenant tenant management (plan §12 "global roles"): the first
  tenant comes from a first-run bootstrap; tenant #2 is a later wave.
- The full 12-role matrix, groups, collections/folders, ownership transfer, recovery keys:
  wave A ships **Owner / Editor / Viewer** on vault level only.
- Vault-key rotation on member removal (uses `Vault.KeyVersion`, exists in the schema) — wave B.
- Ed25519 signatures on public keys / pinning — fingerprint comparison instead (ADR-0009
  deferred this to "the sharing slice"; the sharing slice defers signatures once more, see
  assumption A5 and ADR-0011).
- Audit event **store** with hash chaining (AP-019): wave B; wave A keeps the `Pwdmgr.Audit.*`
  log lines and adds the new actions to them.
- MFA/TOTP, retention/purge, composite PKs, `/metrics`, NuGet lockfile/CodeQL: later waves.

## Findings that shape the cut (existence check, §2.5)

| Candidate (STATE.md) | What exists | What is missing | Verdict |
|---|---|---|---|
| (a) Onboarding | `DevelopmentSeeder` (Development only, `Seed:*`), `User.Status`, `LocalCredential` (PHC hash). **No role** on `User`, no admin endpoint, no password change, no first-run path outside Development. `SessionService.ResolveAsync` already joins `users` → role can ride along. | role + admin API + password change/reset + bootstrap | **wave A, #11 (+ #13 web)** |
| (b) Sharing | Crypto complete: `wrapKeyForPublicKey`/`unwrapKeyWithPrivateKey` with context `vault-key|tenant|vault|recipient|v1` (`keyring.ts`), `WrappedKey` per recipient, `Vault.Type` has `Shared`, `KeyVersion`. **Membership = wrapped-key row**, one definition (`VaultEndpoints.AccessibleVaults`, used by `VaultEndpoints.cs:30` and every secret route `SecretEndpoints.cs:46-47,202-206` — confirmed by the critic). No roles, no member endpoints, no public-key lookup; `POST /vaults` rejects `type != personal`; web client holds exactly one vault (`UnlockedState.vault`). | membership table with roles, member API, lookup, multi-vault client | **wave A, #12 (+ #14 web)** |
| (c) Audit chain | log lines only (`AuditLog.cs`), 5 call sites. Needs the admin role (#11) for its read endpoint and touches every endpoint file → conflicts with #11/#12 pfade. | table, chain, writer, read endpoint | wave B |
| (d) MFA | nothing; needs a session "MFA pending" state and the admin step-up concept. | all | wave C |
| (e) Frontend lint | `eslint` 10 installed, **no `eslint.config.*`**, `npm run lint` fails, CI does not run it. | config + 3 dev deps + CI step | **wave A, #10** |
| (f) NuGet lockfile/locked-mode, CodeQL | no `packages.lock.json`, no `RestorePackagesWithLockFile`, no CodeQL job | chore | wave B |
| (f) retention/purge, composite PKs, `/metrics` | Traefik answers 418 on `/metrics`; soft delete keeps versions forever; global PKs → 409 oracle (SECURITY.md residual) | — | waves C/D |

Order rationale: (a)+(b) are the two Phase-1 capabilities that turn the single-seed-user MVP
into a multi-user product and unblock everything after them (audit needs the admin role, MFA
needs an admin who can enforce it, extension/agent need a second real user to test against).
(e) is 30 minutes and every later frontend diff benefits. (c) is deliberately second: it
rewrites the same endpoint files that #11/#12 touch and its useful half (reading the chain)
needs the role from #11.

## Assumptions

| # | Assumption | Grade | Check |
|---|---|---|---|
| A1 | ADR-0009 wrapping is recipient-bound (`vault-key|tenant|vault|recipient|v1` AAD + both public keys in HKDF info) → sharing needs **no crypto change**, only a new recipient. | BELEGT (`keyring.ts` 156–184, `keyring.test.ts` frozen vector) | — |
| A2 | Login password (Argon2 verifier, server) and vault passphrase (KEK, client) are independent → password change/reset never touches the keyring. | BELEGT (ADR-0008 vs ADR-0006/0009; `LocalCredential` holds only the PHC hash) | — |
| A3 | `AccessibleVaults` is the only membership definition (vault list + every secret route). | BELEGT (`VaultEndpoints.cs:30`, `SecretEndpoints.cs:46-47,202-206`; critic re-checked) | — |
| A4 | Two backend slices in parallel worktrees each add an EF migration → `PwdmgrDbContextModelSnapshot.cs` conflicts on the second merge. | BELEGT — certain, not fragile (two migrations = two snapshot diffs) `[K-m3]` | Fixed merge order #11 → #12. #12 regenerates its migration after rebasing onto #11, in the SDK container with the `pwdmgr-nuget` volume and the `DesignTimeDbContextFactory` (ADR-0007): `dotnet ef migrations remove --project src/backend/Pwdmgr.Infrastructure --startup-project src/backend/Pwdmgr.Api` then `dotnet ef migrations add VaultMembers …` (timestamps ascending). `MigrationTests` prove up/down on the merged tree. |
| A5 | Fingerprint comparison (SHA-256 of the X25519 public key, shown to both parties) is an acceptable Phase-1 substitute for signed/pinned public keys. **Threat model `[K-3]`:** the ADR-0009 AAD binding protects the **stored** key (a DB swap breaks the victim's own unlock); it does **nothing** against a compromised API server that substitutes the public key **only in the `/users/lookup` response** to the sharer — the sharer would then wrap the vault key for the attacker's key and the server would hold that vault key in plaintext. The only defence against response substitution is the out-of-band fingerprint comparison, and it works only if the recipient's own fingerprint comes from the **unlocked keyring** (`UnlockedKeyring.publicKey`, verified by the AAD), never from the unverified wire record shown before unlock. | **FRAGIL** (residual, product-level) | `security-reviewer` opinion; verifier negative controls P14-04 (lookup-route substitution) and P14-04b (DB swap). Recorded in SECURITY.md residuals; lift trigger = Ed25519 signing + fingerprint pinning (wave D). Signatures do not solve first contact either (trust root/TOFU) — the fingerprint is the standard means. |
| A6 | Initial password shown once to the admin (no SMTP in Phase 1 lab) is acceptable to the product owner. Residual: the copy button puts it on the admin's clipboard; a lost password is healed by the reset endpoint (#11), not by psql. | PLAUSIBEL | One question to the operator at PR time; the alternative (invitation link) is an additive later slice. |
| A7 | Backfilling `vault_members` from existing `wrapped_keys` rows inside the migration is fine because no production data exists (rows: dev seed only). `dbergt/pwdmgr-api:main` is public, so a third party could have deployed it — no support commitment exists before the first release tag (ADR-0011 says so). | PLAUSIBEL | Deckel comment in the migration: "backfill inline — rows < 1k; move to a batched script before any production database exists (§9)". |

## Slices

| # | Slice | AP | Depends on | ADR |
|---|---|---|---|---|
| 10 | Frontend lint gate (eslint flat config + typescript-eslint + CI) | AP-022 | – | – |
| 11 | Onboarding API: tenant-admin role, first-run bootstrap, admin user management incl. password reset, password change with forced first change, composed authorization policies | AP-020 | – | 0010 |
| 12 | Sharing API: shared vaults, `vault_members` with roles, member add/role change/remove/leave, public-key lookup, role-enforced secret writes | AP-021 | – | 0011 |
| 13 | Web: forced password change + admin page (users list / create / disable / reset), router rework | AP-020 | 10, 11 | – |
| 14 | Web: fault-isolated multi-vault unlock, new shared vault, share dialog with fingerprint, members panel, role-aware controls | AP-021 | 10, 12 (e2e: 11) | – |

**Waves and branch topology `[K-6]`:**

- **Wave A** = #10 ∥ #11 ∥ #12, three worktrees off `main` (`feature/frontend-lint`,
  `feature/onboarding-api`, `feature/sharing-api`).
- **Integration:** after wave A, local branch `feature/wave-a` = `main` + #10 + #11 + #12 in that
  order; #12 is rebased onto #11 there and regenerates its migration (A4). Full backend + frontend
  test run on `feature/wave-a`.
- **Wave B** = #13 ∥ #14, two worktrees **off `feature/wave-a`** (`feature/web-onboarding`,
  `feature/web-sharing`); #14's e2e uses #11's admin API for setup, so both branches contain all
  of wave A.
- **PR stack:** #10 → `main`; #11 → #10's branch; #12 → #11's; #13 → #12's; #14 → #13's. Merge in
  that order on `FREIGABE`, squash each; after every squash the next PR gets `main` merged in,
  conflicts resolved by taking the branch side, then `git diff <pre-merge HEAD> --stat` must be
  empty (tree unchanged) before retarget + close/reopen for CI (recipe from the 2026-09-15 log and
  the stacked-PR memory). CI `e2e` on #13/#14 needs the full wave-A tree — guaranteed by the stack.
- Critical path #12 → #14 (~5 h); #11 → #13 (~4 h); #10 0.5 h.

**Pfade discipline `[K-7]`:** files touched by more than one wave-A slice, with the merge rule:

| File | Slices | Rule |
|---|---|---|
| `Persistence/Migrations/PwdmgrDbContextModelSnapshot.cs` | #11, #12 | #12 regenerates after rebase (A4) |
| `tests/backend/Pwdmgr.Infrastructure.Tests/MigrationTests.cs` | #11, #12 | #11 puts its cases in a new `UserRolesMigrationTests.cs`; #12 alone edits `MigrationTests.cs` (table list) |
| `SECURITY.md`, `DECISIONS.md`, `docs/verification/zielkatalog.md`, `CHANGELOG.md` | #11, #12 (and #13, #14) | additive sections per slice; union on merge |
| `src/frontend/src/api/{types.ts,endpoints.ts}`, `styles.css`, `docs/user/*` | #13, #14 | additive edits in different objects; union |

`Program.cs` belongs to #11 only — #12 registers its groups inside `VaultEndpoints.MapVaults()`;
`ApiFactory.cs` belongs to #11 only — #12's second user comes from the existing
`CreateAuthenticatedClientAsync(email)`. `src/backend/Pwdmgr.Application/Auth/*` (`ICurrentUser`,
`RequestContext`) belongs to #11 (role rides on `ICurrentUser`, not on claim lookups in endpoints).

### #10 Frontend lint gate `[unabhängig]` ⟨· R S V C⟩

- **Ziel:** `npm run lint` is a real gate: flat config, zero findings on `main`, CI fails on a
  seeded violation.
- **pfade:** `src/frontend/eslint.config.js` (new), `src/frontend/package.json`,
  `src/frontend/package-lock.json`, `.github/workflows/ci.yml` (frontend job: `npm run lint`
  before `npm test`), plus any `src/frontend/**` file the first run flags (expected: a handful of
  `no-unused-vars`/hooks findings — fix, do not disable).
- **Änderungen:** `@eslint/js` recommended + `typescript-eslint` `recommended` (not
  type-checked — keeps lint < 10 s; Deckel: switch to `recommendedTypeChecked` when the first
  bug slips through that it would have caught) + `eslint-plugin-react-hooks` (`exhaustive-deps`
  catches real bugs in the App's effects with cleanup). Ignores: `dist`, `coverage`,
  `*.tsbuildinfo`, `playwright-report`, `test-results`. `"lint": "eslint . --max-warnings 0"`.
  Dependency-Ladder: eslint is already installed; the three packages are its own ecosystem
  (MIT, actively released, Dependabot `frontend-minor-patch` group covers them — §10 check in
  the PR). Extension stays unlinted (Deckel: no bundler, two import-free files).
- **Test:** CI run green; local negative control: add `const unused = 1` → exit 1; actionlint on
  `ci.yml` before push.
- **Security:** three new devDependencies → `npm audit`, licence, maintenance in the PR (Tor S,
  A06). Nothing at runtime.
- **Risiko/Rollback:** lint noise on #13/#14 (they branch from `feature/wave-a`, so their diffs
  are linted). Rollback: revert; no runtime effect.
- **Zielkatalog:** P10-01 `npm run lint` exit 0 in `node:24-alpine` and in CI; NC seeded
  violation → exit 1 naming file:line. P10-02 CI `frontend` job shows the lint step before test.

### #11 Onboarding API `[unabhängig]` ⟨K R S V C⟩ + migration-reviewer + ops-reviewer

- **Ziel:** a tenant admin creates, lists, disables and password-resets users of **their own**
  tenant via the API; a new user must replace the initial password before touching any vault
  route — including admin routes; a fresh production database gets its first tenant + admin
  from a one-time bootstrap, not from the Development seed.
- **pfade:** `src/backend/Pwdmgr.Domain/Identity/User.cs` (+`TenantRole { User=1, TenantAdmin=2 }`,
  `Role`), `src/backend/Pwdmgr.Domain/Identity/LocalCredential.cs` (`MustChangePassword`),
  `src/backend/Pwdmgr.Application/Auth/{ICurrentTenant.cs (holds `ICurrentUser` today — extend there), RequestContext.cs}` (`Role`, `MustChangePassword`) `[R-3]`,
  `src/backend/Pwdmgr.Infrastructure/Persistence/Configurations/{User,LocalCredential}Configuration.cs`,
  `src/backend/Pwdmgr.Infrastructure/Persistence/Migrations/<ts>_UserRoles.cs` (+Designer, snapshot),
  `src/backend/Pwdmgr.Infrastructure/Auth/{TenantProvisioner.cs (new), DevelopmentSeeder.cs, BootstrapSeeder.cs (new), BootstrapOptions.cs (new), SeedOptions.cs, SessionService.cs}`, `src/backend/Pwdmgr.Api/Auth/LoginThrottle.cs` (reuse only — it lives in the Api project `[R-3]`),
  `src/backend/Pwdmgr.Infrastructure/DependencyInjection.cs`,
  `src/backend/Pwdmgr.Api/Auth/{AuthEndpoints.cs, SessionAuthenticationHandler.cs, AuthPolicies.cs (new), NoPendingChangeRequirement.cs (new)}`,
  `src/backend/Pwdmgr.Api/Admin/AdminUserEndpoints.cs` (new), `src/backend/Pwdmgr.Api/Program.cs`,
  `src/backend/Pwdmgr.Api/appsettings.json`,
  `tests/backend/Pwdmgr.Api.Tests/{ApiFactory.cs, AdminUserTests.cs (new), PasswordChangeTests.cs (new), AuthorizationPolicyTests.cs (new), AuthEndpointTests.cs}`,
  `tests/backend/Pwdmgr.Infrastructure.Tests/{UserRolesMigrationTests.cs (new), BootstrapTests.cs (new)}`,
  `infra/compose/.env.example` (commented `BOOTSTRAP_*`), `infra/compose/compose.yaml` (env pass-through), `OPERATIONS.md` (first run), `docs/admin/*`, `SECURITY.md`, `docs/verification/zielkatalog.md`, `docs/adr/0010-*.md`, `DECISIONS.md`, `CHANGELOG.md`.
- **Änderungen:**
  - **Migration `UserRoles` (expand only):** `users.role int NOT NULL DEFAULT 1` +
    `ck_users_role IN (1,2)`; `local_credentials.must_change_password boolean NOT NULL DEFAULT false`.
    No contract step needed. Down drops both columns — role and flag data lost, acceptable
    pre-release, stated in the migration comment.
  - **Role in the session:** `ResolveAsync` already joins `users`; select `Role` and left-join
    `local_credentials.must_change_password` (LDAP users later: null → false). One query as
    before. `ICurrentUser` gains `Role`, `MustChangePassword`. Handler adds claims
    `ClaimTypes.Role` (`TenantAdmin`/`User`) and `pwd_change_required`. `/auth/me` gains `role`,
    `mustChangePassword`.
  - **Composed authorization policies `[K-1]` (`AuthPolicies.cs`):** `NoPendingChangeRequirement`
    (own `IAuthorizationRequirement` + handler: succeeds when the `pwd_change_required` claim is
    absent). Three builders that **build on each other**, because ASP.NET applies the default
    policy only to `RequireAuthorization()` without arguments — a named policy does **not**
    inherit it: `SessionOnly` = authenticated; `Default` = `SessionOnly` + `NoPendingChange`;
    `TenantAdmin` = `Default` + `RequireRole("TenantAdmin")`. Existing groups keep their bare
    `RequireAuthorization()` (`VaultEndpoints.cs:19`, `KeyringEndpoints.cs:136`,
    `SecretEndpoints.cs:35,39`) → they get the forced-change check for free; `/auth/me` and
    `/auth/password` use `SessionOnly`; `/auth/logout` stays `AllowAnonymous` (idempotent cookie
    clearing). So a user with a pending change gets **403** on every vault/keyring/secret/admin
    route by construction (the bootstrap admin cannot manage users before rotating the env
    password). `HandleForbiddenAsync` → 403 with the ProblemDetails body from `UseStatusCodePages`.
    **`AuthorizationPolicyTests`** enumerates `EndpointDataSource`, resolves each route's
    effective policy through `IAuthorizationPolicyProvider` + `AuthorizationPolicy.CombineAsync`
    (a bare `RequireAuthorization()` has an empty policy name and must resolve to the default
    policy, not be skipped) and asserts every `/api/v1` route carries `NoPendingChangeRequirement`
    except exactly `/auth/login`, `/auth/logout`, `/auth/me`, `/auth/password`, `/platform/info`
    — a new route that opts out fails the build.
  - **`POST /auth/password`** `{currentPassword, newPassword}` (`SessionOnly`, write bucket):
    verify inside `LoginThrottle.TryEnterVerifierGate` (same 64 MiB Argon2 guard as login);
    wrong current password → **400 `ValidationProblem {currentPassword: ["incorrect"]}`** in the
    same latency class — **not 401**, because the client's `onUnauthorized` treats every 401
    outside `/auth/login` as "session gone" and logs out (`client.ts:32-36`) `[K-2]`. The
    throttle needs tenant slug + e-mail, which the session principal does not carry → load them
    like `MeAsync` does (users ⋈ tenants) and call `IsAccountOpen` **before** the verifier;
    failures go through `LoginThrottle.RecordFailureAsync(tenantSlug, email)` so a hijacked
    session cannot run 60 Argon2 guesses per minute against the current password `[K-9, R-4]`.
    Residual: the failure budget is shared with login — a hijacked session can lock the
    victim's login for `LoginFailureWindow` (SECURITY.md). Success: hash
    new, clear flag, **revoke every other session of the user** (`ExecuteUpdate` on `sessions`),
    audit `password_changed`. Rules server-side: length 12..1024, ≠ current.
  - **`/admin/users`** (`TenantAdmin`, write bucket): `GET` list (id, email, displayName,
    role, status, createdAt, hasKeyring); `POST {email, displayName, role}` → server generates
    the initial password with `RandomNumberGenerator.GetString(alphabet, 20)` (stdlib, .NET ≥ 8;
    alphabet = 56 unambiguous chars, no `0O1lI`, → 116 bit `[K-9/m11]`), creates user +
    credential with `must_change_password = true`, returns it **once** in the 201 body (never
    logged; `no-store` already set by middleware); Argon2 hash runs inside the verifier gate.
    Duplicate e-mail (citext) → 409. `PATCH /admin/users/{id}` `{status?: "active"|"disabled",
    role?: "user"|"tenantAdmin"}` — status limited to these two values (`Locked`,
    `PendingDeletion` are not admin-settable) `[K-9/m6]`; **own id → 409**; disabling or
    demoting **another** admin runs inside `db.Database.BeginTransactionAsync()`:
    `SELECT pg_advisory_xact_lock(hashtext({tenantId.ToString()}))` (`hashtext` takes text, not
    uuid `[R-1]`), then the count of other active `TenantAdmin`s and the update in the **same**
    transaction; 409 unless ≥ 1 other active admin remains — closes the two-admins-demote-
    each-other race `[K-9/m4]`. (No `EnableRetryOnFailure` is configured, so an explicit
    transaction is fine.) **`POST /admin/users/{id}/password-reset`** `[K-5]`: new one-time
    password (same generator), `must_change_password = true`, **all** sessions of that user
    revoked, audit `password_reset`, own id → 409, disabled user → 409 (enable first). Same code
    path as create; keyring untouched (A2) — the user's vaults survive a login-password reset.
    Tenant always from the session (`ICurrentTenant`); the query filter makes foreign ids 404.
    Session revocation rule: self password change → other sessions; admin reset → all sessions;
    admin status/role change → none (both are re-read per request in `ResolveAsync`, so the
    effect is immediate anyway).
  - **`TenantProvisioner`** (Infrastructure): `CreateTenantAsync`, `CreateLocalUserAsync(tenant,
    email, name, role, password, mustChange)` — used by `DevelopmentSeeder` (dev: admin role,
    no forced change so the e2e golden path and `E2E_PASSWORD` stay as they are), by the new
    `BootstrapSeeder` and by the admin endpoint. Seeder additionally promotes an existing
    seed admin to `TenantAdmin` (idempotent update, needed for existing dev volumes).
  - **`BootstrapSeeder`** (`Bootstrap:Enabled/TenantSlug/TenantDisplayName/AdminEmail/AdminPassword`):
    runs in **any** environment on startup **only while `tenants` is empty**; creates the tenant
    and one `TenantAdmin` with `must_change_password = true`; logs slug only. Order in
    `InitializeDatabaseAsync`: migrate → bootstrap → seed; the seed is skipped when the bootstrap
    created a tenant in this start (logged), so a Development stack with both enabled is
    deterministic `[K-9/m7]`. OPERATIONS.md "first run": (1) run the migration as the deploy
    step **before** the first start (or `Database:MigrateOnStartup=true` for the compose stack) —
    otherwise the bootstrap queries a missing `tenants` table and the process dies; (2) start with
    `BOOTSTRAP_*` set; (3) sign in as the admin, change the password (forced), enrol the keyring,
    open the admin page; (4) remove the `BOOTSTRAP_*` values (inert once a tenant exists, but a
    lingering password in an env file is a finding).
- **Test (xUnit, real Postgres):** admin creates user → 201 with a 20-char password from the
  alphabet, second create same e-mail (other case) → 409; the created user logs in → `/auth/me`
  shows `mustChangePassword`, `GET /vaults` → **403**, `PUT /me/keyring` → 403, `GET /admin/users`
  as a pending-change admin → 403, `POST /auth/password` wrong current → 400 (+ failure recorded:
  N wrong attempts → 429 like login), correct → 204, then `GET /vaults` → 200, old password →
  401 on login, a second pre-existing session of that user → 401 (revoked), current one → 200;
  non-admin → `/admin/users` 403; admin PATCH own id → 409; PATCH status `locked` → 400; demote
  the only other admin → 200, then demote the last one → 409; PATCH foreign-tenant id → 404;
  reset: 200 with new password, the user's sessions all 401, old password 401, new password →
  login with pending change; reset on own id → 409; `AuthorizationPolicyTests` (route
  enumeration); `BootstrapTests`: empty DB + options → tenant + admin (flag true); second start
  no-op; DB with a tenant + options → no-op and no log of the password; bootstrap + seed both
  enabled → exactly one tenant; `UserRolesMigrationTests` up/down through `UserRoles`, default
  role 1 for pre-existing rows. `ApiFactory` fixture user becomes `TenantAdmin` (existing tests
  unaffected — no route was admin-only before).
- **Security (§6):** new privileged surface → `security-reviewer` mandatory. Enumeration: the
  admin list is tenant-internal by design; the create endpoint's 409 reveals only same-tenant
  e-mails to an admin. Initial password: entropy ≥ 100 bit, one-time in the response body,
  never in logs (verifier grep), forced rotation. Argon2 memory: all new hash/verify paths
  sit behind the verifier gate (remote-OOM lesson from slice #4). CSRF: same-origin middleware
  covers the new unsafe routes. Audit lines: `user_created`, `user_status_changed`,
  `user_role_changed`, `password_changed`, `password_reset` — ids only.
- **Risiken:** A4 snapshot conflict (procedure above). Forced-change bypass through a named
  policy — closed by composition + enumeration test. Env password lingering — documented.
- **Rollback:** revert PR; `UserRoles` Down. Pre-#11 code reads neither column. Sessions of
  changed users stay valid (token scheme unchanged).
- **Zielkatalog (P11-…):** 01 xUnit green incl. new classes; 02 bootstrap on an **emptied**
  compose DB — this host cannot remove the volume (destructive guard), so the recipe is
  `TRUNCATE tenants CASCADE` via psql on the dev DB `[K-9/m8]` — with `SEED_ENABLED=false`,
  `BOOTSTRAP_*` set: tenant + admin created, second start no-op, logs contain slug but not the
  password (grep); 03 admin creates a user via curl → 201 with password, psql
  `must_change_password=t`, `password_hash` PHC, logs 0 hits for the password; 04 forced change
  is real: new user `GET /vaults` → 403, `POST /auth/password` wrong current → 400 (session still
  valid: `/auth/me` 200), correct → 204, then 200; old password → 401; **the other session of
  that user is 401 after the change**; 05 non-admin → 403 on `/admin/users`, admin self-PATCH →
  409, pending-change admin → 403 on `/admin/users`; 06 foreign tenant admin never sees the
  user (list) and PATCH → 404; 07 seeded dev admin has role 2 after restart on the existing
  volume; 08 reset: user's live browser session is 401 after the admin reset, new password →
  forced change again, keyring and vault still unlockable afterwards.

### #12 Sharing API `[unabhängig bis auf einen Test, R-2]` ⟨K R S V C⟩ + migration-reviewer

- **Ziel:** a vault owner grants another user of the same tenant access to a **shared** vault
  by posting a vault key wrapped for that user's public key; the server records role +
  membership, enforces Owner/Editor/Viewer on every route, and still stores only blobs.
- **pfade:** `src/backend/Pwdmgr.Domain/Vaults/{VaultMember.cs (new), VaultRole.cs (new), Vault.cs}`,
  `src/backend/Pwdmgr.Infrastructure/Persistence/{PwdmgrDbContext.cs, Configurations/VaultMemberConfiguration.cs (new), Migrations/<ts>_VaultMembers.cs (+Designer, snapshot)}`,
  `src/backend/Pwdmgr.Api/Vaults/{VaultEndpoints.cs, VaultMemberEndpoints.cs (new), UserLookupEndpoints.cs (new), VaultAccess.cs (new — the shared membership query + role check)}`,
  `src/backend/Pwdmgr.Api/Secrets/SecretEndpoints.cs`,
  `tests/backend/Pwdmgr.Api.Tests/{SharingTests.cs (new), KeyringAndVaultTests.cs, SecretTests.cs}`,
  `tests/backend/Pwdmgr.Infrastructure.Tests/{MigrationTests.cs, CryptoConstraintTests.cs}`,
  `SECURITY.md` (residuals), `docs/verification/zielkatalog.md`, `docs/adr/0011-*.md`, `DECISIONS.md`, `CHANGELOG.md`.
  **Not** `Program.cs` (groups mapped from `MapVaults()`), **not** `ApiFactory.cs`.
- **Änderungen:**
  - **Entity `VaultMember : TenantScopedEntity`** `{VaultId, UserId, Role, GrantedBy}`; enum
    `VaultRole { Owner = 1, Editor = 2, Viewer = 3 }` with the comment "**lower value = more
    rights**; `role <= required` means 'at least'" `[K-9/m9]`; unique `(tenant_id, vault_id,
    user_id)`; composite FKs to `vaults(tenant_id,id)` and `users(tenant_id,id)` (ADR-0007
    convention, cascade); `ck_vault_members_role IN (1,2,3)`.
  - **Migration `VaultMembers` (expand + inline backfill, A7) `[K-8]`:** `CreateTable`,
    `CreateIndex` (unique), **then** `migrationBuilder.Sql`:
    ```sql
    INSERT INTO vault_members (id, tenant_id, vault_id, user_id, role, granted_by, created_at, updated_at)
    SELECT DISTINCT ON (wk.tenant_id, wk.resource_id, wk.recipient_id)
           gen_random_uuid(), wk.tenant_id, wk.resource_id, wk.recipient_id, 1, wk.recipient_id, now(), NULL
    FROM wrapped_keys wk
    WHERE wk.resource_type = 1 AND wk.recipient_type = 1
    ON CONFLICT (tenant_id, vault_id, user_id) DO NOTHING;
    ```
    (`WrappedKeyResourceType.Vault = 1`, `recipient_type = 1` = user — enums in
    `Domain/Crypto/WrappedKey.cs`, check constraint `ck_wrapped_keys_types` in
    `WrappedKeyConfiguration.cs:40` (makes the WHERE redundant but explicit) `[R-3]`; `updated_at`
    is inserted as **NULL** — the entity contract is "null until the first change" `[R-6]`;
    `granted_by` is a composite FK to `users(tenant_id, id)`, no cascade; `DISTINCT ON` because a recipient may hold several key
    versions; `id`/`created_at` are `NOT NULL` without DB default.) "Idempotent" means: the
    backfill tolerates rows already present; re-running the migration itself is prevented by the
    EF history table. Down drops the table; pre-#12 code falls back to "wrapped key = member",
    which is exactly the backfill source, so a rollback loses only roles, never access.
  - **Access model (`VaultAccess.cs`):** membership row = **authorization** (role), wrapped key
    for the vault's current `KeyVersion` = **capability**. `AccessibleVaults(user, atLeast)` =
    `vault_members(user, role <= atLeast) ⋈ vaults(active) ⋈ wrapped_keys(recipient=user,
    key_version = vault.key_version)`. `VaultDto` gains `role`. A member without a wrapped key
    (should not exist; both are written in one transaction) is invisible, same as today.
    Nothing in `VaultAccess` looks at `users.role` — a `TenantAdmin` who is not a member gets 404.
  - **`POST /vaults`** accepts `type: "shared"` (creator → Owner member + own wrapped key, as
    for personal); personal unchanged but also gets its Owner row.
  - **`GET /vaults/{id}/members`** (any member): `{userId, email, displayName, role}` — every
    member sees who else has access (collaboration needs it; open product question whether
    Viewers should see e-mails, noted in the PR).
    **`POST /vaults/{id}/members`** `{userId, role, wrappedVaultKey}` (Owner; vault type
    Shared — personal → 409 "personal vaults cannot be shared", plan §42; recipient ≠ caller;
    recipient active with keyring, same tenant, else 404; role ∈ {Owner, Editor, Viewer};
    wrapped key validated by form like `CreateVaultRequest`; duplicate → 409). Writes member +
    `wrapped_keys(key_version = vault.KeyVersion)` in one `SaveChanges`.
    **`PATCH /vaults/{id}/members/{userId}`** `{role}` (Owner; no re-wrap needed — the key is
    already theirs; demoting the last Owner → 409) `[K-fehlt]`.
    **`DELETE /vaults/{id}/members/{userId}`** (Owner, **or the member themselves** leaving a
    shared vault `[K-fehlt]`; removing/leaving as the **last Owner** → 409 — a shared vault must
    never depend on nobody; §42): deletes the member row and every wrapped key of that recipient
    for the vault. **No key rotation** (Deckel, SECURITY.md residual: "a removed member who
    cached the vault key could read future ciphertext if the database leaked; lift = rotation
    slice using `KeyVersion`"). Residual: a disabled sole Owner (via #11 `PATCH status`) is not
    caught by the last-owner rule — re-enabling restores access; ownership transfer is wave B.
  - **`GET /users/lookup?email=`** (authenticated, exact citext match inside the tenant,
    only active users **with a keyring**, else 404): `{userId, email, displayName, publicKey}`.
    Under the per-user write token bucket to bound probing (it is the only read that reveals
    another account).
  - **Secrets:** `FindAccessibleAsync(…, atLeast: Editor)` for POST/DELETE/new version → a
    Viewer gets **403** (they are a member, existence is known); list/latest need Viewer.
    Cross-tenant stays 404.
- **Test (xUnit):** owner creates shared vault, looks up bob (second user via
  `CreateAuthenticatedClientAsync("bob@…")` + keyring), posts member (Editor) → bob's
  `GET /vaults` contains the vault with `role: editor` and **his** wrapped key, alice's list
  still shows hers; bob POST secret → 201; viewer (carol) POST → **403**, GET list/latest →
  200; PATCH carol → editor → her POST 201; non-member → 404 on every route; share a personal
  vault → 409; recipient without keyring → lookup 404; recipient in another tenant → 404; self
  as recipient → 400; bob leaves → his list is empty and no `wrapped_keys` row for him; owner
  removes carol → same; remove/demote the last owner → 409; lookup with a prefix (`ali`) → 404 (exact only); DB: unique + FK + check violations
  (`CryptoConstraintTests`, incl. "member row without user/vault impossible");
  `MigrationTests`: insert a vault + two wrapped-key versions at `IntegrityConstraints`, migrate
  to `VaultMembers` → exactly one Owner row; down → table gone, wrapped keys intact.
  **Deferred to the `feature/wave-a` integration step `[R-2]`:** "tenant admin who is not a
  member → 404" needs `TenantRole.TenantAdmin` from #11, which does not exist in the #12
  worktree off `main`; it is added to `SharingTests` after the rebase onto #11 (P12-07).
- **Security (§6):** IDOR is the whole point — every member/secret route resolves through
  `VaultAccess` (one definition, A3) and the tenant filter; the reviewer checks that no route
  bypasses it. Server never sees a vault key (it validates length/base64 only, as today).
  Removed-member residual, disabled-sole-owner residual and A5 fingerprint residual go into
  SECURITY.md. Admins get **no** vault access from their role (plan §25).
- **Risiken:** A4 snapshot conflict (merge second, regenerate). Backfill must run before the
  new `AccessibleVaults` is live — same migration, same deploy. Membership/wrapped-key split
  could drift → both written in one transaction + constraint test.
- **Rollback:** revert PR; `VaultMembers` Down. Shared vaults created meanwhile remain
  readable by their key holders under the old rule (wrapped key = member).
- **Zielkatalog (P12-…):** 01 xUnit green incl. `SharingTests`; 02 curl chain alice: shared
  vault → lookup bob → wrap (Node script with `keyring.ts`, as the P6 marker test) → POST member
  → bob lists the vault with role; 03 viewer POST secret → 403 while GET → 200; PATCH to editor
  → 201; non-member → 404; 04 psql: `vault_members` has role ints only, `wrapped_keys` still
  `bytea`, the vault key bytes (from the Node script) appear 0× in `pg_dump`, API logs, Traefik
  logs; 05 remove → bob 404 on the vault, his wrapped-key row gone; bob leaves on his own →
  same; last-owner removal → 409; 06 personal vault share → 409; 07 tenant admin who is not a
  member → 404 on the vault (no admin backdoor); 08 migration backfill observed on the existing
  dev volume: seed admin's personal vault has an Owner row after restart; down/up on a DB copy
  (P2-05 recipe).

### #13 Web: forced password change + admin page `[hängt an #10, #11]` ⟨· R S V C⟩

- **Ziel:** the new server flows are usable in the browser: a user with a pending change is
  routed to a password screen before anything else; a tenant admin has an "Admin" page —
  reachable after login **without** unlocking a vault — to create, list, disable/enable and
  reset users, and sees a one-time password exactly once.
- **Router rework `[K-10]` — reading A:** today `App.tsx:60-67` forces exactly three targets
  (`/login` | `/unlock` | `/vault`). New state machine: `me == null → /login`;
  `me.mustChangePassword → /password` (only target); otherwise `/admin` is allowed for
  `role === "TenantAdmin"` regardless of unlock state, and the remaining targets stay
  `/unlock` (locked) | `/vault` (unlocked); the render branch becomes route-dependent, using
  the existing `navigate`/`replaceState` pattern and `normalise()` in `router.ts`. An admin
  therefore needs no keyring to administer; `/admin` for a non-admin redirects to the
  unlock/vault target **client-side from `me.role`, without an API call** (no error flash; the
  server answers 403 anyway if forged) `[R-mehrdeutig]`.
- **pfade:** `src/frontend/src/api/{types.ts, endpoints.ts}`, `src/frontend/src/app/router.ts`
  (`/password`, `/admin`), `src/frontend/src/App.tsx`, `src/frontend/src/App.test.tsx` (new, if
  absent), `src/frontend/src/pages/{ChangePasswordPage.tsx (new), ChangePasswordPage.test.tsx (new), AdminPage.tsx (new), AdminPage.test.tsx (new), VaultPage.tsx (nav link only), UnlockPage.tsx (nav link only)}`,
  `src/frontend/src/app/{passphrasePolicy.ts (reuse `passphraseProblem` with the user's e-mail/name as inputs `[R-3]`), adminFlow.ts (new)}`,
  `src/frontend/src/styles.css`, `src/frontend/e2e/onboarding.spec.ts` (new), `docs/user/*`, `docs/admin/*`, `docs/verification/zielkatalog.md`, `CHANGELOG.md`.
- **Änderungen:** `Me` gains `role`, `mustChangePassword`; `ChangePasswordPage` (current, new,
  repeat; client-side zxcvbn score ≥ 3 reusing the passphrase policy — server enforces length;
  `autocomplete="current-password"/"new-password"`); a 400 from the server ("incorrect current
  password") renders inline and keeps the session `[K-2]`; on success `auth.me()` again →
  unlock. `AdminPage`: table of users, create form, result panel showing the one-time password
  once with a copy button and the notice "shown once — the user must change it at first
  sign-in"; disable/enable and "Reset password" buttons (reset shows the same one-time panel);
  own row has no buttons (server says 409 anyway). No storage of the password anywhere (state
  only; cleared on navigation and on "Done").
- **Test:** Vitest: password page — mismatch, too short, weak (e-mail as input) → no request;
  **wrong current password → server 400 → error text shown, no logout, no navigation**;
  success → `/auth/password` called once and the form is cleared; admin page — link hidden for
  role User, one-time password rendered once and gone after "Done", reset flow shows a new
  one, `localStorage`/`sessionStorage` spies untouched (pattern from `vaultSession.test.ts`);
  router — pending change forces `/password` even when `/vault` is requested; admin reaches
  `/admin` while locked. Playwright `onboarding.spec.ts` (unique e-mail per run,
  `bob+<timestamp>@…`, because the compose volume persists `[K-9/m10]`): admin (seed) creates
  bob in the UI → copy password → new context: bob signs in → forced change (one wrong attempt
  first: stays on the page) → unlock screen (enrol) → console clean; the route interceptor
  asserts the one-time password appears in exactly one response body and in no request except
  `/auth/login` and `/auth/password`.
- **Security:** no `dangerouslySetInnerHTML`; passwords in component state only; CSP
  unchanged. Client checks are UX — every rule exists server-side in #11 (tested there).
- **Risiken/Rollback:** revert; server APIs stay usable via curl.
- **Zielkatalog (P13-…):** 01 Vitest green with the new component tests; 02 Playwright
  onboarding path 1 passed against the compose stack; 03 forced-change screen cannot be
  skipped by URL (`/unlock`, `/vault`, `/admin` with a pending change → redirected, API 403
  observed); 04 one-time password never persisted (storage empty, DOM after "Done" has no
  password); 05 non-admin typing `/admin` sees no data (API 403, redirect, no error loop);
  06 wrong current password on the change page → inline error, still signed in.

### #14 Web: shared vaults `[hängt an #10, #12; e2e an #11]` ⟨· R S V C⟩

- **Ziel:** a user unlocks **all** their vaults with one passphrase, a single unreadable vault
  never locks them out of the others, creates a shared vault, shares it with a colleague by
  e-mail after comparing key fingerprints, sees members, changes a role, removes one; a Viewer
  sees no write controls (and the server would refuse anyway).
- **pfade:** `src/frontend/src/session/{vaultSession.ts, vaultSession.test.ts}` (`vaults[]`,
  `activeVaultId`, role, status, `wrappedVaultKey` kept in memory for re-wrapping),
  `src/frontend/src/app/{unlockFlow.ts, unlockFlow.test.ts, shareFlow.ts (new), shareFlow.test.ts (new), secretFlow.ts}`,
  `src/frontend/src/crypto/{fingerprint.ts (new), fingerprint.test.ts (new), index.ts}`,
  `src/frontend/src/api/{types.ts, endpoints.ts}`, `src/frontend/src/pages/{VaultPage.tsx, VaultPage.test.tsx (new), SharePanel.tsx (new), SharePanel.test.tsx (new)}`,
  `src/frontend/src/styles.css`, `src/frontend/e2e/sharing.spec.ts` (new), `docs/user/*`, `docs/verification/zielkatalog.md`, `CHANGELOG.md`.
- **Änderungen:**
  - **Fault-isolated unlock `[K-4]`:** `unlockWithPassphrase` first opens the **keyring** — only
    a keyring failure is "wrong passphrase". Then `Promise.allSettled` over every vault in the
    list; `UnlockedVault { …, status: "open" | "unreadable", role, wrappedVaultKey }`. An
    unreadable vault (corrupt blob, key-version drift, a malicious member grant) is listed
    greyed with "cannot be opened on this device" and never blocks the others — a single
    poisoned wrapped key must not be a denial of service against the personal vault. Edge
    rules `[R-5]`: no vault with `type = personal` in the list (empty list as today, or a
    failed enrolment step 2 followed by a share) → create one as `unlockFlow.ts:72-77` does
    now; **all** vaults unreadable → vault page with the notice, **no** passphrase error (the
    keyring opened).
  - `VaultPage` gets a vault selector + "New shared vault" (name → `createSharedVault`: random
    key, wrap for own public key, `type: "shared"`).
  - **Fingerprints (`fingerprint.ts`):** SHA-256 of the 32-byte raw X25519 public key via
    WebCrypto, rendered as 8 groups of 4 hex. The user's **own** fingerprint is computed
    **only** from `UnlockedKeyring.publicKey` after a successful unlock (AAD-verified) and is
    shown on the vault page header — **never** on the unlock page from the wire record, which
    a malicious server could shape to match a substituted key `[K-3]`.
  - `SharePanel` (Owner only): e-mail → `users.lookup` → shows recipient name + fingerprint
    with the instruction "compare with the fingerprint on their vault page before sharing" →
    role select → `wrapKeyForPublicKey(rawVaultKey, recipientPublicKey, vaultKeyContext(tenant,
    vault, recipientUserId))` → POST. `rawVaultKey` comes from unwrapping the owner's own
    `wrappedVaultKey` (kept in `UnlockedVault`) with `unwrapKeyWithPrivateKey` because the held
    key is non-extractable — the ADR-0009 "negative consequence"; wiped after use. Members
    list with role select (PATCH) and remove; "Leave vault" for non-owners. Viewer: no
    create/delete/share controls rendered.
- **Test:** Vitest: `fingerprint` KAT (frozen vector); `shareFlow`: request body contains the
  wrapped blob (≥ 92 B) and **not** the raw key bytes (base64 of the raw key absent); wrong
  recipient key length → `KeyringError` before any request; `unlockFlow`: one vault with a
  garbage blob → others open, that one `unreadable`, no passphrase error; keyring garbage →
  passphrase error; `vaultSession`: lock clears all vaults and blobs; `VaultPage` role-based
  controls. Playwright `sharing.spec.ts` (unique e-mails per run): setup via API request context
  (admin creates bob, bob changes password — #11 only), alice enrols → new shared vault → share
  with bob (fingerprint visible) → marker secret; bob in a second context: sign in → enrol →
  unlock → the shared vault is selectable → marker readable; bob as Viewer sees no "New secret"
  form; interceptor: no request carries the marker or the passphrases; alice removes bob → bob's
  reload shows the vault gone.
- **Security:** the share dialog is the first place a **server-provided public key** is
  trusted → fingerprint display from the right source (A5) + the ADR-0009 AAD binding on the
  recipient side; `docs/user/` explains the comparison. No new storage; CSP unchanged; role UI
  is cosmetic, enforcement is #12.
- **Risiken:** UI state growth (multi-vault) in a one-file page — keep `SharePanel` separate;
  e2e with two contexts and API setup is the most fragile test in the repo → compose-network
  recipe from TESTING.md, not `--network host`.
- **Rollback:** revert; single-vault client works against the #12 API (it lists the first
  vault only).
- **Zielkatalog (P14-…):** 01 Vitest green incl. fingerprint KAT and the unreadable-vault case;
  02 Playwright sharing spec 1 passed on the compose stack with two contexts; 03 marker
  plaintext and both passphrases 0× on the wire, in `pg_dump`, API and Traefik logs (P7-03
  recipe); **04 negative control A5 — response substitution:** a Playwright route on
  `/users/lookup` swaps the public key → alice's dialog shows a fingerprint that differs from
  the one on bob's vault page; if she shares anyway, bob's next unlock lists that vault as
  **unreadable** while his personal vault opens normally `[K-3, K-4]`; **04b — DB swap:** psql
  swaps bob's `public_key` → bob's keyring unlock fails with the keyring error (AAD), personal
  and shared vaults untouched after restoring the row; 05 viewer context: no write controls,
  and a forged `POST /vaults/{id}/secrets` from that context's cookie → 403; 06 after removal
  bob's context: vault gone after reload, in-memory key gone after lock (P7-05 style), his
  cached page cannot fetch secrets (404); 07 "leave vault" as viewer → gone from his list,
  owner's member list shrinks.

## Cross-cutting test strategy (§7)

- Backend: xUnit + `WebApplicationFactory` on real Postgres (unchanged harness); every new
  route has a positive, a wrong-role/403, a non-member/404 and a cross-tenant/404 case; the
  `test-engineer` adds the negative controls the slice author missed (policy enumeration for
  #11 if missing, "member without wrapped key" for #12, "unreadable vault" for #14).
- Frontend: Vitest component tests per page; Playwright specs per flow, run on the compose
  `public` network; two browser contexts for sharing; unique e-mails per run.
- Verifier guidelines carry over from the MVP plan (plaintext marker test, real waits,
  cross-tenant = 404) plus **role = 403 for members, 404 for outsiders**, **admin ≠ member**,
  **pending change = 403 everywhere incl. admin**.

## Security impact (§6) — summary

- New privileged surface (`/admin/users`, bootstrap) → Tor S on #11 and #13; least privilege:
  admin role grants **no** vault access; self-modification blocked; last-admin race closed
  under an advisory lock; forced first change enforced by policy composition on every route
  incl. admin; Argon2 hashing/verification behind the existing verifier gate + failure budget;
  one-time passwords in a 201/200 body, never logged (verifier grep).
- Authorization moves from "wrapped key exists" to "membership row with role" (+ wrapped key
  as capability) — one query definition, reviewed for bypasses; Viewer/Editor/Owner enforced
  server-side; personal vaults unshareable.
- Residuals added to SECURITY.md: no rotation on member removal; fingerprint instead of signed
  keys and the response-substitution threat it covers (A5); disabled sole owner; in-tenant
  exact e-mail lookup (rate-limited); one-time password on the admin's clipboard (A6).
- Client resilience: a poisoned wrapped key cannot lock a user out of their other vaults.
- Supply chain: three eslint devDependencies (#10) — audit, licence, pin, Dependabot group.
- Logging: new audit actions carry ids only; `user_created` logs neither e-mail nor password.

## Migration (§9)

`UserRoles` (#11) and `VaultMembers` (#12): expand-only; the backfill tolerates existing rows,
runs after the unique index, and is verified up/down in the migration tests and on a DB copy
by the verifier (P2-05 recipe). Nothing destructive. Backfill inline (A7, Deckel).
`migration-reviewer` is due for both (Unterprüfer line in the review). Production order:
migrate **before** first start (OPERATIONS.md).

## Observability (§8)

No new service. New audit actions on `Pwdmgr.Audit.Auth`/`.Vault`: `user_created`,
`user_status_changed`, `user_role_changed`, `password_changed`, `password_reset`,
`member_added`, `member_role_changed`, `member_removed` (ids + client only). Bootstrap logs the
slug once. `ops-reviewer` for #11 (`.env.example`, compose env pass-through, OPERATIONS.md
first run) and #10 (CI change).

## Risks & rollback — wave level

- Snapshot conflict between #11 and #12 (A4) — merge #11 first, regenerate #12's migration.
- Forced-change bypass — policy composition + route enumeration test.
- Bootstrap misuse (someone sets `BOOTSTRAP_*` on a populated DB) — no-op by the empty-tenants
  guard; test.
- Sharing without rotation and without signatures — documented residuals with lift triggers.
- e2e flakiness with two contexts — compose-network recipe, generous timeouts, API setup,
  unique e-mails.
- Rollback per slice = revert PR + migration Down; no production data exists; dev DB disposable.

## ADRs (drafts, DECISIONS format)

### ADR-0010: Tenant onboarding — first-run bootstrap, tenant-admin role, one-time initial passwords with forced change, composed authorization policies

Date: 2026-09-15 · Status: **Proposed**

**Context.** The MVP knows users only through the Development seed; `User` has no role, there
is no admin surface and no way to get a first tenant outside Development (ADR-0008 left
"production onboarding" to a later package). The product plan (§12, §25) defines many roles; the
lab needs exactly one privileged one. There is no SMTP in the stack. ASP.NET applies the default
authorization policy only to endpoints without a named policy, so a "forced change" rule must be
composed into every named policy explicitly.

**Decision.** (1) `users.role ∈ {User, TenantAdmin}`; `TenantAdmin` manages users of its own
tenant and gets no vault access from the role. (2) The first tenant + admin of a deployment
come from `Bootstrap:*` configuration honoured **only while `tenants` is empty**, in any
environment, before the Development seed (which is skipped when the bootstrap ran); both use one
`TenantProvisioner`. (3) New users get a server-generated 20-character one-time password
returned once to the admin and `must_change_password = true`; the same mechanism resets a lost
password. (4) Authorization policies are composed: `SessionOnly` ⊂ `Default` (+ no pending
change) ⊂ `TenantAdmin` (+ role); every route except `/auth/login|logout|me|password` and
`/platform/info` carries the no-pending-change requirement, enforced by a route-enumeration
test. (5) A self password change revokes the user's other sessions; an admin reset revokes all
of them. (6) Admins cannot change their own status/role, and the last active admin of a tenant
cannot be disabled or demoted (checked under a per-tenant advisory lock). (7) A wrong current
password on `/auth/password` is a 400 validation error, not a 401 — 401 means "session gone"
for the client.

**Alternatives rejected.** *E-mail invitation links* — needs SMTP + token table + templates;
additive later. *Platform (cross-tenant) admin role now* — the plan's global roles need a
separate auth context; the empty-DB bootstrap covers tenant #1 without it. *Admin-chosen
initial passwords* — weaker on average, tempting to reuse. *Seed in production* — reuses a
dev-only default; the empty-tenants guard is the safer contract. *JWT/role in a signed token* —
ADR-0008 sessions are server-side; the role rides in the same DB read, revocation stays
immediate. *Per-endpoint forced-change checks* — a forgotten check is a bypass; policy
composition plus enumeration makes the omission a failing test.

**Consequences.** + Multi-user without psql, including recovery from a lost one-time password;
least-privilege admin; forced rotation of the only password that ever leaves the server; no
admin lockout by construction. − One-time passwords travel through the admin (screen,
clipboard) — acceptable in the lab, replaced by invitations later; a lingering `BOOTSTRAP_*`
env value is an operator finding (OPERATIONS.md step to remove it); role model is minimal and
will grow (plan §12) — column-based, so additive.

### ADR-0011: Vault sharing — membership rows carry the role, wrapped keys carry the capability; personal vaults are never shared; fingerprints instead of signatures; no rotation yet

Date: 2026-09-15 · Status: **Proposed**

**Context.** ADR-0009 made every vault key wrappable for any public key and defined
membership as "holds a wrapped key for the current key version" (`AccessibleVaults`). Sharing
needs roles (plan §13: Owner/Editor/Viewer at least), a way to find a colleague's public key,
and rules for removal and for personal vaults (§42: private vaults only decryptable by their
user). The first time a client trusts a **server-provided** public key is the share dialog: a
compromised API server (threat model, product plan §22) could substitute an attacker's key in
that one response; the ADR-0009 AAD binding protects only the stored key.

**Decision.** (1) New table `vault_members(tenant, vault, user, role, granted_by)`; access =
member row **and** wrapped key for the vault's current key version. Roles Owner/Editor/Viewer
(lower value = more rights); writes need Editor, member management needs Owner, a shared vault
keeps ≥ 1 Owner; members may leave; roles can be changed without re-wrapping. (2) Only
`type = shared` vaults can have members other than the creator; personal vaults answer 409.
(3) `GET /users/lookup?email=` returns the public key of an active, enrolled user of the same
tenant on exact match, rate-limited. (4) Against response substitution the only defence in this
wave is the human comparison of SHA-256 key fingerprints; the recipient's own fingerprint is
derived from the AAD-verified unlocked keyring, never from the wire record. Ed25519 signing and
pinning are deferred with this ADR as the record. (5) Removing a member deletes their wrapped
keys but does **not** rotate the vault key; `Vault.KeyVersion` exists for the rotation slice.
(6) The migration backfills Owner rows from existing wrapped keys; no support commitment exists
for databases created from the public `:main` images before the first release tag. (7) The
client opens vaults independently: one unreadable wrapped key marks that vault unreadable and
never blocks the others.

**Alternatives rejected.** *Role column on `wrapped_keys`* — a role is per member, a wrapped
key is per (member, key version); rotation would duplicate roles. *Groups now* — plan §13 wants
group keys; that is a second key hierarchy level and its own ADR. *Rotate on every removal now*
— needs re-wrapping DEKs for all remaining members in the browser and a multi-step protocol;
separate slice. *Ed25519 signatures now* — needs a signing key in the keyring record and a
trust root; signatures do not solve first contact either (TOFU), the fingerprint gives the same
human check without a new key type. *Allow sharing personal vaults* — contradicts §42.

**Consequences.** + Roles are testable server-side; admins have no path to vault data; sharing
is one wrap per recipient (ADR-0009 promise kept). − Two rows per membership (member + wrapped
key) must be written together; removed members may retain a cached key until rotation
(SECURITY.md residual); a disabled sole owner leaves a vault ownerless until re-enabled
(residual, ownership transfer later); fingerprint comparison relies on users (residual A5); the
migration carries an inline backfill that must become a script before production data exists.

## Freigaben nach §13

None of the wave is irreversible or leaves the project. Human-required: `FREIGABE` for each PR
merge; the A6 product question (one-time password shown to the admin, on the clipboard) and
the "Viewers see member e-mails" question as concrete questions in the #11/#12 PRs. No new
cloud resources, no cost, no production deploy.

## Plan-Karte

```
PLAN  Second user without the seed, shared vault with role-enforced access, proven in two browsers   Slices 0/8 · Tore 0/26
│
├─ Strang A: lint gate                                                              [unabhängig]
│     └─ [ ] #10 eslint flat config + typescript-eslint + CI step   ⟨· R S V C⟩ +ops-reviewer   src/frontend/eslint.config.js, package*.json, ci.yml   Test: seeded violation → exit 1
├─ Strang B: onboarding (AP-020)                                                    [unabhängig]
│     ├─ [ ] #11 Onboarding API: role, bootstrap, /admin/users (+reset), /auth/password, composed policies   ⟨K R S V C⟩ +migration-reviewer +ops-reviewer   Domain/Identity, Application/Auth, Infrastructure/Auth, Api/Admin, Api/Auth, Program.cs, migration UserRoles   Test: 403 until changed incl. admin, other sessions revoked, self-PATCH 409, last admin 409
│     └─ [ ] #13 Web: router rework, ChangePasswordPage, AdminPage (+reset)   ⟨· R S V C⟩   hängt an #10, #11 (branch: feature/wave-a)   App.tsx, router.ts, pages/ChangePasswordPage, pages/AdminPage, e2e/onboarding.spec.ts   Test: wrong current → no logout, password shown once, storage empty, Playwright bob path
├─ Strang C: sharing (AP-021)                                                       [unabhängig]
│     ├─ [ ] #12 Sharing API: vault_members + roles, add/patch/remove/leave, users/lookup, Editor-gated writes   ⟨K R S V C⟩ +migration-reviewer   Domain/Vaults, Api/Vaults, Api/Secrets, migration VaultMembers (+backfill)   Test: viewer 403, outsider 404, admin≠member 404, last owner 409
│     └─ [ ] #14 Web: fault-isolated multi-vault unlock, shared vault, SharePanel with fingerprints, members   ⟨· R S V C⟩   hängt an #10, #12 (e2e: #11; branch: feature/wave-a)   session/vaultSession, app/unlockFlow, app/shareFlow, crypto/fingerprint, pages/SharePanel, VaultPage, e2e/sharing.spec.ts   Test: raw key never on the wire, unreadable vault isolated, lookup-substitution NC
├─ [ ] Integration feature/wave-a = main + #10 + #11 + #12; #12 migration regenerated (A4)   wartet auf: wave A
└─ Abschluss
      ├─ [ ] #15 verifier full pass on the compose stack (P10–P14 rows, two browser contexts, marker greps)   ⟨· · · V ·⟩
      └─ [ ] #16 PR stack #10 → #11 → #12 → #13 → #14 (§15), merge in order on FREIGABE   ⟨· · · · C⟩
```

```mermaid
graph TD
  S10["#10 lint gate"] --> WA["feature/wave-a integration"]
  S11["#11 onboarding API"] --> WA
  S12["#12 sharing API"] --> WA
  S11 -. merge first, snapshot .-> S12
  WA --> S13["#13 web onboarding"]
  WA --> S14["#14 web sharing"]
  S13 --> V["#15 verifier full pass"]
  S14 --> V
  V --> PR["#16 PR stack → FREIGABE"]
  classDef open fill:#fff,stroke:#333;
  class S10,S11,S12,WA,S13,S14,V,PR open;
```

## Tore — Pflicht-Tabelle

| Tor | Wer | Pflicht in dieser Wave |
|---|---|---|
| **K** Kritik | `critic` | Whole plan before the first change (5 slices, auth model, two migrations, FRAGIL A5). Round 1: ÜBERARBEITEN → rev. 2; round-2 verdict in STATE.md next to the card. |
| **R** Review | `reviewer` | Every slice. Unterprüfer started by the main run in parallel: `migration-reviewer` for #11 and #12 (schema + backfill), `ops-reviewer` for #11 (`.env.example`, compose, OPERATIONS.md first-run) and for #10 (CI change). Their verdicts appear verbatim in the review's Unterprüfer line; missing = "FEHLT" = blocker. |
| **S** Security | `security-reviewer` | #10 (new devDependencies, A06), #11 (privileged endpoints, password handling, policy composition), #12 (authorization model, IDOR surface), #13 (password on screen/state), #14 (trust in server-provided public keys, A5, fault isolation). |
| **V** Verifikation | `verifier` / `/verify` | Per slice on the running stack (rows P10–P14 above), plus one full pass (#15) before the PRs; every skipped row is a gap, not a pass. |
| **C** CI | pipeline | Every PR (backend, frontend incl. new lint step, extension, secret-scan, docker-api, docker-web, e2e with the two new specs). |

## Later waves (sketch only)

- **Wave B (next session):** #17 audit event store with per-tenant hash chain (AP-019: table
  `audit_events`, `prev_hash`/`event_hash`, advisory lock per tenant, append-only trigger,
  `GET /admin/audit` for TenantAdmin, chain-verify command; replaces the log call sites;
  hängt an #11) · #18 supply chain: `RestorePackagesWithLockFile` + `packages.lock.json` +
  `--locked-mode` in CI/Dockerfile, CodeQL job (chore, unabhängig) · #19 vault-key rotation on
  member removal + ownership transfer (`KeyVersion` bump, re-wrap DEKs, re-wrap for remaining
  members; closes the #12 residuals; hängt an #12/#14).
- **Wave C:** #20 TOTP MFA (`mfa_totp` table, session state "mfa pending", enrolment with QR,
  admin step-up for `/admin/*`; hängt an #11/#13) · #21 retention/purge for soft-deleted secret
  versions (hosted service like `SessionPurgeService`, per-tenant days) · #22 Prometheus
  `/metrics` (`OpenTelemetry.Exporter.Prometheus.AspNetCore`, Traefik metrics, remove the 418
  route) · #23 e-mail invitations (SMTP, replaces one-time passwords on screen).
- **Wave D:** #24 composite primary keys `(tenant_id, id)` to close the 409 existence oracle
  (expand/contract, larger migration) · #25 Ed25519 key signing + fingerprint pinning (lifts
  A5) · #26 groups/group keys (plan §13) · then extension and Windows agent skeletons.
