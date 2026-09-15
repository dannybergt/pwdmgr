# Administrator Documentation

## Tenant setup (first run)

A deployment starts with zero tenants and zero users. Getting the first tenant + admin without
psql is the **first-run bootstrap** (ADR-0010) — see [`OPERATIONS.md`](../../OPERATIONS.md#first-run--onboarding-without-the-dev-seed-adr-0010)
for the exact steps and environment variables. Short version: migrate the database, start once
with `BOOTSTRAP_*` set, sign in as that admin, change the one-time password (forced), remove
`BOOTSTRAP_*` again.

## Local users

Once a tenant exists, a signed-in `TenantAdmin` manages its users entirely through the API (the
web admin page lands in a later slice; until then, the API itself is the interface):

- **List:** `GET /api/v1/admin/users` — id, e-mail, display name, role, status, created-at,
  whether a keyring is enrolled. Only users of your own tenant; there is no cross-tenant view.
- **Create:** `POST /api/v1/admin/users` with `{ "email", "displayName", "role" }` (`role` is
  `"user"` or `"tenantAdmin"`). The response is **201** with the user's id and a
  **server-generated one-time password**, shown exactly once — copy it to the new user now,
  there is no way to read it again later. The new user must replace it on first sign-in
  (`POST /api/v1/auth/password`) before any other route works for them, including admin routes
  if they were made a `tenantAdmin`.
- **Disable / re-enable:** `PATCH /api/v1/admin/users/{id}` with `{ "status": "disabled" }` or
  `{ "status": "active" }`. Disabling blocks new logins **and revokes every existing session of
  that user** — re-enabling later does not bring an old (possibly stolen) session back; the user
  signs in again. You cannot disable your own account this way, and you cannot disable or demote the
  **last** active `tenantAdmin` of the tenant — promote a second admin first.
- **Change role:** same `PATCH`, with `{ "role": "user" }` or `{ "role": "tenantAdmin" }`. Same
  last-admin protection applies to demotion.
- **Reset a lost password:** `POST /api/v1/admin/users/{id}/password-reset` — generates a new
  one-time password the same way `Create` does, revokes **every** session of that user, and
  forces a change on next sign-in. The user's vaults are untouched: the login password and the
  vault passphrase are independent (ADR-0002/ADR-0006), so a reset never locks anyone out of
  their own secrets, only out of their session.
- A `TenantAdmin` role grants **no** vault access by itself — an admin cannot read, share or
  recover anyone's vault contents through this role. That still requires a wrapped vault key
  (ADR-0009), which the admin surface never creates.

## Planned topics

- LDAP/AD integration.
- MFA policies.
- Vault administration.
- Group and role mapping (today: `user` / `tenantAdmin` only).
- Recovery officer setup.
- Agent enrollment.
- Backup and restore.
- Audit and reporting.
