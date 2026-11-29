import { type FormEvent, useCallback, useEffect, useState } from "react";
import { ApiError } from "../api/client";
import { auth } from "../api/endpoints";
import { navigate } from "../app/router";
import type { Me } from "../api/types";
import { type AdminRole, type AdminUser, type OneTimePassword, createUser, listUsers, resetPassword, setUserStatus } from "../app/adminFlow";

/**
 * Tenant user administration (ADR-0010). Reachable without unlocking a vault — a `TenantAdmin`
 * grants no vault access by itself. The one-time password from create/reset lives only in this
 * component's state; it is never written to storage and disappears on "Done" or unmount.
 */
export function AdminPage({ me, onLogout }: { me: Me; onLogout: () => void }) {
  const [users, setUsers] = useState<AdminUser[] | null>(null);
  const [error, setError] = useState<string | null>(null);
  const [email, setEmail] = useState("");
  const [displayName, setDisplayName] = useState("");
  const [role, setRole] = useState<AdminRole>("user");
  const [busy, setBusy] = useState(false);
  const [reveal, setReveal] = useState<OneTimePassword | null>(null);

  const reload = useCallback(async () => {
    try {
      setUsers(await listUsers());
    } catch {
      setError("Could not load users.");
    }
  }, []);

  // The one-time password is not meant to sit on an unattended screen: it clears itself after
  // five minutes and as soon as the tab is hidden. It stays copyable while shown.
  useEffect(() => {
    if (!reveal) return;
    const timer = setTimeout(() => setReveal(null), 5 * 60_000);
    const onHide = () => {
      if (document.visibilityState === "hidden") setReveal(null);
    };
    document.addEventListener("visibilitychange", onHide);
    return () => {
      clearTimeout(timer);
      document.removeEventListener("visibilitychange", onHide);
    };
  }, [reveal]);

  useEffect(() => {
    void reload();
  }, [reload]);

  async function create(event: FormEvent) {
    event.preventDefault();
    setError(null);
    setBusy(true);
    try {
      const created = await createUser(email.trim(), displayName.trim(), role);
      setReveal(created);
      setEmail("");
      setDisplayName("");
      setRole("user");
      await reload();
    } catch (e) {
      setError(e instanceof ApiError && e.status === 409 ? "E-mail already in use." : "Could not create the user.");
    } finally {
      setBusy(false);
    }
  }

  async function toggleStatus(user: AdminUser) {
    if (user.status === "active" && !window.confirm(`Disable ${user.email}? Their sessions end immediately.`)) return;
    setError(null);
    try {
      await setUserStatus(user.id, user.status === "active" ? "disabled" : "active");
      await reload();
    } catch (e) {
      setError(e instanceof ApiError && e.status === 409 ? "At least one active tenant admin must remain." : "Could not update the user.");
    }
  }

  async function reset(user: AdminUser) {
    if (!window.confirm(`Reset the password of ${user.email}? All their sessions end immediately.`)) return;
    setError(null);
    try {
      setReveal(await resetPassword(user.id, user.email));
    } catch (e) {
      setError(e instanceof ApiError && e.status === 409 ? "Enable the user first." : "Could not reset the password.");
    }
  }

  async function copy(password: string) {
    try {
      await navigator.clipboard.writeText(password);
    } catch {
      // Clipboard access can be denied (permissions, insecure context); the password stays
      // visible on screen either way, so this is a convenience, not the only way to read it.
    }
  }

  async function logout() {
    await auth.logout().catch(() => undefined);
    onLogout();
  }

  return (
    <main className="shell">
      <header className="bar">
        <div>
          <p className="eyebrow">Admin · {me.tenantSlug}</p>
          <h1>Users</h1>
        </div>
        <div className="actions">
          <button type="button" className="secondary" onClick={() => navigate("/unlock")}>Vault</button>
          <button type="button" className="secondary" onClick={logout}>Sign out</button>
        </div>
      </header>

      {error && <p role="alert" className="error">{error}</p>}

      <section className="cards">
        <article>
          <h2>Create user</h2>
          <form onSubmit={create} aria-label="Create user">
            <label>E-mail<input name="email" type="email" value={email} onChange={(e) => setEmail(e.target.value)} autoComplete="off" required /></label>
            <label>Display name<input name="display-name" value={displayName} onChange={(e) => setDisplayName(e.target.value)} autoComplete="off" required /></label>
            <label>
              Role
              <select name="role" value={role} onChange={(e) => setRole(e.target.value as AdminRole)}>
                <option value="user">User</option>
                <option value="tenantAdmin">Tenant admin</option>
              </select>
            </label>
            <button type="submit" disabled={busy}>{busy ? "Creating…" : "Create"}</button>
          </form>
        </article>

        <article>
          <h2>All users</h2>
          {users === null && <p className="muted">Loading…</p>}
          {users !== null && users.length === 0 && <p className="muted">No users yet.</p>}
          <ul className="list" aria-label="Users">
            {(users ?? []).map((user) => (
              <li key={user.id}>
                <span>{user.displayName} — {user.email} — {user.role === "tenantAdmin" ? "Tenant admin" : "User"} — {user.status}</span>{" "}
                {user.id !== me.userId && (
                  <span className="actions">
                    <button type="button" className="secondary" onClick={() => toggleStatus(user)}>
                      {user.status === "active" ? "Disable" : "Enable"}
                    </button>
                    {user.status === "active" && (
                      <button type="button" className="secondary" onClick={() => reset(user)}>Reset password</button>
                    )}
                  </span>
                )}
              </li>
            ))}
          </ul>
        </article>

        {reveal && (
          <article aria-label="One-time password">
            <h2>One-time password</h2>
            <p className="muted">Shown once — {reveal.email} must change it at first sign-in. It will not be shown again.</p>
            <p><code data-testid="one-time-password">{reveal.password}</code></p>
            <div className="actions">
              <button type="button" className="secondary" onClick={() => copy(reveal.password)}>Copy</button>
              <button type="button" onClick={() => setReveal(null)}>Done</button>
            </div>
          </article>
        )}
      </section>
    </main>
  );
}
