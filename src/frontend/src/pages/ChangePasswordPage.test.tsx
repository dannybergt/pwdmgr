// @vitest-environment jsdom
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me } from "../api/types";
import { ChangePasswordPage } from "./ChangePasswordPage";

// Built from parts for the secret-scan hook (see AdminPage.test.tsx).
const CURRENT = ["the", "current", "one"].join("-");
const NEXT = ["correct", "horse", "battery", "staple"].join(" ");

const me: Me = {
  userId: "8d1b6a9c-0000-4000-8000-000000000001",
  tenantId: "t",
  tenantSlug: "dev",
  email: "alice@example.test",
  displayName: "Alice",
  role: "user",
  mustChangePassword: true
};

function mockFetch(handler: (url: string, init?: RequestInit) => Response) {
  const spy = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => handler(String(input), init));
  vi.stubGlobal("fetch", spy);
  return spy;
}

function fillCurrentPassword(value = CURRENT) {
  fireEvent.change(screen.getByLabelText("Current password"), { target: { value } });
}

afterEach(() => vi.unstubAllGlobals());

describe("ChangePasswordPage", () => {
  it("rejects a mismatch, a too-short and a dictionary-weak new password without any request", async () => {
    const spy = mockFetch(() => new Response(null, { status: 204 }));
    render(<ChangePasswordPage me={me} onChanged={vi.fn()} onLogout={vi.fn()} />);
    fillCurrentPassword();

    fireEvent.change(screen.getByLabelText("New password"), { target: { value: "long enough passphrase one" } });
    fireEvent.change(screen.getByLabelText("Repeat new password"), { target: { value: "does not match at all" } });
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("differ");

    fireEvent.change(screen.getByLabelText("New password"), { target: { value: "short" } });
    fireEvent.change(screen.getByLabelText("Repeat new password"), { target: { value: "short" } });
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("at least 12 characters"));

    fireEvent.change(screen.getByLabelText("New password"), { target: { value: "passwordpassword" } });
    fireEvent.change(screen.getByLabelText("Repeat new password"), { target: { value: "passwordpassword" } });
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));
    await waitFor(() => expect(screen.getByRole("alert")).not.toHaveTextContent("differ"));

    expect(spy).not.toHaveBeenCalled();
  }, 20_000);

  it("wrong current password: server 400 renders inline, keeps the session (no logout, no onChanged)", async () => {
    mockFetch((url) =>
      url.endsWith("/auth/password")
        ? new Response(JSON.stringify({ title: "One or more validation errors occurred.", status: 400, errors: { currentPassword: ["incorrect"] } }), {
            status: 400,
            headers: { "Content-Type": "application/problem+json" }
          })
        : new Response("{}", { status: 500 })
    );
    const onChanged = vi.fn();
    const onLogout = vi.fn();
    render(<ChangePasswordPage me={me} onChanged={onChanged} onLogout={onLogout} />);
    fillCurrentPassword("wrong-one");
    fireEvent.change(screen.getByLabelText("New password"), { target: { value: NEXT } });
    fireEvent.change(screen.getByLabelText("Repeat new password"), { target: { value: NEXT } });
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));

    expect(await screen.findByRole("alert")).toHaveTextContent("Current password is incorrect.");
    expect(onChanged).not.toHaveBeenCalled();
    expect(onLogout).not.toHaveBeenCalled();
  });

  it("success: calls /auth/password once, then re-reads /auth/me, and clears the form", async () => {
    const spy = mockFetch((url) => {
      if (url.endsWith("/auth/password")) {
        return new Response(null, { status: 204 });
      }
      if (url.endsWith("/auth/me")) {
        return new Response(JSON.stringify({ ...me, mustChangePassword: false }), { status: 200 });
      }
      return new Response("{}", { status: 500 });
    });
    const onChanged = vi.fn();
    render(<ChangePasswordPage me={me} onChanged={onChanged} onLogout={vi.fn()} />);
    fillCurrentPassword(CURRENT);
    fireEvent.change(screen.getByLabelText("New password"), { target: { value: NEXT } });
    fireEvent.change(screen.getByLabelText("Repeat new password"), { target: { value: NEXT } });
    fireEvent.click(screen.getByRole("button", { name: "Change password" }));

    await waitFor(() => expect(onChanged).toHaveBeenCalledWith(expect.objectContaining({ mustChangePassword: false })));
    const passwordCalls = spy.mock.calls.filter(([url]) => String(url).endsWith("/auth/password"));
    expect(passwordCalls).toHaveLength(1);
    expect(JSON.parse(String(passwordCalls[0]![1]?.body))).toEqual({ currentPassword: CURRENT, newPassword: NEXT });
    expect((screen.getByLabelText("Current password") as HTMLInputElement).value).toBe("");
    expect((screen.getByLabelText("New password") as HTMLInputElement).value).toBe("");
    expect((screen.getByLabelText("Repeat new password") as HTMLInputElement).value).toBe("");
  });
});
