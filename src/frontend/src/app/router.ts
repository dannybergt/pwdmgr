import { useEffect, useState } from "react";

/** Five routes, no library: /login, /password, /unlock, /vault, /admin. */
export type Route = "/login" | "/password" | "/unlock" | "/vault" | "/admin";

function normalise(path: string): Route {
  return path === "/password" || path === "/unlock" || path === "/vault" || path === "/admin" ? path : "/login";
}

/** State-driven redirects replace the entry so Back never lands on a screen the state forbids. */
export function navigate(route: Route): void {
  if (window.location.pathname !== route) {
    window.history.replaceState(null, "", route);
  }
  window.dispatchEvent(new PopStateEvent("popstate"));
}

export function useRoute(): Route {
  const [route, setRoute] = useState<Route>(() => normalise(window.location.pathname));
  useEffect(() => {
    const onPop = () => setRoute(normalise(window.location.pathname));
    window.addEventListener("popstate", onPop);
    return () => window.removeEventListener("popstate", onPop);
  }, []);
  return route;
}
