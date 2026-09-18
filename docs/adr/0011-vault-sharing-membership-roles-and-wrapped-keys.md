# ADR-0011: Vault sharing — membership rows carry the role, wrapped keys carry the capability; personal vaults are never shared; fingerprints instead of signatures; no rotation yet

Status: accepted
Date: 2026-09-15

## Context

ADR-0009 made every vault key wrappable for any public key and defined membership as "holds a
wrapped key for the current key version" (`VaultEndpoints.AccessibleVaults`, now
`VaultAccess.AccessibleVaults`). Sharing needs roles (plan §13: Owner/Editor/Viewer at least), a
way to find a colleague's public key, and rules for removal and for personal vaults (§42:
private vaults only decryptable by their user). The first time a client trusts a
**server-provided** public key is the share dialog (web slice #14): a compromised API server
(threat model, product plan §22) could substitute an attacker's key in that one response; the
ADR-0009 AAD binding protects only the stored key, not what a lookup response hands back.

## Decision

1. New table `vault_members(tenant, vault, user, role, granted_by)`; access = member row **and**
   wrapped key for the vault's current key version. Roles Owner/Editor/Viewer (lower value =
   more rights); writes need Editor, member management needs Owner, a shared vault keeps ≥ 1
   Owner; members may leave; roles can be changed without re-wrapping.
2. Only `type = shared` vaults can have members other than the creator; personal vaults answer
   409 on `POST /vaults/{id}/members`.
3. `POST /users/lookup` (`{ "email": … }`) returns the public key of an active, enrolled user of
   the same tenant on exact (citext, case-insensitive, not prefix) match, under the write
   rate-limit bucket. *Amended 2026-09-18 (web slice #14 review):* originally `GET …?email=`;
   changed to a POST body because a URL is written to the access log of every hop — Traefik, an
   outer reverse proxy, a debug-level Kestrel line — and the looked-up e-mail is personal data
   that pwdmgr does not control once it sits in a log it does not own. A body never reaches an
   access log. Same-origin enforcement for POST already exists (`SameOriginMiddleware`).
4. Against response substitution the only defence in this wave is the human comparison of
   SHA-256 key fingerprints (web slice #14); the recipient's own fingerprint is derived from the
   AAD-verified unlocked keyring, never from the wire record. Ed25519 signing and pinning are
   deferred with this ADR as the record.
5. Removing a member deletes their wrapped keys but does **not** rotate the vault key;
   `Vault.KeyVersion` exists for the rotation slice (wave B, #19).
6. The migration backfills Owner rows from existing wrapped keys; no support commitment exists
   for databases created from the public `:main` images before the first release tag.
7. The client opens vaults independently (web slice #14): one unreadable wrapped key marks that
   vault unreadable and never blocks the others.

Implementation notes tied to this decision, not separate decisions:

- **Access model (`Pwdmgr.Api.Vaults.VaultAccess`):** the one query definition for "who may do
  what with a vault" — `vault_members(user, role ≤ atLeast) ⋈ vaults(active) ⋈
  wrapped_keys(recipient = user, key_version = vault.key_version)`. Nothing in it looks at
  `users.role`; a tenant admin who is not a member gets 404, same as anybody else. Every
  vault- and secret-scoped route resolves through it.
- **404 vs. 403:** a route first asks "is the caller a member at all" (any role, → 404 if not),
  then separately "does that role reach the route's minimum" (→ 403 if not) — existence is
  already known once someone is a member, so a weak role never degrades to a 404.
- **EF Core query-translation constraint (found while building this slice, not a design
  choice):** composing a further `Where`/`OrderBy`/`Join` on top of the three-way join's
  projection — whether into a `record` or a `ValueTuple` — was not reliably translatable to SQL
  (`InvalidOperationException: … could not be translated`), reproduced against the real test
  database. `VaultAccess` therefore takes an optional `vaultId` filter *into* the join instead of
  filtering the join's result, and list ordering happens client-side after materializing (a
  user's own membership list is small). This is a Deckel: if a future EF Core version can push
  such predicates through cleanly, the single-vault helper can fold back into a `Where` on
  `AccessibleVaults`.

## Alternatives rejected

- **Role column on `wrapped_keys`** — a role is per member, a wrapped key is per (member, key
  version); rotation would duplicate roles across versions.
- **Groups now** — plan §13 wants group keys; that is a second key hierarchy level and its own
  ADR.
- **Rotate on every removal now** — needs re-wrapping DEKs for all remaining members in the
  browser and a multi-step protocol; separate slice (wave B, #19).
- **Ed25519 signatures now** — needs a signing key in the keyring record and a trust root;
  signatures do not solve first contact either (TOFU), the fingerprint gives the same human
  check without a new key type.
- **Allow sharing personal vaults** — contradicts §42.

## Consequences

Positive:

- Roles are testable server-side; admins have no path to vault data; sharing is one wrap per
  recipient (ADR-0009 promise kept).
- One access-check definition covers every vault and secret route; a bypass would need to avoid
  `VaultAccess` entirely, which the reviewer checks for.

Negative:

- Two rows per membership (member + wrapped key) must be written together; removed members may
  retain a cached key until rotation (SECURITY.md residual).
- A disabled sole owner (via the onboarding slice's `PATCH status`) leaves a vault ownerless
  until re-enabled (residual, ownership transfer later).
- Fingerprint comparison relies on users (residual A5, lifted by wave D's Ed25519 pinning).
- The migration carries an inline backfill that must become a script before production data
  exists (Constitution §9).
