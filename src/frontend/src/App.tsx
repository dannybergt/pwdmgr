import { useEffect, useState } from "react";
import { onUnauthorized } from "./api/client";
import { auth } from "./api/endpoints";
import type { Me } from "./api/types";
import { navigate, useRoute } from "./app/router";
import { AdminPage } from "./pages/AdminPage";
import { ChangePasswordPage } from "./pages/ChangePasswordPage";
import { LoginPage } from "./pages/LoginPage";
import { UnlockPage } from "./pages/UnlockPage";
import { VaultPage } from "./pages/VaultPage";
import * as session from "./session/vaultSession";

/**
 * Screen selection follows three facts: is there a server session (cookie, checked via
 * /auth/me), does that session have a pending forced password change, and is the vault unlocked
 * (in-memory key). A 401 from any call drops the session; `mustChangePassword` always wins over
 * everything else — `/password` is the only reachable target while it is set (router reading A).
 * `/admin` is reachable for a `tenantAdmin` regardless of unlock state; a non-admin is bounced
 * off it client-side from `me.role` alone (no API call — the server would answer 403 anyway if
 * someone forged the request).
 */
export function App() {
  const route = useRoute();
  const [me, setMe] = useState<Me | null | undefined>(undefined);
  const [unlocked, setUnlocked] = useState(session.current());

  useEffect(() => session.subscribe(() => setUnlocked(session.current())), []);

  useEffect(() => {
    auth.me().then(setMe, () => setMe(null));
  }, []);

  useEffect(
    () =>
      onUnauthorized(() => {
        session.lock();
        setMe(null);
        navigate("/login");
      }),
    []
  );

  useEffect(() => {
    // Re-arm the idle timer at most once per second; mousemove fires far more often.
    let last = 0;
    const touch = () => {
      const now = Date.now();
      if (now - last > 1000) {
        last = now;
        session.touch();
      }
    };
    // bfcache / tab freeze could keep the unlocked keys alive with a paused timer: lock on the way out.
    const onHide = () => session.lock();
    for (const type of ["mousemove", "keydown", "click", "touchstart"]) {
      window.addEventListener(type, touch, { passive: true });
    }
    window.addEventListener("pagehide", onHide);
    return () => {
      for (const type of ["mousemove", "keydown", "click", "touchstart"]) {
        window.removeEventListener(type, touch);
      }
      window.removeEventListener("pagehide", onHide);
    };
  }, []);

  useEffect(() => {
    if (me === undefined) {
      return;
    }
    if (me === null) {
      if (route !== "/login") {
        navigate("/login");
      }
      return;
    }
    if (me.mustChangePassword) {
      if (route !== "/password") {
        navigate("/password");
      }
      return;
    }
    if (route === "/admin") {
      if (me.role !== "tenantAdmin") {
        navigate(unlocked ? "/vault" : "/unlock");
      }
      return;
    }
    const target = unlocked ? "/vault" : "/unlock";
    if (route !== target) {
      navigate(target);
    }
  }, [me, unlocked, route]);

  const logout = () => {
    session.lock();
    setMe(null);
  };

  if (me === undefined) {
    return <main className="shell narrow"><p className="muted">Loading…</p></main>;
  }
  if (me === null) {
    return <LoginPage onLoggedIn={setMe} />;
  }
  if (me.mustChangePassword) {
    return <ChangePasswordPage me={me} onChanged={setMe} onLogout={logout} />;
  }
  if (route === "/admin" && me.role === "tenantAdmin") {
    return <AdminPage me={me} onLogout={logout} />;
  }
  if (!unlocked) {
    return <UnlockPage me={me} onUnlocked={session.unlock} onLogout={logout} />;
  }
  return <VaultPage state={unlocked} onLock={session.lock} onLogout={logout} />;
}
