# OPERATIONS — pwdmgr / Privora

Status: living document — operating handbook.

Last update: 2026-09-15

## Deployment targets

| Target | Phase | Status |
|---|---|---|
| Docker Compose (single host, **development / evaluation**) | MVP | `infra/compose/compose.yaml`: Traefik (TLS on 8443 with the built-in self-signed cert, http only on 127.0.0.1:8080 → redirect), API, web, Postgres. Development mode, seed admin, credentials from `infra/compose/.env`. Not a production deployment — see "Operating the compose stack". |
| Helm chart on Kubernetes | Enterprise roadmap (Phase 3) | `infra/k8s/` empty. |
| OpenShift / Rancher | Enterprise roadmap (Phase 3+) | not addressed. |

For deep dive see [`docs/architecture/product-plan.md`](docs/architecture/product-plan.md) §§ 18 and 32–33.

## Container registry

All images publish to Docker Hub namespace `dbergt`. Naming convention is `dbergt/pwdmgr-<service>` and is recorded in [ADR-0004](docs/adr/0004-dockerhub-naming-and-sync-strategy.md).

| Image | Status | Source |
|---|---|---|
| `dbergt/pwdmgr-api` | live | `infra/compose/docker/api.Dockerfile` |
| `dbergt/pwdmgr-web` | live from the web slice | `infra/compose/docker/web.Dockerfile` (nginx-unprivileged, static client) |
| `dbergt/pwdmgr-worker` | planned | follows with LDAP sync / rotation worker |
| `dbergt/pwdmgr-agent-gateway` | planned | may stay merged into `pwdmgr-api` until extraction is justified |

Image tagging: `:main` for latest main-branch build, `:vX.Y.Z` for semver release tags, `:sha-<short>` for traceability. Multi-arch (`linux/amd64`, `linux/arm64`) via `docker buildx`.

## Required secrets (operating the platform)

| Secret | Where | Purpose |
|---|---|---|
| `POSTGRES_PASSWORD` | `infra/compose/.env` (dev stack, git-ignored), K8s Secret in cluster | Postgres `pwdmgr` user. **Never** in the image, never in repo. |
| `SEED_ADMIN_PASSWORD` | `infra/compose/.env` (dev stack only) | Password of the Development-only seed admin `admin@dev.local`; the seed is ignored outside Development. |
| `BOOTSTRAP_ADMIN_PASSWORD` (+ `BOOTSTRAP_ENABLED`, `BOOTSTRAP_TENANT_SLUG`, `BOOTSTRAP_ADMIN_EMAIL`) | `infra/compose/.env` (dev stack) or the deploy's secret store (production) | One-time password of the first tenant admin, created only while the `tenants` table is empty (ADR-0010). Remove after the first successful sign-in — a lingering value is inert but an operator finding (SECURITY.md). |
| `ASPNETCORE_KESTREL__CERTIFICATES__DEFAULT__PASSWORD` | secret store | Local TLS cert password if used. |
| `PWDMGR_PEPPER` | secret store / KMS / HSM-backed | Optional pepper for Argon2id login hashing. Not derivable from DB. |
| `PWDMGR_AUDIT_HASH_CHAIN_SEED` | secret store | Initial seed for audit log hash chain. |

These are **operating** secrets (the platform itself needs them). They are completely separate from **user vault secrets**, which never reach the server unencrypted.

## Required GitHub Actions secrets (CI)

| Secret | Value | Purpose |
|---|---|---|
| `DOCKERHUB_USERNAME` | `dbergt` | Docker Hub login. |
| `DOCKERHUB_TOKEN` | PAT with `Read, Write` scope on `dbergt/pwdmgr-*` | Docker Hub push. **Never** a long-lived password. |

To create the PAT: <https://hub.docker.com/settings/security> → "New Access Token" → restrict to needed repos. Configure in GitHub: <https://github.com/dannybergt/pwdmgr/settings/secrets/actions>.

## Observability

