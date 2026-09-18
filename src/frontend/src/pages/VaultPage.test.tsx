// @vitest-environment jsdom
import { fireEvent, render, screen } from "@testing-library/react";
import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me } from "../api/types";
import { nameAad } from "../app/secretFlow";
import { aeadSeal } from "../crypto/aead";
import { toBase64, utf8Encode } from "../crypto/encoding";
import { KDF_MINIMUM } from "../crypto/kdf";
import { enrol, generateVaultKey, importVaultKey } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault } from "../session/vaultSession";
import { VaultPage } from "./VaultPage";

const me: Me = { userId: "8d1b6a9c-0000-4000-8000-000000000001", tenantId: "t", tenantSlug: "dev", email: "alice@example.test", displayName: "Alice", role: "user", mustChangePassword: false };

afterEach(() => vi.unstubAllGlobals());

function stubEmptyApi() {
  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/secrets")) {
        return new Response("[]", { status: 200 });
      }
      if (url.includes("/members")) {
        return new Response("[]", { status: 200 });
      }
      return new Response("{}", { status: 200 });
    })
  );
}

async function vaultOf(overrides: Partial<UnlockedVault>): Promise<UnlockedVault> {
  const raw = generateVaultKey();
  const key = await importVaultKey(raw);
  return {
    id: "vault-1",
    type: "personal",
    role: "owner",
    status: "open",
    name: "Personal",
    key,
    wrappedVaultKey: new Uint8Array(92),
    ...overrides
  };
}

async function stateWith(vaults: UnlockedVault[], activeVaultId?: string): Promise<UnlockedState> {
  const { unlocked } = await enrol("state builder passphrase", me.userId, KDF_MINIMUM);
  return { me, keyring: unlocked, vaults, activeVaultId: activeVaultId ?? vaults[0]!.id };
}

describe("VaultPage role-based controls", () => {
  it("an Owner sees the create-secret form (Save button)", async () => {
    stubEmptyApi();
    const vault = await vaultOf({ role: "owner" });
    const state = await stateWith([vault]);
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    await screen.findByRole("heading", { name: "Secrets" });
    expect(screen.getByRole("button", { name: "Save" })).toBeInTheDocument();
  }, 30_000);

  it("a Viewer sees no create-secret form and no sharing controls, only the read-only member list", async () => {
    stubEmptyApi();
    const vault = await vaultOf({ type: "shared", role: "viewer", name: "Team" });
    const state = await stateWith([vault]);
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    await screen.findByRole("heading", { name: "Secrets" });
    expect(screen.queryByRole("button", { name: "Save" })).not.toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Look up" })).not.toBeInTheDocument();
    // Read-only member list is still allowed for any member (ADR-0011).
    expect(await screen.findByRole("list", { name: "Members" })).toBeInTheDocument();
  }, 30_000);

  it("an Owner of a shared vault sees the sharing form", async () => {
    stubEmptyApi();
    const vault = await vaultOf({ type: "shared", role: "owner", name: "Team" });
    const state = await stateWith([vault]);
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    expect(await screen.findByRole("button", { name: "Look up" })).toBeInTheDocument();
  }, 30_000);

  it("one secret that does not decrypt is shown as unopenable while the others stay usable", async () => {
    const vault = await vaultOf({ role: "owner" });
    const state = await stateWith([vault]);
    const goodId = "8d1b6a9c-0000-4000-8000-0000000000e1";
    const badId = "8d1b6a9c-0000-4000-8000-0000000000e2";
    const goodName = toBase64(await aeadSeal(vault.key!, utf8Encode("Mail login"), nameAad(me.tenantId, vault.id, goodId)));
    const rows = [
      { id: goodId, vaultId: vault.id, type: "password", nameCiphertext: goodName, latestVersionNo: 1, createdAt: "2026-09-18T00:00:00Z" },
      { id: badId, vaultId: vault.id, type: "password", nameCiphertext: toBase64(new Uint8Array(40)), latestVersionNo: 3, createdAt: "2026-09-18T00:00:00Z" }
    ];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes("/secrets")) {
          return new Response(JSON.stringify(rows), { status: 200 });
        }
        return new Response("[]", { status: 200 });
      })
    );
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    expect(await screen.findByRole("button", { name: "Mail login" })).toBeInTheDocument();
    expect(screen.getByText("(cannot be opened on this device)")).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: /cannot be opened/ })).not.toBeInTheDocument();
    expect(screen.queryByRole("alert")).not.toBeInTheDocument();
    expect(screen.queryByText("No secrets yet.")).not.toBeInTheDocument();
  }, 30_000);

  it("rejects a whitespace-only shared-vault name without a request", async () => {
    stubEmptyApi();
    const vault = await vaultOf({ type: "shared", role: "owner", name: "Team" });
    const state = await stateWith([vault]);
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    fireEvent.click(await screen.findByRole("button", { name: "New shared vault" }));
    fireEvent.change(await screen.findByLabelText("Vault name"), { target: { value: "   " } });
    fireEvent.submit(screen.getByRole("form", { name: "New shared vault" }));
    expect(await screen.findByRole("alert")).toHaveTextContent("Give the vault a name.");
    const posted = (fetch as unknown as ReturnType<typeof vi.fn>).mock.calls.filter(([, init]) => (init as RequestInit | undefined)?.method === "POST");
    expect(posted).toHaveLength(0);
  }, 30_000);

  it("shows a vault selector once there is more than one vault", async () => {
    stubEmptyApi();
    const personal = await vaultOf({ id: "p", type: "personal", role: "owner", name: "Personal" });
    const shared = await vaultOf({ id: "s", type: "shared", role: "editor", name: "Team" });
    const state = await stateWith([personal, shared], "p");
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    expect(await screen.findByLabelText("Vault")).toBeInTheDocument();
  }, 30_000);

  it("an unreadable active vault shows the notice instead of the secret UI, while other vaults stay usable", async () => {
    stubEmptyApi();
    const personal = await vaultOf({ id: "p", type: "personal", role: "owner", name: "Personal" });
    const unreadable = await vaultOf({ id: "s", type: "shared", role: "editor", status: "unreadable", key: null, name: "(cannot be opened on this device)" });
    const state = await stateWith([personal, unreadable], "s");
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    expect(await screen.findByRole("heading", { name: "This vault cannot be opened on this device" })).toBeInTheDocument();
    expect(screen.queryByRole("button", { name: "Save" })).not.toBeInTheDocument();
  }, 30_000);

  it("when every vault is unreadable, shows the page-level notice and no secret UI", async () => {
    stubEmptyApi();
    const unreadable = await vaultOf({ status: "unreadable", key: null, name: "(cannot be opened on this device)" });
    const state = await stateWith([unreadable]);
    render(<VaultPage state={state} onLock={vi.fn()} onLogout={vi.fn()} />);
    expect(await screen.findByRole("heading", { name: "None of your vaults can be opened on this device" })).toBeInTheDocument();
    expect(screen.queryByRole("list", { name: "Secrets" })).not.toBeInTheDocument();
  }, 30_000);
});
