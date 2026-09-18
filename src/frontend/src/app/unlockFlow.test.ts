import { afterEach, describe, expect, it, vi } from "vitest";
import type { Me, VaultWire } from "../api/types";
import { aeadSeal } from "../crypto/aead";
import { toBase64, utf8Encode } from "../crypto/encoding";
import { KDF_MINIMUM } from "../crypto/kdf";
import { KeyringError, enrol, generateVaultKey, importVaultKey, vaultKeyContext, wrapKeyForPublicKey } from "../crypto/keyring";
import { unlockWithPassphrase, vaultNameAad } from "./unlockFlow";

const me: Me = { userId: "8d1b6a9c-0000-4000-8000-000000000001", tenantId: "t", tenantSlug: "dev", email: "a@b.c", displayName: "A", role: "user", mustChangePassword: false };

function stubVaultCreatePost(posted: Array<{ url: string; body: unknown }>) {
  return vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = String(input);
    if (url.endsWith("/vaults") && init?.method === "POST") {
      const body = JSON.parse(String(init.body)) as { id: string; type: string; nameCiphertext: string; wrappedVaultKey: string };
      posted.push({ url, body });
      return new Response(JSON.stringify({ ...body, cryptoVersion: 1, keyVersion: 1, role: "owner" }), { status: 201 });
    }
    return new Response("{}", { status: 500 });
  });
}

afterEach(() => vi.unstubAllGlobals());

