// @vitest-environment jsdom
import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me } from "../api/types";
import { toBase64 } from "../crypto/encoding";
import { KDF_MINIMUM } from "../crypto/kdf";
import { enrol, generateVaultKey, vaultKeyContext, wrapKeyForPublicKey } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault } from "../session/vaultSession";
import { SharePanel } from "./SharePanel";

const me: Me = { userId: "8d1b6a9c-0000-4000-8000-000000000001", tenantId: "t", tenantSlug: "dev", email: "alice@example.test", displayName: "Alice", role: "user", mustChangePassword: false };
const vaultId = "8d1b6a9c-0000-4000-8000-0000000000aa";
const bobUserId = "8d1b6a9c-0000-4000-8000-0000000000b0";

afterEach(() => vi.unstubAllGlobals());

async function ownerFixture(): Promise<{ state: UnlockedState; vault: UnlockedVault }> {
  const { unlocked } = await enrol("alice alice alice", me.userId, KDF_MINIMUM);
  const rawVaultKey = generateVaultKey();
  const wrappedForSelf = await wrapKeyForPublicKey(rawVaultKey, unlocked.publicKey, vaultKeyContext(me.tenantId, vaultId, me.userId));
  const vault: UnlockedVault = { id: vaultId, type: "shared", role: "owner", status: "open", name: "Team", key: {} as CryptoKey, wrappedVaultKey: wrappedForSelf };
  return { state: { me, keyring: unlocked, vaults: [vault], activeVaultId: vault.id }, vault };
}

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), { status });
}

describe("SharePanel", () => {
  it("looks up a colleague, shows their fingerprint, and shares the vault with the chosen role", async () => {
    const { state, vault } = await ownerFixture();
    const bobPublicKey = new Uint8Array(32).fill(9);
    const calls: Array<{ method: string; url: string; body: string }> = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = init?.method ?? "GET";
        calls.push({ method, url, body: String(init?.body ?? "") });
        if (url.includes("/members") && method === "GET") {
          return jsonResponse([]);
        }
        if (url.includes("/users/lookup")) {
          return jsonResponse({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: toBase64(bobPublicKey) });
        }
        if (url.includes("/members") && method === "POST") {
          return jsonResponse({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "editor" }, 201);
        }
        return jsonResponse({});
      })
    );

    render(<SharePanel state={state} vault={vault} onLeft={vi.fn()} />);
    fireEvent.change(await screen.findByLabelText("E-mail"), { target: { value: "bob@example.test" } });
    fireEvent.click(screen.getByRole("button", { name: "Look up" }));

    expect(await screen.findByTestId("candidate-fingerprint")).toHaveTextContent("Fingerprint:");
    expect(screen.getByText(/Bob/)).toBeInTheDocument();

    fireEvent.click(screen.getByRole("button", { name: "Share" }));
    await waitFor(() => expect(calls.some((c) => c.method === "POST" && c.url.includes("/members"))).toBe(true));
    const post = calls.find((c) => c.method === "POST" && c.url.includes("/members"))!;
    const sent = JSON.parse(post.body) as { userId: string; role: string; wrappedVaultKey: string };
    expect(sent.userId).toBe(bobUserId);
    expect(sent.role).toBe("editor");
    expect(sent.wrappedVaultKey.length).toBeGreaterThan(100);
  }, 30_000);

  it("an Owner can change a member's role and remove them", async () => {
    const { state, vault } = await ownerFixture();
    const calls: Array<{ method: string; url: string; body: string }> = [];
    let removed = false;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = init?.method ?? "GET";
        calls.push({ method, url, body: String(init?.body ?? "") });
        if (url.includes("/members") && method === "GET") {
          return jsonResponse(removed ? [] : [{ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "editor" }]);
        }
        if (method === "PATCH") {
          return jsonResponse({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "viewer" });
        }
        if (method === "DELETE") {
          removed = true;
          return new Response(null, { status: 204 });
        }
        return jsonResponse({});
      })
    );

    render(<SharePanel state={state} vault={vault} onLeft={vi.fn()} />);
    const roleSelect = await screen.findByLabelText("Role of bob@example.test");
    fireEvent.change(roleSelect, { target: { value: "viewer" } });
    await waitFor(() => expect(calls.some((c) => c.method === "PATCH")).toBe(true));

    fireEvent.click(screen.getByRole("button", { name: "Remove" }));
    await waitFor(() => expect(calls.some((c) => c.method === "DELETE")).toBe(true));
    await waitFor(() => expect(screen.queryByText(/Bob/)).not.toBeInTheDocument());
  }, 30_000);

  it("tells 'no such user' (404), 'too many lookups' (429) and a malformed key record apart", async () => {
    const { state, vault } = await ownerFixture();
    let lookupResponse: () => Response = () => jsonResponse({ title: "Not Found" }, 404);
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes("/members")) {
          return jsonResponse([]);
        }
        if (url.includes("/users/lookup")) {
          return lookupResponse();
        }
        return jsonResponse({});
      })
    );
    render(<SharePanel state={state} vault={vault} onLeft={vi.fn()} />);
    const email = await screen.findByLabelText("E-mail");
    const lookUp = () => fireEvent.click(screen.getByRole("button", { name: "Look up" }));
    fireEvent.change(email, { target: { value: "bob@example.test" } });

    lookUp();
    expect(await screen.findByRole("alert")).toHaveTextContent("No such user in this tenant");

    lookupResponse = () => jsonResponse({ title: "Too Many Requests" }, 429);
    lookUp();
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("Too many lookups"));

    lookupResponse = () => jsonResponse({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: toBase64(new Uint8Array(16)) });
    lookUp();
    await waitFor(() => expect(screen.getByRole("alert")).toHaveTextContent("unusable key record"));
    expect(screen.queryByTestId("candidate-fingerprint")).not.toBeInTheDocument();
  }, 30_000);

  it("a 409 on a role change shows the server's reason, not the generic text", async () => {
    const { state, vault } = await ownerFixture();
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = init?.method ?? "GET";
        if (url.includes("/members") && method === "GET") {
          return jsonResponse([{ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "owner" }]);
        }
        if (method === "PATCH") {
          return jsonResponse({ title: "A shared vault keeps at least one Owner." }, 409);
        }
        return jsonResponse({});
      })
    );
    render(<SharePanel state={state} vault={vault} onLeft={vi.fn()} />);
    fireEvent.change(await screen.findByLabelText("Role of bob@example.test"), { target: { value: "viewer" } });
    expect(await screen.findByRole("alert")).toHaveTextContent("A shared vault keeps at least one Owner.");
  }, 30_000);

  it("a non-owner sees a Leave vault button, not owner controls, and it calls onLeft", async () => {
    const { state, vault: ownerVault } = await ownerFixture();
    const vault: UnlockedVault = { ...ownerVault, role: "editor" };
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const method = init?.method ?? "GET";
        if (url.includes("/members") && method === "GET") {
          return jsonResponse([{ userId: me.userId, email: me.email, displayName: me.displayName, role: "editor" }]);
        }
        if (method === "DELETE") {
          return new Response(null, { status: 204 });
        }
        return jsonResponse({});
      })
    );
    const onLeft = vi.fn();
    render(<SharePanel state={state} vault={vault} onLeft={onLeft} />);
    const leaveButton = await screen.findByRole("button", { name: "Leave vault" });
    expect(screen.queryByRole("button", { name: "Look up" })).not.toBeInTheDocument();
    fireEvent.click(leaveButton);
    await waitFor(() => expect(onLeft).toHaveBeenCalledTimes(1));
  }, 30_000);
});
