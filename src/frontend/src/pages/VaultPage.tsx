import { type FormEvent, useCallback, useEffect, useState } from "react";
import { auth } from "../api/endpoints";
import { navigate } from "../app/router";
import { createSharedVault } from "../app/unlockFlow";
import { type PasswordPayload, type SecretListItem, createSecret, deleteSecret, listSecrets, readSecret } from "../app/secretFlow";
import { fingerprint } from "../crypto/fingerprint";
import * as session from "../session/vaultSession";
import type { UnlockedState, UnlockedVault } from "../session/vaultSession";
import { SharePanel } from "./SharePanel";

const emptyPayload: PasswordPayload = { username: "", password: "", url: "", notes: "" };

function vaultLabel(vault: UnlockedVault): string {
  return vault.status === "open" ? vault.name : `Vault ${vault.id.slice(0, 8)} (cannot be opened on this device)`;
}

export function VaultPage({ state, onLock, onLogout }: { state: UnlockedState; onLock: () => void; onLogout: () => void }) {
  const vault = session.activeVault(state);
  const canWrite = vault.status === "open" && vault.role !== "viewer";
  const allUnreadable = state.vaults.every((v) => v.status === "unreadable");

  const [items, setItems] = useState<SecretListItem[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [name, setName] = useState("");
  const [payload, setPayload] = useState<PasswordPayload>(emptyPayload);
  const [busy, setBusy] = useState(false);
  const [open, setOpen] = useState<{ item: SecretListItem; payload: PasswordPayload; reveal: boolean } | null>(null);
  const [ownFingerprint, setOwnFingerprint] = useState<string | null>(null);
  const [newVaultOpen, setNewVaultOpen] = useState(false);
  const [newVaultName, setNewVaultName] = useState("");
  const [creatingVault, setCreatingVault] = useState(false);

  useEffect(() => {
    let cancelled = false;
    // The account's own fingerprint always comes from the unlocked, AAD-verified keyring — never
    // from a wire record — so a compromised server cannot shape it to match a substituted key.
    void fingerprint(state.keyring.publicKey).then((fp) => {
      if (!cancelled) {
        setOwnFingerprint(fp);
      }
    });
    return () => {
      cancelled = true;
    };
  }, [state.keyring]);

  const reload = useCallback(async () => {
    // Clear first: a list from the previously selected vault must never stay on screen next to
    // this vault's error or "Loading…".
    setItems(null);
    if (vault.status !== "open") {
      setItems([]);
      return;
    }
    try {
      setItems(await listSecrets(state, vault));
    } catch {
      setItems([]);
      setError("Could not load secrets.");
    }
  }, [state, vault]);

  useEffect(() => {
    setOpen(null);
    void reload();
  }, [reload]);

  async function create(event: FormEvent) {
    event.preventDefault();
    setError(null);
    setBusy(true);
    try {
      await createSecret(state, vault, name.trim(), payload);
      setName("");
      setPayload(emptyPayload);
      await reload();
    } catch {
      setError("Could not save the secret.");
    } finally {
      setBusy(false);
    }
  }

  async function show(item: SecretListItem) {
    setError(null);
    try {
      setOpen({ item, payload: await readSecret(state, vault, item.id), reveal: false });
    } catch (e) {
      setError(`Could not decrypt this secret (${e instanceof Error ? e.message : "unknown error"}).`);
    }
  }

  async function remove(item: SecretListItem) {
    setError(null);
    try {
      await deleteSecret(item.id);
      setOpen(null);
      await reload();
    } catch {
      setError("Could not delete the secret.");
    }
  }

  async function createVault(event: FormEvent) {
    event.preventDefault();
    setError(null);
    const vaultName = newVaultName.trim();
    if (!vaultName) {
      // `required` on the input accepts whitespace-only values; the trimmed name is what is stored.
      setError("Give the vault a name.");
      return;
    }
    setCreatingVault(true);
    try {
      const created = await createSharedVault(state.me, state.keyring, vaultName);
      session.addVault(created);
      setNewVaultName("");
      setNewVaultOpen(false);
    } catch {
      setError("Could not create the shared vault.");
    } finally {
      setCreatingVault(false);
    }
  }

  async function logout() {
    onLock();
    await auth.logout().catch(() => undefined);
    onLogout();
  }

  return (
    <main className="shell">
      <header className="bar">
        <div>
          <p className="eyebrow">{allUnreadable ? "No readable vault" : vaultLabel(vault)} · {state.me.email}</p>
          <h1>Secrets</h1>
          {ownFingerprint && (
            <p className="muted" data-testid="own-fingerprint">
              Your fingerprint: {ownFingerprint}
            </p>
          )}
        </div>
        <div className="actions">
          {state.me.role === "tenantAdmin" && (
            <button type="button" className="secondary" onClick={() => navigate("/admin")}>Admin</button>
          )}
          <button type="button" onClick={onLock}>
            Lock
          </button>
          <button type="button" className="secondary" onClick={() => void logout()}>
            Sign out
          </button>
        </div>
      </header>

      {error && <p role="alert" className="error">{error}</p>}

      <section className="actions">
        {state.vaults.length > 1 && (
          <label>
            Vault
            <select aria-label="Vault" value={vault.id} onChange={(e) => session.setActiveVault(e.target.value)}>
              {state.vaults.map((v) => (
                <option key={v.id} value={v.id}>
                  {vaultLabel(v)}
                </option>
              ))}
            </select>
          </label>
        )}
        <button type="button" className="secondary" onClick={() => setNewVaultOpen((v) => !v)}>
          New shared vault
        </button>
      </section>

      {newVaultOpen && (
        <form onSubmit={(e) => void createVault(e)} aria-label="New shared vault">
          <label>
            Vault name
            <input value={newVaultName} onChange={(e) => setNewVaultName(e.target.value)} required maxLength={200} />
          </label>
          <button type="submit" disabled={creatingVault}>
            {creatingVault ? "Creating…" : "Create"}
          </button>
        </form>
      )}

      {allUnreadable && (
        <article aria-label="No readable vault">
          <h2>None of your vaults can be opened on this device</h2>
          <p className="muted">
            Every vault key on this account failed to unwrap. This does not affect your passphrase — it opened correctly — but no
            secrets can be shown here. Contact whoever shared a vault with you, or try again from a device where it worked before.
          </p>
        </article>
      )}

      {!allUnreadable && vault.status === "unreadable" && (
        <article aria-label="Vault unreadable">
          <h2>This vault cannot be opened on this device</h2>
          <p className="muted">Pick another vault above, or ask the owner to share it with you again.</p>
        </article>
      )}

      {!allUnreadable && vault.status === "open" && (
        <section className="cards">
          {canWrite && (
            <article>
              <h2>New password</h2>
              <form onSubmit={create} aria-label="New secret">
                <label>
                  Name<input name="name" value={name} onChange={(e) => setName(e.target.value)} required maxLength={200} />
                </label>
                <label>
                  Username<input name="username" value={payload.username} onChange={(e) => setPayload({ ...payload, username: e.target.value })} autoComplete="off" />
                </label>
                <label>
                  Password
                  <input
                    name="secret-password"
                    type="password"
                    value={payload.password}
                    onChange={(e) => setPayload({ ...payload, password: e.target.value })}
                    autoComplete="off"
                    required
                  />
                </label>
                <label>
                  URL<input name="url" value={payload.url} onChange={(e) => setPayload({ ...payload, url: e.target.value })} autoComplete="off" />
                </label>
                <label>
                  Notes<textarea name="notes" value={payload.notes} onChange={(e) => setPayload({ ...payload, notes: e.target.value })} rows={3} />
                </label>
                <button type="submit" disabled={busy}>
                  {busy ? "Encrypting…" : "Save"}
                </button>
              </form>
            </article>
          )}

          <article>
            <h2>Stored</h2>
            {items === null && <p className="muted">Loading…</p>}
            {items !== null && items.length === 0 && <p className="muted">No secrets yet.</p>}
            <ul className="list" aria-label="Secrets">
              {(items ?? []).map((item) => (
                <li key={item.id}>
                  {item.readable ? (
                    <button type="button" className="link" onClick={() => void show(item)}>
                      {item.name}
                    </button>
                  ) : (
                    <span className="muted">{item.name}</span>
                  )}
                  <span className="muted"> v{item.latestVersionNo}</span>
                </li>
              ))}
            </ul>
          </article>

          {open && (
            <article aria-label="Secret detail">
              <h2>{open.item.name}</h2>
              <dl>
                <dt>Username</dt>
                <dd>{open.payload.username || "—"}</dd>
                <dt>Password</dt>
                <dd>
                  <span data-testid="password-value">{open.reveal ? open.payload.password : "••••••••"}</span>{" "}
                  <button type="button" className="link" onClick={() => setOpen({ ...open, reveal: !open.reveal })}>
                    {open.reveal ? "Hide" : "Reveal"}
                  </button>
                </dd>
                <dt>URL</dt>
                <dd>{open.payload.url || "—"}</dd>
                <dt>Notes</dt>
                <dd>{open.payload.notes || "—"}</dd>
              </dl>
              <div className="actions">
                <button type="button" className="secondary" onClick={() => setOpen(null)}>
                  Close
                </button>
                {canWrite && (
                  <button type="button" className="danger" onClick={() => void remove(open.item)}>
                    Delete
                  </button>
                )}
              </div>
            </article>
          )}

          {vault.type === "shared" && (
            <SharePanel state={state} vault={vault} onLeft={() => session.removeVault(vault.id)} />
          )}
        </section>
      )}
    </main>
  );
}