describe("unlockWithPassphrase", () => {
  it("creates the personal vault when the keyring exists but no vault does (interrupted enrolment)", async () => {
    const { record } = await enrol("interrupted enrolment passphrase", me.userId, KDF_MINIMUM);
    const wire = {
      cryptoVersion: 1,
      kdf: { algorithm: "argon2id", ...record.kdfParams },
      kdfSalt: toBase64(record.kdfSalt),
      publicKey: toBase64(record.publicKey),
      encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
    };
    const posted: Array<{ url: string; body: unknown }> = [];
    vi.stubGlobal("fetch", stubVaultCreatePost(posted));

    const state = await unlockWithPassphrase("interrupted enrolment passphrase", me, wire, []);
    expect(state.vaults).toHaveLength(1);
    expect(state.vaults[0]!.name).toBe("Personal");
    expect(state.vaults[0]!.status).toBe("open");
    expect(state.activeVaultId).toBe(state.vaults[0]!.id);
    expect(posted).toHaveLength(1);
    const body = posted[0]!.body as { id: string; type: string; wrappedVaultKey: string };
    expect(body.id).toBe(state.vaults[0]!.id);
    expect(body.type).toBe("personal");
    expect(body.wrappedVaultKey.length).toBeGreaterThan(100);
  }, 30_000);

  it("isolates a corrupt vault: other vaults open, the corrupt one is 'unreadable', no passphrase error", async () => {
    const { record, unlocked } = await enrol("multi vault passphrase", me.userId, KDF_MINIMUM);
    const wire = {
      cryptoVersion: 1,
      kdf: { algorithm: "argon2id", ...record.kdfParams },
      kdfSalt: toBase64(record.kdfSalt),
      publicKey: toBase64(record.publicKey),
      encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
    };

    // A real, openable personal vault.
    const goodVaultId = "8d1b6a9c-0000-4000-8000-0000000000aa";
    const rawKey = generateVaultKey();
    const vaultKey = await importVaultKey(rawKey);
    const wrappedGood = await wrapKeyForPublicKey(rawKey, unlocked.publicKey, vaultKeyContext(me.tenantId, goodVaultId, me.userId));
    const nameCiphertext = await aeadSeal(vaultKey, utf8Encode("Personal"), vaultNameAad(me.tenantId, goodVaultId));

    // A shared vault whose wrapped key is garbage (corrupt blob / poisoned grant, [K-4]).
    const badVaultId = "8d1b6a9c-0000-4000-8000-0000000000bb";

    const vaultList: VaultWire[] = [
      { id: goodVaultId, type: "personal", nameCiphertext: toBase64(nameCiphertext), cryptoVersion: 1, keyVersion: 1, wrappedVaultKey: toBase64(wrappedGood), role: "owner" },
      { id: badVaultId, type: "shared", nameCiphertext: toBase64(nameCiphertext), cryptoVersion: 1, keyVersion: 1, wrappedVaultKey: toBase64(new Uint8Array(100)), role: "editor" }
    ];

    const state = await unlockWithPassphrase("multi vault passphrase", me, wire, vaultList);
    expect(state.vaults).toHaveLength(2);
    const good = state.vaults.find((v) => v.id === goodVaultId)!;
    const bad = state.vaults.find((v) => v.id === badVaultId)!;
    expect(good.status).toBe("open");
    expect(good.name).toBe("Personal");
    expect(bad.status).toBe("unreadable");
    expect(bad.key).toBeNull();
    // The active vault is the one that actually opened.
    expect(state.activeVaultId).toBe(goodVaultId);
  }, 30_000);

  it("an unknown vault type from the server is treated as shared, never as personal", async () => {
    const { record, unlocked } = await enrol("unknown type passphrase", me.userId, KDF_MINIMUM);
    const wire = {
      cryptoVersion: 1,
      kdf: { algorithm: "argon2id", ...record.kdfParams },
      kdfSalt: toBase64(record.kdfSalt),
      publicKey: toBase64(record.publicKey),
      encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
    };
    const personalId = "8d1b6a9c-0000-4000-8000-0000000000dd";
    const oddId = "8d1b6a9c-0000-4000-8000-0000000000ee";
    const vaultList: VaultWire[] = [];
    for (const [id, type, name] of [
      [personalId, "personal", "Personal"],
      [oddId, "archive", "Odd"]
    ] as const) {
      const rawKey = generateVaultKey();
      const wrapped = await wrapKeyForPublicKey(rawKey, unlocked.publicKey, vaultKeyContext(me.tenantId, id, me.userId));
      const nameCiphertext = await aeadSeal(await importVaultKey(rawKey), utf8Encode(name), vaultNameAad(me.tenantId, id));
      vaultList.push({ id, type, nameCiphertext: toBase64(nameCiphertext), cryptoVersion: 1, keyVersion: 1, wrappedVaultKey: toBase64(wrapped), role: "owner" });
    }
    vi.stubGlobal("fetch", stubVaultCreatePost([]));

    const state = await unlockWithPassphrase("unknown type passphrase", me, wire, vaultList);
    expect(state.vaults.find((v) => v.id === oddId)!.type).toBe("shared");
    expect(state.vaults.find((v) => v.id === personalId)!.type).toBe("personal");
  }, 30_000);

  it("all vaults unreadable: no passphrase error (the keyring opened fine)", async () => {
    const { record } = await enrol("all unreadable passphrase", me.userId, KDF_MINIMUM);
    const wire = {
      cryptoVersion: 1,
      kdf: { algorithm: "argon2id", ...record.kdfParams },
      kdfSalt: toBase64(record.kdfSalt),
      publicKey: toBase64(record.publicKey),
      encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
    };
    const vaultId = "8d1b6a9c-0000-4000-8000-0000000000cc";
    const vaultList: VaultWire[] = [
      { id: vaultId, type: "personal", nameCiphertext: toBase64(new Uint8Array(40)), cryptoVersion: 1, keyVersion: 1, wrappedVaultKey: toBase64(new Uint8Array(100)), role: "owner" }
    ];

    const state = await unlockWithPassphrase("all unreadable passphrase", me, wire, vaultList);
    expect(state.vaults).toHaveLength(1);
    expect(state.vaults[0]!.status).toBe("unreadable");
    // "no personal vault" only means none *parsed* as personal among the ones that opened; here
    // the wire record itself is type "personal", so no extra vault is created — the user simply
    // cannot read it on this device, which is exactly the case the vault page's notice covers.
    expect(state.vaults.every((v) => v.status === "unreadable")).toBe(true);
  }, 30_000);

  it("wrong passphrase still throws KeyringError before any vault is touched", async () => {
    const { record } = await enrol("the real passphrase", me.userId, KDF_MINIMUM);
    const wire = {
      cryptoVersion: 1,
      kdf: { algorithm: "argon2id", ...record.kdfParams },
      kdfSalt: toBase64(record.kdfSalt),
      publicKey: toBase64(record.publicKey),
      encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
    };
    const calls: string[] = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        calls.push(String(input));
        return new Response("{}", { status: 500 });
      })
    );
    await expect(unlockWithPassphrase("the wrong passphrase", me, wire, [])).rejects.toBeInstanceOf(KeyringError);
    expect(calls).toHaveLength(0);
  }, 30_000);
});
