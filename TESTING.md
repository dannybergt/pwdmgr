# TESTING — pwdmgr / Privora

Status: living document — strategy and current state.

Last update: 2026-09-18

## Principles

- **Tests are a release artifact, not an afterthought.** "Tests green" is necessary but not sufficient; manual verification of golden path and at least one edge case is required (Constitution AGENTS.md §4).
- **Never disable a failing test to make CI green.** Fix the code, not the test (AGENTS.md §17).
- **Security tests run on every PR.** Secret scan, dependency scan, container scan.
- **Cryptographic code is treated as critical.** Known-answer tests, cross-implementation interop tests (browser ↔ agent), parameter pinning.

## Coverage matrix (target)

### Backend (.NET)

| Layer | Test type | Tooling | Mandatory for MVP |
|---|---|---|---|
| Domain (entities, value objects, invariants) | Unit | xUnit + FluentAssertions | yes |
| Application services (use cases) | Unit + module-integration | xUnit + real Postgres (`PWDMGR_TEST_PG`) | yes |
| API controllers / endpoints | Integration | `WebApplicationFactory` + real Postgres (`PWDMGR_TEST_PG`) | yes |
| Persistence / EF Core mappings | Integration on real Postgres | xUnit v3 + `PWDMGR_TEST_PG` (see below) | yes |
| LDAP / AD adapters | Integration against `osixia/openldap` test container | compose service, same pattern as Postgres | Phase 2 |
| Crypto adapters | Known-answer tests + interop with browser WASM | xUnit + golden vectors | yes |
| Auth / MFA / step-up flows | Integration | xUnit + real Postgres (`PWDMGR_TEST_PG`) | yes |
| Audit hash chain | Property tests | FsCheck (or Bogus + xUnit) | yes |

### Frontend (React + TS)

| Layer | Test type | Tooling | Mandatory for MVP |
|---|---|---|---|
| Pure functions / hooks | Unit | Vitest | yes |
| Components | Component test | Vitest + Testing Library | yes |
| Crypto primitives (Argon2id KDF, HKDF, AES-GCM) | Known-answer + round-trip | Vitest (Node 24 WebCrypto + `hash-wasm`), Chromium run for the KDF benchmark | yes |
| Unlock flow (login → passphrase; MFA later) | E2E | Playwright (`src/frontend/e2e`) | yes |
| Vault CRUD (ciphertext only over the wire) | E2E | Playwright (`src/frontend/e2e`, route interceptor) | yes |

### Browser extension

| Layer | Test type | Tooling | Mandatory for MVP |
|---|---|---|---|
| Content-script DOM scanning | Unit | Vitest + jsdom | Phase 2 |
| Background message handling | Unit | Vitest | Phase 2 |
| Full install + autofill on top sites | Manual | Recorded checklist | yes |

### Windows agent

| Layer | Test type | Tooling | Mandatory for MVP |
|---|---|---|---|
| Local IPC (named pipe / localhost mTLS) | Integration | xUnit | yes |
| Token storage (DPAPI / TPM) | Manual + unit where possible | xUnit | yes |
| RDP credential injection | Manual | Recorded checklist | Phase 3 |

### Container / deployment

| Aspect | Test type | Tooling | Mandatory for MVP |
|---|---|---|---|
| Image build reproducibility | CI build | GitHub Actions + buildx | yes |
| Compose up / health checks | CI smoke | GitHub Actions service | yes |
| Migration apply on fresh DB | CI smoke | EF Core migrate inside test container | yes |
| Image vulnerability scan | CI | `trivy` or `grype` | yes |
| SBOM | CI artifact | `syft` | yes |

### Security

| Check | Tooling | When |
|---|---|---|
| Secret scan | `gitleaks` | pre-commit + CI on every PR |
| Dependency vulnerability scan | `dotnet list package --vulnerable`, `npm audit`, `dependabot`/`renovate` | CI nightly + on PR |
| SAST | `CodeQL` | CI on PR |
| DAST | `OWASP ZAP` baseline | nightly on staging (Phase 2+) |
| Container scan | `trivy` | CI on PR for changed images |
| Threat-model review | manual ADR-style | per epic |

