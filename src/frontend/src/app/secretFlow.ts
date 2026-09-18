import { secrets as secretsApi } from "../api/endpoints";
import type { SecretSummaryWire } from "../api/types";
import { aeadOpen, aeadSeal } from "../crypto/aead";
import { type Bytes, fromBase64, toBase64, utf8Decode, utf8Encode } from "../crypto/encoding";
import { CRYPTO_VERSION, KeyringError, openSecretPayload, sealSecretPayload, secretAad } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault } from "../session/vaultSession";

/** Payload of the `password` template; stored only as ciphertext. */
export interface PasswordPayload {
  username: string;
  password: string;
  url: string;
  notes: string;
}

export interface SecretListItem {
  id: string;
  name: string;
  type: string;
  latestVersionNo: number;
  /** False when the name did not decrypt (corrupt row, or a write by an Editor whose client sealed under another key): shown, not openable, and never in the way of the other secrets. */
  readable: boolean;
}

export function nameAad(tenantId: string, vaultId: string, secretId: string): Bytes {
  return utf8Encode(`secret-name|${tenantId}|${vaultId}|${secretId}|v${CRYPTO_VERSION}`);
}

async function sha256(bytes: Bytes): Promise<Bytes> {
  return new Uint8Array(await crypto.subtle.digest("SHA-256", bytes)) as Bytes;
}

/** Every secret operation needs the vault open; the UI never offers these actions otherwise (§2.5 — this is the type-level guard, not a reachable user path). */
function requireKey(vault: UnlockedVault): CryptoKey {
  if (!vault.key) {
    throw new KeyringError("vault is not open");
  }
  return vault.key;
}

export async function listSecrets(state: UnlockedState, vault: UnlockedVault): Promise<SecretListItem[]> {
  const key = requireKey(vault);
  const rows = await secretsApi.list(vault.id);
  // One bad row must not hide the rest: the vault-level isolation of `unlockWithPassphrase`
  // (K-4) is repeated per secret, because any Editor — or the server — can store a row this
  // client cannot open.
  const names = await Promise.allSettled(rows.map((row) => decryptName(state, vault, key, row)));
  return rows.map((row, i) => {
    const name = names[i]!;
    return name.status === "fulfilled"
      ? { id: row.id, name: name.value, type: row.type, latestVersionNo: row.latestVersionNo, readable: true }
      : { id: row.id, name: "(cannot be opened on this device)", type: row.type, latestVersionNo: row.latestVersionNo, readable: false };
  });
}

async function decryptName(state: UnlockedState, vault: UnlockedVault, key: CryptoKey, row: SecretSummaryWire): Promise<string> {
  return utf8Decode(await aeadOpen(key, fromBase64(row.nameCiphertext), nameAad(state.me.tenantId, vault.id, row.id)));
}

export async function createSecret(state: UnlockedState, vault: UnlockedVault, name: string, payload: PasswordPayload): Promise<string> {
  const key = requireKey(vault);
  // The secret id is chosen client-side so the AAD can bind it before the server sees it.
  const secretId = crypto.randomUUID();
  const aad = secretAad(state.me.tenantId, vault.id, secretId, 1);
  const { payloadCiphertext, wrappedDek } = await sealSecretPayload(utf8Encode(JSON.stringify(payload)), key, aad);
  const nameCiphertext = await aeadSeal(key, utf8Encode(name), nameAad(state.me.tenantId, vault.id, secretId));
  await secretsApi.create(vault.id, {
    id: secretId,
    type: "password",
    nameCiphertext: toBase64(nameCiphertext),
    payloadCiphertext: toBase64(payloadCiphertext),
    wrappedDek: toBase64(wrappedDek),
    aadHash: toBase64(await sha256(aad))
  });
  return secretId;
}

export async function readSecret(state: UnlockedState, vault: UnlockedVault, secretId: string): Promise<PasswordPayload> {
  const key = requireKey(vault);
  const version = await secretsApi.latest(secretId);
  const aad = secretAad(state.me.tenantId, vault.id, secretId, version.versionNo);
  const expectedHash = toBase64(await sha256(aad));
  if (expectedHash !== version.aadHash) {
    throw new Error("secret metadata does not match its ciphertext (tampered or moved)");
  }
  const plaintext = await openSecretPayload(fromBase64(version.payloadCiphertext), fromBase64(version.wrappedDek), key, aad);
  return JSON.parse(utf8Decode(plaintext)) as PasswordPayload;
}

export async function deleteSecret(secretId: string): Promise<void> {
  await secretsApi.remove(secretId);
}
