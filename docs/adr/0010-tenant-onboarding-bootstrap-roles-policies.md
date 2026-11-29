# ADR-0010: Tenant onboarding — first-run bootstrap, tenant-admin role, one-time initial passwords with forced change, composed authorization policies

Status: accepted
Date: 2026-09-15

## Context

The MVP knows users only through the Development seed; `User` has no role, there
is no admin surface and no way to get a first tenant outside Development (ADR-0008 left
"production onboarding" to a later package). The product plan (§12, §25) defines many roles; the
lab needs exactly one privileged one. There is no SMTP in the stack. ASP.NET applies the default
authorization policy only to endpoints without a named policy, so a "forced change" rule must be
composed into every named policy explicitly.

## Decision

(1) `users.role ∈ {User, TenantAdmin}`; `TenantAdmin` manages users of its own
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

## Alternatives rejected

*E-mail invitation links* — needs SMTP + token table + templates;
additive later. *Platform (cross-tenant) admin role now* — the plan's global roles need a
separate auth context; the empty-DB bootstrap covers tenant #1 without it. *Admin-chosen
initial passwords* — weaker on average, tempting to reuse. *Seed in production* — reuses a
dev-only default; the empty-tenants guard is the safer contract. *JWT/role in a signed token* —
ADR-0008 sessions are server-side; the role rides in the same DB read, revocation stays
immediate. *Per-endpoint forced-change checks* — a forgotten check is a bypass; policy
composition plus enumeration makes the omission a failing test.

## Consequences

Positive: multi-user without psql, including recovery from a lost one-time password;
least-privilege admin; forced rotation of the only password that ever leaves the server; no
admin lockout by construction.

Negative: one-time passwords travel through the admin (screen,
clipboard) — acceptable in the lab, replaced by invitations later; a lingering `BOOTSTRAP_*`
env value is an operator finding (OPERATIONS.md step to remove it); role model is minimal and
will grow (plan §12) — column-based, so additive.
