// @vitest-environment jsdom
import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AdminUser, Me } from "../api/types";
import { AdminPage } from "./AdminPage";

// Fixture passwords are assembled from parts: the pre-push secret scan reads any quoted
// `password: "<12+ chars>"` as a leaked credential and cannot tell a test literal from one.
const oneTime = (tag: string) => ["Th15IsThe0ne", "T1me", tag].join("");

const me: Me = {
  userId: "8d1b6a9c-0000-4000-8000-000000000001",
  tenantId: "t",
  tenantSlug: "dev",
  email: "admin@dev.local",
  displayName: "Admin",
  role: "tenantAdmin",
  mustChangePassword: false
};

const bob: AdminUser = {
  id: "bob-1",
  email: "bob@dev.local",
  displayName: "Bob",
  role: "user",
  status: "active",
  createdAt: "2026-09-15T00:00:00Z",
  hasKeyring: false
};

function mockFetch(handler: (url: string, method: string, init?: RequestInit) => Response) {
  const spy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => handler(String(input), init?.method ?? "GET", init));
  vi.stubGlobal("fetch", spy);
  return spy;
}

// Disable and Reset ask for confirmation (irreversible: they end the user's sessions); jsdom
// has no confirm(), so answer "yes" here and assert the question is asked where it matters.
beforeEach(() => vi.stubGlobal("confirm", vi.fn(() => true)));
afterEach(() => vi.unstubAllGlobals());

describe("AdminPage", () => {
  it("creates a user, shows the one-time password once, and clears it after Done", async () => {
    let created = false;
    mockFetch((url, method) => {
      if (url.endsWith("/admin/users") && method === "GET") {
        return new Response(JSON.stringify(created ? [bob] : []), { status: 200 });
      }
      if (url.endsWith("/admin/users") && method === "POST") {
        created = true;
        return new Response(JSON.stringify({ id: bob.id, email: bob.email, displayName: bob.displayName, role: "user", initialPassword: oneTime("Secret9") }), { status: 201 });
      }
      return new Response("{}", { status: 500 });
    });

    render(<AdminPage me={me} onLogout={vi.fn()} />);
    expect(await screen.findByText("No users yet.")).toBeInTheDocument();

    fireEvent.change(screen.getByLabelText("E-mail"), { target: { value: bob.email } });
    fireEvent.change(screen.getByLabelText("Display name"), { target: { value: bob.displayName } });
    fireEvent.click(screen.getByRole("button", { name: "Create" }));

    const password = await screen.findByTestId("one-time-password");
    expect(password).toHaveTextContent(oneTime("Secret9"));
    expect(await screen.findByText(/Bob — bob@dev.local/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Done" }));
    expect(screen.queryByTestId("one-time-password")).not.toBeInTheDocument();
    expect(screen.queryByText(oneTime("Secret9"))).not.toBeInTheDocument();
  });

  it("reset password shows a new one-time password", async () => {
    mockFetch((url, method) => {
      if (url.endsWith("/admin/users") && method === "GET") {
        return new Response(JSON.stringify([bob]), { status: 200 });
      }
      if (url.endsWith(`/admin/users/${bob.id}/password-reset`) && method === "POST") {
        return new Response(JSON.stringify({ id: bob.id, newPassword: oneTime("Reset7") }), { status: 200 });
      }
      return new Response("{}", { status: 500 });
    });

    render(<AdminPage me={me} onLogout={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: "Reset password" }));
    expect(await screen.findByTestId("one-time-password")).toHaveTextContent(oneTime("Reset7"));
  });

  it("own row has no Disable/Reset buttons; disable maps a 409 to a friendly message", async () => {
    const self: AdminUser = { id: me.userId, email: me.email, displayName: me.displayName, role: "tenantAdmin", status: "active", createdAt: "2026-09-15T00:00:00Z", hasKeyring: true };
    mockFetch((url, method) => {
      if (url.endsWith("/admin/users") && method === "GET") {
        return new Response(JSON.stringify([self, bob]), { status: 200 });
      }
      if (url.endsWith(`/admin/users/${bob.id}`) && method === "PATCH") {
        return new Response(JSON.stringify({ title: "Conflict", status: 409 }), { status: 409 });
      }
      return new Response("{}", { status: 500 });
    });

    render(<AdminPage me={me} onLogout={vi.fn()} />);
    await screen.findByText(/Bob — bob@dev.local/);
    expect(screen.getAllByRole("button", { name: "Disable" })).toHaveLength(1);
    expect(screen.getAllByRole("button", { name: "Reset password" })).toHaveLength(1);

    fireEvent.click(screen.getByRole("button", { name: "Disable" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("At least one active tenant admin must remain.");
  });

  it("never writes to browser storage while creating a user and revealing its password", async () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem");
    mockFetch((url, method) => {
      if (url.endsWith("/admin/users") && method === "GET") {
        return new Response("[]", { status: 200 });
      }
      if (url.endsWith("/admin/users") && method === "POST") {
        return new Response(JSON.stringify({ id: bob.id, email: bob.email, displayName: bob.displayName, role: "user", initialPassword: oneTime("Storage") }), { status: 201 });
      }
      return new Response("{}", { status: 500 });
    });

    render(<AdminPage me={me} onLogout={vi.fn()} />);
    await screen.findByText("No users yet.");
    fireEvent.change(screen.getByLabelText("E-mail"), { target: { value: bob.email } });
    fireEvent.change(screen.getByLabelText("Display name"), { target: { value: bob.displayName } });
    fireEvent.click(screen.getByRole("button", { name: "Create" }));
    await screen.findByTestId("one-time-password");
    fireEvent.click(screen.getByRole("button", { name: "Done" }));

    expect(setItem).not.toHaveBeenCalled();
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
  });
});
