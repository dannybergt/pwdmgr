// @vitest-environment jsdom
import { render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import { App } from "./App";
import * as session from "./session/vaultSession";

function mockFetch(handler: (url: string, method: string) => Response) {
  const spy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => handler(String(input), init?.method ?? "GET"));
  vi.stubGlobal("fetch", spy);
  return spy;
}

function setPath(path: string) {
  window.history.replaceState(null, "", path);
}

afterEach(() => {
  vi.unstubAllGlobals();
  session.lock();
  setPath("/");
});

describe("App router (router reading A)", () => {
  it("a pending password change forces /password even when /vault is requested", async () => {
    setPath("/vault");
    mockFetch((url) =>
      url.endsWith("/auth/me")
        ? new Response(JSON.stringify({ userId: "u1", tenantId: "t", tenantSlug: "dev", email: "bob@dev.local", displayName: "Bob", role: "user", mustChangePassword: true }), { status: 200 })
        : new Response("{}", { status: 500 })
    );
    render(<App />);
    expect(await screen.findByRole("heading", { name: "Set a new password" })).toBeInTheDocument();
    // navigate() runs in a passive effect after the first commit — wait for it instead of reading synchronously.
    await waitFor(() => expect(window.location.pathname).toBe("/password"));
  });

  it("a tenant admin reaches /admin while the vault is still locked", async () => {
    setPath("/admin");
    mockFetch((url) => {
      if (url.endsWith("/auth/me")) {
        return new Response(JSON.stringify({ userId: "a1", tenantId: "t", tenantSlug: "dev", email: "admin@dev.local", displayName: "Admin", role: "tenantAdmin", mustChangePassword: false }), { status: 200 });
      }
      if (url.endsWith("/admin/users")) {
        return new Response("[]", { status: 200 });
      }
      return new Response("{}", { status: 500 });
    });
    render(<App />);
    expect(await screen.findByRole("heading", { name: "Users" })).toBeInTheDocument();
    expect(window.location.pathname).toBe("/admin");
  });

  it("a non-admin at /admin is redirected client-side from me.role, without any admin API call", async () => {
    setPath("/admin");
    const spy = mockFetch((url) => {
      if (url.endsWith("/auth/me")) {
        return new Response(JSON.stringify({ userId: "u2", tenantId: "t", tenantSlug: "dev", email: "carol@dev.local", displayName: "Carol", role: "user", mustChangePassword: false }), { status: 200 });
      }
      if (url.endsWith("/me/keyring")) {
        return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404 });
      }
      if (url.endsWith("/vaults")) {
        return new Response("[]", { status: 200 });
      }
      return new Response("{}", { status: 500 });
    });
    render(<App />);
    expect(await screen.findByRole("heading", { name: "Create your vault passphrase" })).toBeInTheDocument();
    expect(window.location.pathname).toBe("/unlock");
    expect(screen.queryByRole("button", { name: "Admin" })).not.toBeInTheDocument();
    expect(spy.mock.calls.some(([url]) => String(url).includes("/admin/users"))).toBe(false);
  });

  it("shows the Admin link on the unlock screen for a tenant admin", async () => {
    setPath("/unlock");
    mockFetch((url) => {
      if (url.endsWith("/auth/me")) {
        return new Response(JSON.stringify({ userId: "a2", tenantId: "t", tenantSlug: "dev", email: "admin2@dev.local", displayName: "Admin Two", role: "tenantAdmin", mustChangePassword: false }), { status: 200 });
      }
      if (url.endsWith("/me/keyring")) {
        return new Response(JSON.stringify({ title: "Not Found", status: 404 }), { status: 404 });
      }
      if (url.endsWith("/vaults")) {
        return new Response("[]", { status: 200 });
      }
      return new Response("{}", { status: 500 });
    });
    render(<App />);
    expect(await screen.findByRole("heading", { name: "Create your vault passphrase" })).toBeInTheDocument();
    await waitFor(() => expect(screen.getByRole("button", { name: "Admin" })).toBeInTheDocument());
  });
});