## Manual verification gates

A change is not "done" until it has been verified end-to-end. For UI changes:

1. Start the dev server (Vite for frontend, `dotnet run` for API, compose for full stack).
2. Walk the golden path in a real browser.
3. Walk at least one error / edge case (invalid input, expired session, network drop).
4. Watch the browser console for unexpected errors.
5. Watch the API logs — no secret content, no stack traces leaking internals.

For backend-only changes: at least one `curl` / HTTPie request hitting the live endpoint and verifying response shape, status, and absence of secret content in logs.

When manual verification is impossible (e.g. environment not available), say so explicitly in the PR rather than implying success.

## CI gates

Every PR must:

- Pass `dotnet build` for the backend solution.
- Pass `npm run build` for the frontend.
- Pass `gitleaks` scan.
- Pass `npm test` (frontend job, Vitest).
- Pass `npm run lint` (frontend job, eslint flat config + typescript-eslint, `--max-warnings 0`; CI step since slice #10).
- Pass `dotnet test` (backend job, against a `postgres:16` service container).

## Backend database tests

Integration tests need a real Postgres. They read the admin connection string from
`PWDMGR_TEST_PG`, create one throw-away database per test class (`pwdmgr_test_<guid>`) and
drop it afterwards. When the variable is unset the tests are **skipped** (xUnit v3 dynamic
skip); under `CI=true` (GitHub Actions sets it) a missing variable **fails** the tests, so a
lost service container can never turn into a green job with zero database coverage.

Testcontainers is deliberately not used: the Docker socket inside the SDK container under
SELinux is an extra failure source, and one plain container on its own network does the job.

Locally (no host port, own network — Constitution §3):

```sh
docker network create pwdmgr-test
docker run -d --name pwdmgr-test-postgres --network pwdmgr-test \
  -e POSTGRES_USER=pwdmgr -e POSTGRES_PASSWORD=pwdmgr-test-only -e POSTGRES_DB=pwdmgr postgres:16-alpine
docker run --rm --network pwdmgr-test -u "$(id -u):$(id -g)" -e HOME=/tmp -e DOTNET_CLI_HOME=/tmp \
  -e NUGET_PACKAGES=/tmp/.nuget/packages -v pwdmgr-nuget:/tmp/.nuget -v "$PWD:/w:z" -w /w \
  -e "PWDMGR_TEST_PG=Host=pwdmgr-test-postgres;Database=pwdmgr;Username=pwdmgr;Password=pwdmgr-test-only" \
  mcr.microsoft.com/dotnet/sdk:9.0 dotnet test pwdmgr.slnx
```

(`pwdmgr-nuget` is a named volume for the package cache; `chown` it to your uid once.)

## Frontend crypto tests and KDF benchmark

`src/frontend/src/crypto/*.test.ts` run with `npm test` (Vitest, Node 24 — WebCrypto and the
`hash-wasm` Argon2id build behave the same as in browsers; a real-browser run is still required
for the benchmark, see below). Known-answer vectors:

- Argon2id: seven vectors from the reference implementation's `src/test.c` (v=0x13, no secret,
  no associated data) plus two frozen vectors at `KDF_DEFAULT` (ASCII and NFKC-sensitive),
  cross-checked with argon2-cffi — the cross-implementation anchor for the .NET agent. RFC 9106
  §5.3 is not used because its only Argon2id vector needs associated data, which neither
  `hash-wasm` nor this KDF exposes.
- HKDF-SHA256: RFC 5869 test cases 1 and 3.
- Key wrapping (ADR-0009): RFC 7748 §6.1 X25519 key pairs as recipient/ephemeral keys and a
  frozen wrapped blob that must unwrap to `00..1f`; X25519 itself is proven in Chromium by the
  verifier (WebCrypto X25519 needs Chrome ≥ 133).
