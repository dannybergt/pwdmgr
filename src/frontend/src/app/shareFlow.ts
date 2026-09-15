import { userLookup as userLookupApi, vaultMembers as membersApi } from "../api/endpoints";
import type { VaultMemberWire } from "../api/types";
import { type Bytes, fromBase64, toBase64 } from "../crypto/encoding";
import { unwrapKeyWithPrivateKey, vaultKeyContext, wrapKeyForPublicKey } from "../crypto/keyring";
import type { UnlockedState, UnlockedVault, VaultRole } from "../session/vaultSession";

/** A colleague found via `GET /users/lookup` — same tenant, active, enrolled (ADR-0011). */
export interface Recipient {
  readonly userId: string;
  readonly email: string;
  readonly displayName: string;
  readonly publicKey: Bytes;
}

export async function findRecipient(email: string): Promise<Recipient> {
  const wire = await userLookupApi.find(email);
  return { userId: wire.userId, email: wire.email, displayName: wire.displayName, publicKey: fromBase64(wire.publicKey) };
}

/**
 * Re-wraps `vault`'s key for `recipient` and grants them `role`. The raw vault key exists only
 * between the unwrap and the wrap, both right here, and is wiped in `finally` either way — never
 * returned, never held longer than this call. The caller unwraps their **own** wrapped key
 * (`vault.wrappedVaultKey`, kept in memory since unlock) because the held `CryptoKey` is
 * non-extractable (ADR-0009's documented trade-off: re-sharing needs one extra unwrap). A wrong
 * `recipient.publicKey` length throws `KeyringError` inside `wrapKeyForPublicKey` before the
 * `POST` runs — no partial request for a key that could not be wrapped.
 */
export async function shareVault(state: UnlockedState, vault: UnlockedVault, recipient: Recipient, role: VaultRole): Promise<VaultMemberWire> {
  const rawVaultKey = await unwrapKeyWithPrivateKey(
    vault.wrappedVaultKey,
    state.keyring,
    vaultKeyContext(state.me.tenantId, vault.id, state.me.userId)
  );
  try {
    const wrapped = await wrapKeyForPublicKey(rawVaultKey, recipient.publicKey, vaultKeyContext(state.me.tenantId, vault.id, recipient.userId));
    return await membersApi.add(vault.id, { userId: recipient.userId, role, wrappedVaultKey: toBase64(wrapped) });
  } finally {
    rawVaultKey.fill(0);
  }
}

export function listMembers(vaultId: string): Promise<VaultMemberWire[]> {
  return membersApi.list(vaultId);
}

export function changeMemberRole(vaultId: string, userId: string, role: VaultRole): Promise<VaultMemberWire> {
  return membersApi.updateRole(vaultId, userId, role);
}

/** Owner removing someone else. */
export function removeMember(vaultId: string, userId: string): Promise<void> {
  return membersApi.remove(vaultId, userId);
}

/** A non-owner leaving on their own — same endpoint, the server tells the two apart by caller vs. target (ADR-0011). */
export function leaveVault(vaultId: string, userId: string): Promise<void> {
  return membersApi.remove(vaultId, userId);
}
