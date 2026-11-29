import { type FormEvent, useState } from "react";
import { ApiError } from "../api/client";
import { auth } from "../api/endpoints";
import type { Me } from "../api/types";
import { MIN_PASSPHRASE_LENGTH } from "../app/passphraseRules";

/**
 * Forced login-password change (ADR-0010); a voluntary change has no entry point yet. The server is the boundary that
 * matters (12..1024 chars); the client also runs the zxcvbn-backed policy so a weak password
 * never leaves the browser only to bounce back. A 400 (wrong current password) renders inline
 * and keeps the session — it is not a 401, so `onUnauthorized` never fires and nobody is logged
 * out for typing the wrong current password (K-2).
 */
export function ChangePasswordPage({ me, onChanged, onLogout }: { me: Me; onChanged: (me: Me) => void; onLogout: () => void }) {
  const [currentPassword, setCurrentPassword] = useState("");
  const [newPassword, setNewPassword] = useState("");
  const [confirm, setConfirm] = useState("");
  const [error, setError] = useState<string | null>(null);
  const [busy, setBusy] = useState(false);

  async function submit(event: FormEvent) {
    event.preventDefault();
    setError(null);

    // The strength dictionaries (~1 MB) load only when someone actually submits.
    const { passphraseProblem } = await import("../app/passphrasePolicy");
    const problem = passphraseProblem(newPassword, [me.email, me.displayName, me.tenantSlug, me.email.split("@")[0] ?? ""]);
    if (problem) {
      // Same policy as the vault passphrase; this page is about the login password, so say so.
      setError(problem.replaceAll("passphrase", "password"));
      return;
    }
    if (newPassword !== confirm) {
      setError("The two new passwords differ.");
      return;
    }

    setBusy(true);
    try {
      await auth.changePassword(currentPassword, newPassword);
      setCurrentPassword("");
      setNewPassword("");
      setConfirm("");
    } catch (e) {
      setError(describeError(e));
      setBusy(false);
      return;
    }
    try {
      onChanged(await auth.me());
    } catch {
      // The change went through; only the re-read failed. Reloading re-reads /auth/me and
      // routes on the fresh flag instead of leaving the user with stale "must change" state.
      window.location.reload();
    } finally {
      setBusy(false);
    }
  }

  async function logout() {
    await auth.logout().catch(() => undefined);
    onLogout();
  }

  return (
    <main className="shell narrow">
      <h1>Set a new password</h1>
      <p className="muted">
        Your login password must be changed before you can continue. Signed in as {me.email} ({me.tenantSlug}).{" "}
        <button type="button" className="link" onClick={logout}>Sign out</button>
      </p>
      <form onSubmit={submit} aria-label="Change password">
        <label>
          Current password
          <input
            name="current-password"
            type="password"
            value={currentPassword}
            onChange={(e) => setCurrentPassword(e.target.value)}
            autoComplete="current-password"
            required
          />
        </label>
        <label>
          New password
          <input
            name="new-password"
            type="password"
            value={newPassword}
            onChange={(e) => setNewPassword(e.target.value)}
            autoComplete="new-password"
            minLength={MIN_PASSPHRASE_LENGTH}
            required
          />
        </label>
        <label>
          Repeat new password
          <input
            name="confirm-password"
            type="password"
            value={confirm}
            onChange={(e) => setConfirm(e.target.value)}
            autoComplete="new-password"
            required
          />
        </label>
        {error && <p role="alert" className="error">{error}</p>}
        <button type="submit" disabled={busy}>{busy ? "Changing…" : "Change password"}</button>
      </form>
    </main>
  );
}

function describeError(e: unknown): string {
  if (e instanceof ApiError && e.status === 400) {
    if (e.errors.currentPassword) {
      return "Current password is incorrect.";
    }
    return Object.values(e.errors)[0]?.[0] ?? "Could not change your password. Please try again.";
  }
  if (e instanceof ApiError && e.status === 429) {
    return "Too many attempts. Please wait a minute.";
  }
  return "Could not change your password. Please try again.";
}