- AES-256-GCM: round-trip, tampered AAD / ciphertext / tag / wrong key → rejection, 1 000
  distinct nonces (RNG sanity only).

Benchmark (`npm run bench:kdf [runs]` in Node; `bench/kdf.html` in a browser) measures the
m × t × p matrix from ADR-0006. Real-Chromium run on this host without `node`:

```sh
cd src/frontend
docker network create pwdmgr-bench
docker run -d --name pwdmgr-bench-web --network pwdmgr-bench -u "$(id -u):$(id -g)" -e HOME=/tmp \
  -e __VITE_ADDITIONAL_SERVER_ALLOWED_HOSTS=pwdmgr-bench-web -v "$PWD:/w:z" -w /w node:24-alpine \
  npx vite --host 0.0.0.0 --port 5173
# then drive http://pwdmgr-bench-web:5173/bench/kdf.html?runs=5 from a Playwright container on the
# same network and read <pre id="out"> once body[data-done="1"] is set.
```

WebCrypto (`crypto.subtle`, used by `aead.ts`, `hkdf.ts`, `keyring.ts`) exists only in a
**secure context**. `http://<container>:5173` is not one; for browser proofs of those modules
run the Playwright container with `--network container:pwdmgr-bench-web` and open
`http://localhost:5173/`, or terminate TLS in front of the dev server. The Argon2 bench page
works either way (`hash-wasm` does not need `crypto.subtle`).

## End-to-end (Playwright) against the compose stack

Three specs, four tests, all against an already started stack (CI job `e2e`; locally without
`node`):

- `src/frontend/e2e/vault.spec.ts` (2 tests): login → enrol (or unlock) → create a secret →
  reload → unlock → read it back, asserting that no `/api/` request carries the passphrase or
  the plaintext marker, that browser storage stays empty and that the page is a secure context —
  golden path plus wrong passphrase.