| Concern | Tooling | Status |
|---|---|---|
| Structured logs (JSON, UTC ISO-8601, request ID) | ASP.NET Core `JsonConsole` with scopes; audit category `Pwdmgr.Audit.Auth` (login/logout outcomes, no e-mail/password/token) | implemented (API) |
| Liveness probe | `GET /health/live` (runs no checks) | implemented |
| Readiness probe | `GET /health/ready` (Postgres via EF Core check, 503 when down) | implemented |
| Metrics | Prometheus scrape endpoint `/metrics` | not implemented — Traefik answers 418 on `/metrics` so nothing reads the SPA as a metrics page; planned: `OpenTelemetry.Exporter.Prometheus.AspNetCore` + Traefik `--metrics.prometheus` |
| Traces | OpenTelemetry export | Phase 2 |
| Audit export to SIEM | Syslog / JSON webhook / Splunk HEC / Sentinel / Elastic | Phase 2 (see product-plan §§ 16 and 21) |

Operating without these is acceptable in dev. They are **mandatory** before any production deployment.

## Operating the compose stack (development / evaluation)

Everything below runs on the shared Docker daemon with project name `pwdmgr` (fixed in
`compose.yaml`, so `-p` is optional). Ports: 8080 (http, 127.0.0.1 only, redirects to https;
`/health` is served plain for probes), 8443 (https). Preflight before every start:
`ss -ltn | grep -E ':(8080|8443) '` must be empty.

```sh
cd infra/compose
cp .env.example .env                      # once; dev-only credentials, git-ignored
docker compose up -d --build              # start / rebuild after code changes
docker compose ps                         # every service reports (healthy) after ~40 s
curl -sk https://localhost:8443/health/ready      # Healthy
docker compose logs -f api                # JSON lines; audit events: Category Pwdmgr.Audit.Auth / Pwdmgr.Audit.Vault
docker compose restart api                # picks up env changes; migrations re-run idempotently
docker compose down                       # stops containers, keeps the pgdata volume
```

- **What "healthy" means:** api = `/health/ready` answered 200 (Postgres reachable); web = nginx serves `/`; reverse-proxy = Traefik ping; postgres = `pg_isready`. Traefik also probes the API every 10 s and takes it out of routing (503) when the probe fails — a 503 from `/api` with `docker compose ps` showing `api (healthy)` is Traefik's probe lagging by one interval.
- **Restart policy** `unless-stopped`: after a host reboot the stack comes back by itself; a crashed API
  (process exit, any exit code) is restarted by Docker. Until then `/api` answers 502 (nothing
  listening) and then 503 (Traefik's own probe in `traefik/dynamic.yaml`, every 10 s, marks the
  server down) until that probe sees `/health/ready` 200 again — API start-up ≈ 35 s on this host
  plus at most one probe interval, measured 42 s. Docker's `start_period` only grants the container
  healthcheck a grace window; it does not delay routing. `docker compose kill`/`stop` count as manual
  stops and are *not* restarted — that is Docker semantics, not a fault; use `docker compose up -d`.
  `unhealthy` is not a restart either: an API that lost Postgres stays up as `unhealthy` with Traefik
  serving 503 — check `postgres` first, then `docker compose restart api`.
