import { keyring as keyringApi, vaults as vaultsApi } from "../api/endpoints";
import type { KeyringWire, Me, VaultWire } from "../api/types";
import { aeadOpen, aeadSeal } from "../crypto/aead";
import { type Bytes, fromBase64, toBase64, utf8Decode, utf8Encode } from "../crypto/encoding";
import { KDF_DEFAULT } from "../crypto/kdf";
import {
  CRYPTO_VERSION,
  type KeyringRecord,
  type UnlockedKeyring,
  enrol,
  generateVaultKey,
  importVaultKey,
  unlock as unlockKeyring,
  unwrapKeyWithPrivateKey,
  vaultKeyContext,
  wrapKeyForPublicKey
} from "../crypto/keyring";
import type { UnlockedState, UnlockedVault, VaultRole, VaultType } from "../session/vaultSession";

function toWire(record: KeyringRecord): KeyringWire {
  return {
    cryptoVersion: record.cryptoVersion,
    kdf: { algorithm: "argon2id", ...record.kdfParams },
    kdfSalt: toBase64(record.kdfSalt),
    publicKey: toBase64(record.publicKey),
    encryptedPrivateKey: toBase64(record.encryptedPrivateKey)
  };
}

function fromWire(wire: KeyringWire): KeyringRecord {
  return {
    cryptoVersion: wire.cryptoVersion,
    kdfParams: { memoryKib: wire.kdf.memoryKib, iterations: wire.kdf.iterations, parallelism: wire.kdf.parallelism },
    kdfSalt: fromBase64(wire.kdfSalt),
    publicKey: fromBase64(wire.publicKey),
    encryptedPrivateKey: fromBase64(wire.encryptedPrivateKey)
  };
}

export function vaultNameAad(tenantId: string, vaultId: string): Bytes {
  return utf8Encode(`vault-name|${tenantId}|${vaultId}|v${CRYPTO_VERSION}`);
}

/**
 * Unknown types fall back to `shared`, never to `personal`: `personal` is the type the client
 * treats as private by construction (no share panel, exempt from the "no personal vault → create
 * one" rule in `unlockWithPassphrase`). A future server type must not silently inherit that.
 */
function parseVaultType(type: string): VaultType {
  return type === "personal" ? "personal" : "shared";
}

function parseVaultRole(role: string): VaultRole {
  return role === "owner" || role === "editor" || role === "viewer" ? role : "viewer";
}

/** Enrolment: keyring, then a personal vault whose key is wrapped for the user's own public key. */
export async function enrolAndCreateVault(passphrase: string, me: Me): Promise<UnlockedState> {
  const { record, unlocked } = await enrol(passphrase, me.userId, KDF_DEFAULT);
  await keyringApi.enrol(toWire(record));
  const vault = await createPersonalVault(me, unlocked);
  return { me, keyring: unlocked, vaults: [vault], activeVaultId: vault.id };
}

async function createVault(me: Me, unlocked: UnlockedKeyring, type: VaultType, name: string): Promise<UnlockedVault> {
  const vaultId = crypto.randomUUID();
  const rawVaultKey = generateVaultKey();
  const vaultKey = await importVaultKey(rawVaultKey);
  const wrapped = await wrapKeyForPublicKey(rawVaultKey, unlocked.publicKey, vaultKeyContext(me.tenantId, vaultId, me.userId));
  rawVaultKey.fill(0);
  const nameCiphertext = await aeadSeal(vaultKey, utf8Encode(name), vaultNameAad(me.tenantId, vaultId));
  await vaultsApi.create(vaultId, type, toBase64(nameCiphertext), toBase64(wrapped));
  return { id: vaultId, type, role: "owner", status: "open", name, key: vaultKey, wrappedVaultKey: wrapped };
}

/**
 * Enrolment is two requests (keyring, then vault); if the second one failed the keyring exists
 * without a vault. Unlock therefore creates the missing personal vault instead of leaving the
 * account stuck — the keyring is already open at that point, so the wrap is possible.
 */
export function createPersonalVault(me: Me, unlocked: UnlockedKeyring): Promise<UnlockedVault> {
  return createVault(me, unlocked, "personal", "Personal");
}

/** "New shared vault": a fresh vault of type `shared`, the creator is its first Owner (ADR-0011). */
export function createSharedVault(me: Me, unlocked: UnlockedKeyring, name: string): Promise<UnlockedVault> {
  return createVault(me, unlocked, "shared", name);
}

function unreadableVault(wire: VaultWire): UnlockedVault {
  let wrappedVaultKey: Bytes;
  try {
    wrappedVaultKey = fromBase64(wire.wrappedVaultKey);
  } catch {
    wrappedVaultKey = new Uint8Array(0) as Bytes;
  }
  return {
    id: wire.id,
    type: parseVaultType(wire.type),
    role: parseVaultRole(wire.role),
    status: "unreadable",
    name: "(cannot be opened on this device)",
    key: null,
    wrappedVaultKey
  };
}

/**
 * Unlock: derive the KEK, open the private key (the only step whose failure means "wrong
 * passphrase" — `KeyringError`, thrown before any per-vault work), then open every vault in
 * parallel with `Promise.allSettled` so one poisoned or corrupt vault can never lock a user out
 * of the others `[K-4]`. If no `personal` vault is among them (empty list, or an enrolment whose
 * second step never ran and was never followed by a share) a fresh one is created, exactly as
 * before `[R-5]`.
 */
export async function unlockWithPassphrase(passphrase: string, me: Me, wire: KeyringWire, vaultList: VaultWire[]): Promise<UnlockedState> {
  const unlocked = await unlockKeyring(passphrase, me.userId, fromWire(wire));
  const settled = await Promise.allSettled(vaultList.map((v) => openVault(v, me, unlocked)));
  const vaults: UnlockedVault[] = settled.map((result, i) => (result.status === "fulfilled" ? result.value : unreadableVault(vaultList[i]!)));
  if (!vaults.some((v) => v.type === "personal")) {
    vaults.push(await createPersonalVault(me, unlocked));
  }
  const active = vaults.find((v) => v.status === "open") ?? vaults[0]!;
  return { me, keyring: unlocked, vaults, activeVaultId: active.id };
}

export async function openVault(wire: VaultWire, me: Me, unlocked: UnlockedKeyring): Promise<UnlockedVault> {
  const type = parseVaultType(wire.type);
  const role = parseVaultRole(wire.role);
  const wrappedVaultKey = fromBase64(wire.wrappedVaultKey);
  const rawVaultKey = await unwrapKeyWithPrivateKey(wrappedVaultKey, unlocked, vaultKeyContext(me.tenantId, wire.id, me.userId));
  const key = await importVaultKey(rawVaultKey);
  rawVaultKey.fill(0);
  const name = utf8Decode(await aeadOpen(key, fromBase64(wire.nameCiphertext), vaultNameAad(me.tenantId, wire.id)));
  return { id: wire.id, type, role, status: "open", name, key, wrappedVaultKey };
}