- `src/frontend/e2e/onboarding.spec.ts` (post-MVP slice #13, ADR-0010): the seeded tenant admin
  creates a user through the Admin page, copies the one-time password; a second browser context
  signs in as that user, gets one wrong-current-password attempt, then the forced password
  change, then the unlock screen (enrolment path). A route interceptor spanning both contexts
  proves the one-time password appears exactly once in a response body and travels in no
  request except `/auth/login` (the user's first sign-in) and `/auth/password` (the change
  itself).
- `src/frontend/e2e/sharing.spec.ts` (post-MVP slice #14, ADR-0011): an admin creates "bob" via
  the API (slice #11's onboarding endpoints; the web onboarding screen from #13 is exercised
  separately). In the browser, alice creates a shared vault, looks bob up, compares
  fingerprints, shares the vault with him as a Viewer, and stores a marker secret; bob (a second,
  independent browser context) enrols his own keyring and — only after a fresh unlock that
  re-fetches the vault list — sees the shared vault and reads the marker, with no write
  controls; alice then revokes his access and his next unlock no longer lists the vault. A route
  interceptor proves neither the marker nor either passphrase ever left the browser.

`onboarding.spec.ts` and `sharing.spec.ts` each generate a unique e-mail per run
(`bob+<Date.now()>@example.test`) because the compose database volume persists across runs —
unlike `vault.spec.ts`'s dev seed user, they don't need the vault tables emptied to hit their
respective paths. The seed admin is `TenantAdmin` since slice #11, which both new specs rely on
for the onboarding/sharing API calls.

Run recipe (unchanged since the MVP slice):

```sh
cd infra/compose && docker compose up -d --build                 # preflight: ports 8080 and 8443
until curl -sk https://localhost:8443/health/ready | grep -q Healthy; do sleep 2; done
cd ../../src/frontend
docker run --rm --network pwdmgr_public --ipc=host -u "$(id -u):$(id -g)" -e HOME=/tmp \
  -e E2E_BASE_URL=https://reverse-proxy:8443 \
  -e E2E_PASSWORD="$(sed -n 's/^SEED_ADMIN_PASSWORD=//p' ../../infra/compose/.env)" \
  -v "$PWD:/w:z" -w /w \
  mcr.microsoft.com/playwright:v1.63.0-noble sh -c 'npm ci --no-fund --ignore-scripts && npx playwright test'
```

The browser joins the stack's `public` network and talks to Traefik by service name: on a
host with many containers coming and going, `--network host` intermittently fails with
`net::ERR_NETWORK_CHANGED` (observed 2/2 on dev-claude), inside the compose network it does not.

Defaults: `E2E_BASE_URL=https://localhost:8443` (CI, where Playwright runs on the runner), the dev seed user (`E2E_PASSWORD` must equal
`SEED_ADMIN_PASSWORD` from `infra/compose/.env`; CI passes it through), a deterministic
`E2E_PASSPHRASE` so repeated runs against the same dev database take the unlock path. To force
the enrolment path, empty the vault tables of the dev database first (psql on the compose
`postgres` service: `user_keyrings`, `vaults`, `wrapped_keys`, `secrets`, `secret_versions`).

The verification catalogue row for the looked-up e-mail (`docs/verification/zielkatalog.md`,
P14-03) checks two things after the sharing spec ran: no request **URL** carried bob's e-mail
(`POST /users/lookup` sends it in the body — ADR-0011 amendment — so no hop's access log can
keep it), and `docker compose logs reverse-proxy | grep -c 'bob@'` is 0 while
`"RequestPath":"/api/v1/users/lookup"` is logged. The Traefik flag
`--accesslog.fields.queryparameters.defaultmode=drop` (`infra/compose/compose.yaml`) is defence
in depth for any future query string. The Playwright assertions alone do not cover the proxy log.

## Current state of tests

- `src/frontend/src/crypto/*.test.ts` (Vitest, 55 tests): `aead.test.ts` (9), `encoding.test.ts`
  (6), `fingerprint.test.ts` (3 — SHA-256 fingerprint over 8 groups × 4 hex digits), `hkdf.test.ts`
  (4), `kdf.test.ts` (20), `keyring.test.ts` (13) — KATs, round-trips, tamper rejection; see
  "Frontend crypto tests" above. Runs in CI.
- Pages, app flows and session (Vitest + Testing Library, jsdom, 51 tests):
  - `src/frontend/src/App.test.tsx` (4): router redirect to the admin route from `me.role`
    without a second API call.
  - `src/frontend/src/pages/*.test.tsx` (25): `AdminPage` (4 — create a user, one-time password
    shown exactly once, reset); `ChangePasswordPage` (3 — mismatch / too short / dictionary-weak
    all rejected without a request); `LoginPage` (3); `SharePanel` (5 — lookup → fingerprint →
    share with a role, change/remove a role, leave a vault, 404/429/unusable-key-record shown as
    three distinct messages, a 409 on role change shows the server's `title`); `UnlockPage` (3);
    `VaultPage` (7 — role-dependent controls, vault selector, an unreadable vault, an empty vault
    name rejected after `trim()` without a request).
  - `src/frontend/src/app/*.test.ts` (13): `passphrasePolicy` (2); `shareFlow` (6 — the lookup
    response is validated at the trust boundary: a public key that isn't 32 bytes or a
    non-UUID `userId` both raise `KeyringError`; the share `POST` never carries the raw vault
    key; the raw vault key is provably zeroed — a `vi.mock` wrapper around
    `unwrapKeyWithPrivateKey` captures the buffer and checks it after both success and failure,
    with a negative control snapshotting it at unwrap time against the generator's key);
    `unlockFlow` (5 — per-vault isolation via `Promise.allSettled`, all vaults unreadable is not
    a passphrase error, an unknown vault type defaults to `shared`, never `personal`).
  - `src/frontend/src/session/vaultSession.test.ts` (9): idle lock with fake timers and
    storage/cookie/IndexedDB spies, retry after a failed keyring load.
  - Runs in CI (`npm test`, 17 files, 107 tests total).
- `src/frontend/e2e/*.spec.ts` (Playwright, 3 specs, 4 tests): golden path + wrong passphrase
  (`vault.spec.ts`), onboarding (`onboarding.spec.ts`), sharing (`sharing.spec.ts`) — see above.
  Runs in the CI `e2e` job.
- `tests/backend/Pwdmgr.Infrastructure.Tests` (xUnit v3; per-project count: see the test
  explorer or `dotnet test` output): migrations `Identity`, `Sessions`, `CryptoMetadata`,
  `Secrets`, `IntegrityConstraints`, `Onboarding` (`users.role`, `must_change_password`,
  bootstrap) and `Sharing` (`vault_members` + backfill) apply on a fresh database, second apply
  is a no-op, rollback to `0` and forward again; unique constraints `tenants(slug)`,
  `users(tenant_id, email)` (case-insensitive via `citext`), `local_credentials(user_id)`;
  composite FK rejects a credential pointing into another tenant; cascade of credentials on user
  delete; tenant query filter; Argon2id hasher KATs (same frozen vectors as the browser), PHC
  parsing, decoy hash; `CryptoConstraintTests`: cross-tenant wrapped keys rejected by FK, user
  delete cascades sessions/keyring/wrapped keys, a vault with secrets cannot be deleted, secret
  delete cascades versions, version uniqueness, blob size checks, KDF floor enforced by the
  database.
- `tests/backend/Pwdmgr.Api.Tests` (xUnit v3 + `WebApplicationFactory`; per-project count: see
  the test explorer or `dotnet test` output): login cookie flags, case-insensitive e-mail, wrong
  password / unknown user / unknown tenant → 401 in the same latency class, `me` without or with
  garbage cookie → 401, logout revokes the row, session expiry after a real 3-second TTL,
  cross-origin POST → 403, storage holds only hashes, rate limit → 429 (own fixture with 5
  permits), per-client spraying window → 429, verifier gate → 503, disabled user locks out
  sessions, idempotent logout, session purge keeps recent rows; keyring enrolment write-once,
  KDF floor/ceiling → 400, malformed fields → 400 without echo, vault needs keyring, vault list
  per holder, cross-tenant invisibility; secret create/list/latest/new version/soft delete chain
  with client-chosen ids and version contract, foreign vault/secret → 404 (same and other
  tenant), 64 KiB payload limit → 413, malformed fields → 400; account-wide failure budget
  across client addresses, session replacement on login, no-store/nosniff/no Server header,
  per-user write limit; malformed JSON bodies → 400 in a Development-environment fixture
  (`MalformedBodyTests`, 7 cases incl. unauthenticated login); policy containment
  `SessionOnly ⊂ Default ⊂ TenantAdmin` proven over the route enumeration; bootstrap only fires
  against an empty `tenants` table; admin user management (one-time password, reset,
  status/role changes, last active admin held under an advisory lock); sharing (members CRUD,
  404-before-403, last owner → 409, personal vault → 409, `/users/lookup` exact match plus its
  own write-rate bucket); and nine negative controls added by the `test-engineer`
  (commit `c0273ae`): last-owner race, admin disable+demote race, disable revokes live sessions,
  the admin-backdoor check from P12-07, the bootstrap floor, seed-user promotion, e-mail
  validation — the race classes run in the non-parallel `RaceCollection`, and a race loser is
  turned away either by the guard (409) or by the winner's commit (403/401).
  `ForwardedHeadersTests` (4): the client address behind an outer reverse proxy — two known
  hops yield the real client, a spoofed entry left of the real client is never reached, one
  hop still works, an unknown peer cannot set the address; the two multi-hop cases are red with
  ASP.NET's default `ForwardLimit = 1` (negative control run 2026-09-18).
  `Pwdmgr.Api.Tests` (70) + `Pwdmgr.Infrastructure.Tests` (40): **110 tests**, green on 2026-09-18 in the SDK
  container (three consecutive green runs on 2026-09-15 for the 106 before `ForwardedHeadersTests`). Runs in CI. Verification catalogue:
  [`docs/verification/zielkatalog.md`](docs/verification/zielkatalog.md).