- **Reading a problem:** every API error response carries `traceId` in W3C form (`00-<TraceId>-<SpanId>-00`); grep the API log for the middle `TraceId` segment (the JSON scope carries the bare 32 hex characters) to get the request's log scope. Login attempts appear as `Login outcome=… client=…` (never the e-mail or password); rate limiting as `outcome=rate_limited|account_throttled|busy`.
- **Known log noise:** one EF Core `Error` line `Failed executing DbCommand … __EFMigrationsHistory` on the very first start against an empty database; DataProtection warnings `No XML encryptor configured` / `Storing keys in a directory …` at startup (unused by the opaque-token sessions). Traefik logs `aliasHeadersStrategy is not configured` once per entrypoint.
- **Client address behind the proxy:** the API trusts `X-Forwarded-*` only from `PWDMGR_PROXY_NETWORK` (default `172.16.0.0/12`). If `docker network inspect pwdmgr_app` shows another subnet, set it in `.env` — otherwise every client counts as one for the login throttle and cookies are never `Secure`. The startup log line `Forwarded headers trusted from …` shows what is in effect.
- **Backup of the dev database:** `docker compose exec -T postgres pg_dump -U pwdmgr pwdmgr > pwdmgr-$(date +%F).sql`; restore into an empty database with `docker compose exec -T postgres psql -U pwdmgr -d pwdmgr < file.sql`. Backups hold ciphertext only.
- **Schema rollback is destructive:** `dotnet ef database update <earlier migration>` drops the crypto tables (`user_keyrings`, `vaults`, `wrapped_keys`, `secrets`, `secret_versions`) and the server cannot reconstruct their content; rolling back `VaultMembers` drops `vault_members` (roles), rolling back `UserRoles` drops `users.role` and `local_credentials.must_change_password`. Rollback = redeploy the previous image and keep the schema; run `Down()` only on an empty deployment or after a fresh `pg_dump`. Order for a schema rollback: **old image first, then `Down()`** — the new code queries the new columns/tables on every request and would fail with `relation … does not exist` otherwise.
- **`VaultMembers` specifics (ADR-0011):** `Down()` then `Up()` again re-backfills every wrapped-key holder as *Owner* — Editor/Viewer roles granted through the sharing API come back as Owner. Before a `Down()`: `docker compose exec -T postgres pg_dump -U pwdmgr -t vault_members pwdmgr > vault_members-$(date +%F).sql` and restore the roles from it after the re-`Up()`. With overlapping instances (rolling deploy; not the single-container compose stack): after the last *old* instance is stopped, run the backfill statement from `20260915194859_VaultMembers.cs` once more as a catch-up — it is `ON CONFLICT DO NOTHING`, so it only adds the Owner rows for vaults an old instance created after the migration ran and that would otherwise be invisible to their creators.
- **Emergency stop:** `docker compose stop reverse-proxy` cuts all external access while the API and database keep running.
- **Metrics:** none yet; `/metrics` answers 418 from Traefik so a scraper never sees a false 200 (see Observability).
- **Not for the network:** the stack is Development mode with a seed admin and a self-signed certificate. A reachable deployment needs a real certificate (Traefik `tls.certificates` or ACME in `traefik/dynamic.yaml`), `ASPNETCORE_ENVIRONMENT=Production`, `SEED_ENABLED=false` and its own credentials.

### First run — onboarding without the dev seed (ADR-0010)

A fresh deployment (no `SEED_ENABLED`, e.g. any non-development stack) has no user at all until a
tenant is bootstrapped once. The order matters:

1. **Migrate first.** Either run the migration as an explicit deploy step
   (`dotnet ef database update`, or the API's own startup migration with
   `Database__MigrateOnStartup=true` — the compose stack already sets this) **before** the first
   start. The bootstrap queries the `tenants` table; on a database with no schema yet the process
   exits instead of half-provisioning.
2. **Start once with `BOOTSTRAP_*` set:** `BOOTSTRAP_ENABLED=true`, `BOOTSTRAP_TENANT_SLUG`,
   `BOOTSTRAP_TENANT_DISPLAY_NAME`, `BOOTSTRAP_ADMIN_EMAIL`, `BOOTSTRAP_ADMIN_PASSWORD` (≥ 12
   characters; see `infra/compose/.env.example`). **In the compose dev stack also set
   `SEED_ENABLED=false`** — the seed is skipped only in the start that bootstraps; on the next
   restart it would add its own `dev` tenant with the well-known dev password next to yours.
   The bootstrap runs in **any** environment, but only while `tenants` is empty — a later start
   with the same values is a no-op, not a second tenant. The API logs the tenant slug once; it
   never logs the e-mail or the password (grep-verified, SECURITY.md).
   *If the API restarts in a loop instead* (`docker compose ps` shows `Restarting`, Traefik 502):
   `docker compose logs api` — either `Bootstrap:Enabled is true but …` (a variable is missing or
   the password is too short) or `relation "tenants" does not exist` (step 1 skipped).
3. **Sign in as the bootstrap admin** with `BOOTSTRAP_ADMIN_EMAIL` / `BOOTSTRAP_ADMIN_PASSWORD`.
   Every route except `/api/v1/auth/me` and `/api/v1/auth/password` answers 403 until the forced
   password change is done (`POST /api/v1/auth/password`) — including `/api/v1/admin/users`
   itself, so the bootstrap admin cannot manage users before rotating the one-time env password.
   After that: enrol the keyring (`PUT /api/v1/me/keyring`), then use `POST /api/v1/admin/users`
   to create further users — each gets its own server-generated 20-character one-time password,
   returned exactly once in the response body and never logged; hand it to the user out of band
   (screen/clipboard, ADR-0010 A6) and they go through the same forced-change flow on first
   sign-in.
4. **Remove `BOOTSTRAP_*` from the environment** once the tenant exists. It is inert from that
   point on (the empty-tenants guard makes any further start a no-op), but a lingering one-time
   password in an env file is a finding a security review will flag (SECURITY.md residual).
