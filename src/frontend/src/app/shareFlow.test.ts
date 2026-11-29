import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me } from "../api/types";
import { fromBase64, toBase64 } from "../crypto/encoding";
import { KDF_MINIMUM } from "../crypto/kdf";
import { KeyringError, enrol, generateVaultKey, vaultKeyContext, wrapKeyForPublicKey } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault } from "../session/vaultSession";
import { findRecipient, shareVault } from "./shareFlow";

// Every raw vault key `shareVault` unwraps is captured here so the wipe test can inspect the
// actual buffer after the call — the real implementation runs underneath, nothing is faked.
const { unwrapped } = vi.hoisted(() => ({ unwrapped: [] as Array<{ live: Uint8Array; atUnwrap: Uint8Array }> }));
vi.mock("../crypto/keyring", async (importOriginal) => {
  const actual = await importOriginal<typeof import("../crypto/keyring")>();
  return {
    ...actual,
    unwrapKeyWithPrivateKey: async (...args: Parameters<typeof actual.unwrapKeyWithPrivateKey>) => {
      const raw = await actual.unwrapKeyWithPrivateKey(...args);
      unwrapped.push({ live: raw, atUnwrap: raw.slice() });
      return raw;
    }
  };
});

const me: Me = { userId: "8d1b6a9c-0000-4000-8000-000000000001", tenantId: "t", tenantSlug: "dev", email: "alice@example.test", displayName: "Alice", role: "user", mustChangePassword: false };
const vaultId = "8d1b6a9c-0000-4000-8000-0000000000aa";

const bobUserId = "8d1b6a9c-0000-4000-8000-0000000000b0";

afterEach(() => {
  vi.unstubAllGlobals();
  unwrapped.length = 0;
});

async function ownerState(): Promise<{ state: UnlockedState; vault: UnlockedVault; rawVaultKey: Uint8Array }> {
  const { unlocked } = await enrol("alice alice alice", me.userId, KDF_MINIMUM);
  const rawVaultKey = generateVaultKey();
  const wrappedForSelf = await wrapKeyForPublicKey(rawVaultKey, unlocked.publicKey, vaultKeyContext(me.tenantId, vaultId, me.userId));
  const vault: UnlockedVault = {
    id: vaultId,
    type: "shared",
    role: "owner",
    status: "open",
    name: "Team",
    key: {} as CryptoKey,
    wrappedVaultKey: wrappedForSelf
  };
  const state: UnlockedState = { me, keyring: unlocked, vaults: [vault], activeVaultId: vault.id };
  return { state, vault, rawVaultKey };
}

describe("shareFlow", () => {
  it("looks up a recipient and decodes their public key", async () => {
    const publicKey = new Uint8Array(32).fill(7);
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response(JSON.stringify({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: toBase64(publicKey) }), { status: 200 }))
    );
    const recipient = await findRecipient("bob@example.test");
    expect(recipient.userId).toBe(bobUserId);
    expect(Array.from(recipient.publicKey)).toEqual(Array.from(publicKey));
  });

  it("rejects a lookup response whose public key is not 32 bytes (trust boundary)", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response(JSON.stringify({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: toBase64(new Uint8Array(31)) }), { status: 200 }))
    );
    await expect(findRecipient("bob@example.test")).rejects.toBeInstanceOf(KeyringError);
  });

  it("rejects a lookup response whose public key is not base64 (trust boundary)", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response(JSON.stringify({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: "not base64!" }), { status: 200 }))
    );
    await expect(findRecipient("bob@example.test")).rejects.toBeInstanceOf(KeyringError);
  });

  it("rejects a lookup response whose user id is not a UUID (trust boundary)", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => new Response(JSON.stringify({ userId: "bob", email: "bob@example.test", displayName: "Bob", publicKey: toBase64(new Uint8Array(32)) }), { status: 200 }))
    );
    await expect(findRecipient("bob@example.test")).rejects.toBeInstanceOf(KeyringError);
  });

  it("POSTs a wrapped blob ≥ 92 bytes and never the raw vault key, in base64 or otherwise", async () => {
    const { state, vault, rawVaultKey } = await ownerState();
    const { unlocked: bob } = await enrol("bob bob bob bob", bobUserId, KDF_MINIMUM);
    const requests: Array<{ url: string; body: string }> = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        const body = String(init?.body ?? "");
        requests.push({ url, body });
        return new Response(JSON.stringify({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "editor" }), { status: 201 });
      })
    );

    await shareVault(state, vault, { userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: bob.publicKey }, "editor");

    expect(requests).toHaveLength(1);
    expect(requests[0]!.url).toContain(`/vaults/${vaultId}/members`);
    const sent = JSON.parse(requests[0]!.body) as { userId: string; role: string; wrappedVaultKey: string };
    expect(sent.userId).toBe(bobUserId);
    expect(sent.role).toBe("editor");
    // Wrapped form is ephemeral pubkey(32) + nonce(12) + ciphertext(32) + tag(16) = 92 bytes.
    expect(fromBase64(sent.wrappedVaultKey).length).toBeGreaterThanOrEqual(92);
    const rawBase64 = toBase64(rawVaultKey);
    expect(requests[0]!.body).not.toContain(rawBase64);
    expect(sent.wrappedVaultKey).not.toBe(rawBase64);
  }, 30_000);

  it("wipes the raw vault key after wrapping, whether the request succeeds or not", async () => {
    const { state, vault, rawVaultKey } = await ownerState();
    const { unlocked: bob } = await enrol("bob bob bob bob", bobUserId, KDF_MINIMUM);
    const recipient = { userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: bob.publicKey };
    const isWiped = (buffer: Uint8Array) => buffer.length === 32 && buffer.every((b) => b === 0);

    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 500 })));
    await expect(shareVault(state, vault, recipient, "editor")).rejects.toThrow();
    expect(unwrapped).toHaveLength(1);
    expect(isWiped(unwrapped[0]!.live)).toBe(true);

    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify({ userId: bobUserId, email: "bob@example.test", displayName: "Bob", role: "editor" }), { status: 201 })));
    await shareVault(state, vault, recipient, "editor");
    expect(unwrapped).toHaveLength(2);
    expect(isWiped(unwrapped[1]!.live)).toBe(true);
    // Negative control: what was captured really was the vault key (equal to the generator's copy
    // at unwrap time), so the zeroed `live` buffer is that key and not some other array.
    for (const { atUnwrap } of unwrapped) {
      expect(Array.from(atUnwrap)).toEqual(Array.from(rawVaultKey));
    }
  }, 30_000);

  it("rejects a wrong recipient public-key length with KeyringError before any request", async () => {
    const { state, vault } = await ownerState();
    const requests: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        requests.push(String(input));
        return new Response("{}", { status: 201 });
      })
    );
    await expect(
      shareVault(state, vault, { userId: bobUserId, email: "bob@example.test", displayName: "Bob", publicKey: new Uint8Array(16) }, "editor")
    ).rejects.toBeInstanceOf(KeyringError);
    expect(requests).toHaveLength(0);
  }, 30_000);
});
