import { type FormEvent, useCallback, useEffect, useState } from "react";
import { ApiError } from "../api/client";
import type { VaultMemberWire } from "../api/types";
import { type Recipient, changeMemberRole, findRecipient, leaveVault, listMembers, removeMember, shareVault } from "../app/shareFlow";
import { fingerprint } from "../crypto/fingerprint";
import { KeyringError } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault, VaultRole } from "../session/vaultSession";

const ROLES: VaultRole[] = ["owner", "editor", "viewer"];

/** 404 / 429 / a malformed record are three different situations for the user; the rest is one. */
function lookupErrorMessage(e: unknown): string {
  if (e instanceof ApiError && e.status === 404) {
    return "No such user in this tenant, or they have not enrolled a keyring yet.";
  }
  if (e instanceof ApiError && e.status === 429) {
    return "Too many lookups — wait a minute and try again.";
  }
  if (e instanceof KeyringError) {
    return `The server returned an unusable key record (${e.message}). Do not share; report this.`;
  }
  return "Could not look up that user.";
}

interface Candidate extends Recipient {
  readonly fingerprint: string;
}

/** Owner-only invite dialog + member list for a `type: "shared"`, `status: "open"` vault (ADR-0011). */
export function SharePanel({ state, vault, onLeft }: { state: UnlockedState; vault: UnlockedVault; onLeft: () => void }) {
  const isOwner = vault.role === "owner";
  const [members, setMembers] = useState<VaultMemberWire[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [email, setEmail] = useState("");
  const [candidate, setCandidate] = useState<Candidate | null>(null);
  const [role, setRole] = useState<VaultRole>("editor");
  const [busy, setBusy] = useState(false);

  const reload = useCallback(async () => {
    try {
      setMembers(await listMembers(vault.id));
    } catch {
      setError("Could not load the member list.");
    }
  }, [vault.id]);

  useEffect(() => {
    setMembers(null);
    setCandidate(null);
    void reload();
  }, [reload]);

  async function lookup(event: FormEvent) {
    event.preventDefault();
    setError(null);
    setCandidate(null);
    setBusy(true);
    try {
      const recipient = await findRecipient(email.trim());
      setCandidate({ ...recipient, fingerprint: await fingerprint(recipient.publicKey) });
    } catch (e) {
      setError(lookupErrorMessage(e));
    } finally {
      setBusy(false);
    }
  }

  async function share() {
    if (!candidate) {
      return;
    }
    setError(null);
    setBusy(true);
    try {
      await shareVault(state, vault, candidate, role);
      setCandidate(null);
      setEmail("");
      setRole("editor");
      await reload();
    } catch (e) {
      setError(e instanceof KeyringError ? e.message : "Could not share the vault.");
    } finally {
      setBusy(false);
    }
  }

  async function changeRole(userId: string, nextRole: VaultRole) {
    setError(null);
    try {
      await changeMemberRole(vault.id, userId, nextRole);
      await reload();
    } catch (e) {
      // 409 carries the reason (last Owner, ADR-0011) — the server's title is the actionable text.
      setError(e instanceof ApiError && e.status === 409 ? e.title : "Could not change that member's role.");
    }
  }

  async function remove(userId: string) {
    setError(null);
    try {
      await removeMember(vault.id, userId);
      await reload();
    } catch {
      setError("Could not remove that member.");
    }
  }

  async function leave() {
    setError(null);
    try {
      await leaveVault(vault.id, state.me.userId);
      onLeft();
    } catch {
      setError("Could not leave the vault.");
    }
  }

  return (
    <article aria-label="Sharing">
      <h2>Members</h2>
      {error && <p role="alert" className="error">{error}</p>}
      {members === null && <p className="muted">Loading…</p>}
      <ul className="list" aria-label="Members">
        {(members ?? []).map((m) => {
          const isSelf = m.userId === state.me.userId;
          return (
            <li key={m.userId}>
              <span>
                {m.displayName} ({m.email}){isSelf ? " · you" : ""}
              </span>{" "}
              {isOwner && !isSelf ? (
                <>
                  <label>
                    <span className="muted">Role of {m.email}</span>
                    {/* aria-label: a wrapping label's accessible name would include the option texts. */}
                    <select aria-label={`Role of ${m.email}`} value={m.role} onChange={(e) => void changeRole(m.userId, e.target.value as VaultRole)}>
                      {ROLES.map((r) => (
                        <option key={r} value={r}>
                          {r}
                        </option>
                      ))}
                    </select>
                  </label>{" "}
                  <button type="button" className="link" onClick={() => void remove(m.userId)}>
                    Remove
                  </button>
                </>
              ) : (
                <span className="muted"> {m.role}</span>
              )}
            </li>
          );
        })}
      </ul>

      {!isOwner && (
        <button type="button" className="secondary" onClick={() => void leave()}>
          Leave vault
        </button>
      )}

      {isOwner && (
        <>
          <h3>Share with a colleague</h3>
          <form onSubmit={lookup} aria-label="Find a colleague">
            <label>
              E-mail
              <input type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="off" required />
            </label>
            <button type="submit" disabled={busy}>
              Look up
            </button>
          </form>
          {candidate && (
            <div>
              <p>
                {candidate.displayName} ({candidate.email})
              </p>
              <p className="muted" data-testid="candidate-fingerprint">
                Fingerprint: {candidate.fingerprint}
              </p>
              <p className="muted">Compare all eight groups of this fingerprint with the one shown on their own vault page before sharing.</p>
              <label>
                Role
                <select aria-label="Role" value={role} onChange={(e) => setRole(e.target.value as VaultRole)}>
                  {ROLES.map((r) => (
                    <option key={r} value={r}>
                      {r}
                    </option>
                  ))}
                </select>
              </label>
              <button type="button" onClick={() => void share()} disabled={busy}>
                Share
              </button>
            </div>
          )}
        </>
      )}
    </article>
  );
}