5. **Lost password recovery:** an admin resets a user's password with
   `POST /api/v1/admin/users/{id}/password-reset` (revokes all of that user's sessions, forces a
   change again) — no psql required. If the *only* admin is locked out there is no API path (the
   bootstrap is a no-op once any tenant exists): the fix is a versioned, reviewed SQL script that
   promotes or re-enables a user (`UPDATE users SET role = 2, status = 1 WHERE id = …`), never an
   ad-hoc statement (Constitution §17). Disabling a user revokes all of that user's sessions.

## Backup / restore

| Object | Backup method | Restore test |
|---|---|---|
| PostgreSQL (ciphertext + metadata + audit) | continuous WAL archiving + nightly base backup, PITR-capable | restore drill at least quarterly |
| Object storage (encrypted attachments) | provider snapshots or S3 versioning + replication | sample restore drill quarterly |
| Operating secrets (pepper, audit chain seed) | secured at provisioning time, recovery procedure documented separately | manual restore drill per release |

Backups contain **only ciphertext and hashed credentials**. Vault payloads cannot be decrypted from a backup alone — even by the operator running the restore.

## Disaster recovery

- RTO target: 4 hours for MVP-scale deployments. Driven by Postgres restore + container redeploy.
- RPO target: 15 minutes via WAL archiving.
- Loss of operating secrets without recovery: requires re-issuing tenant recovery keys; vault payloads remain confidential but become unreadable until users re-establish their master keys.
- Loss of a user's master passphrase: only recoverable via M-of-N enterprise recovery if the user / tenant had enrolled in it beforehand.

## Update / rollback

- Migrations follow expand / contract (AGENTS.md §9): schema first, code second, cleanup third.
- Every release tag triggers a container build with both moving (`:main`) and immutable (`:vX.Y.Z`, `:sha-<short>`) tags.
- Rollback = redeploy a previous immutable tag plus, if needed, an `ef migrations` down step. Rollback paths are listed per release in the changelog.
- No `--no-verify` and no force-push to `main`. See Constitution §14.

## Incident response

Pre-production. Once production exists:

- Security contact, vulnerability disclosure process, supported versions and patch SLA must be defined in [SECURITY.md](SECURITY.md). Currently flagged as "not configured yet" there.
- On suspected key / agent / admin compromise: rotate group keys for affected vaults, revoke agent tokens, revoke sessions, rotate operating secrets, audit the chain forward from the incident window.

## Run-book stubs (to fill before first production deploy)

- [x] TLS: Traefik terminates TLS on `:8443` (self-signed default certificate, HSTS); http on `127.0.0.1:8080` redirects to https except `/health`. **The web client needs a secure context (WebCrypto).** Production: mount a real certificate (Traefik `tls.certificates` in the dynamic file or ACME).
- [ ] How to apply EF Core migrations safely. Current state: `Database:MigrateOnStartup=true` only in the compose dev stack (`Database__MigrateOnStartup`); production images default to `false` and migrate as an explicit deploy step (ADR-0007).
- [ ] How to rotate `PWDMGR_PEPPER` (requires re-hash on next login, not full re-encrypt). Not introduced yet (`pepper_version` = 0).
- [ ] Session settings: `Auth__SessionTtl` (default 8 h, absolute), `Auth__CookieSecurePolicy` (`Always` default; only the plain-http dev stack uses `SameAsRequest`), `Auth__LoginRateLimitPermits`/`Window`/`LoginRateLimitPermitsPerClient`/`MaxConcurrentVerifications`, `Forwarded__KnownNetworks__0` (proxy CIDR; required behind Traefik for correct client addresses and `Secure` cookies). `Seed__Enabled`/`Seed__AdminPassword` are Development-only.
- [ ] How to rotate `DOCKERHUB_TOKEN`.
- [x] How to onboard a new tenant admin. First tenant: "First run" above (ADR-0010). Further users of an existing tenant: an existing `TenantAdmin` calls `POST /api/v1/admin/users` (role `tenantAdmin` or `user`); the response carries a one-time password, shown once. `BOOTSTRAP_*` is only for the very first tenant of a deployment, never for a second one.
- [ ] How to perform M-of-N recovery for a private vault.
- [ ] How to revoke a Windows agent.
- [ ] How to read the audit hash chain and detect tampering.
