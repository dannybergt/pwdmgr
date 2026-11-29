import type { Me } from "../api/types";
import type { Bytes } from "../crypto/encoding";
import type { UnlockedKeyring } from "../crypto/keyring";

/**
 * Module-level in-memory state for the unlocked keyring and vaults. Nothing here is ever written
 * to localStorage, sessionStorage or IndexedDB; a reload or tab close means "locked". The idle
 * timer locks after 10 minutes without user activity.
 */
export type VaultType = "personal" | "shared";
export type VaultRole = "owner" | "editor" | "viewer";
export type VaultUnlockStatus = "open" | "unreadable";

/**
 * `wrappedVaultKey` is the blob the server holds for this user on this vault — kept in memory
 * (never persisted) so a share dialog can unwrap it back to the raw vault key and re-wrap it for
 * a new recipient (ADR-0009's non-extractable-key trade-off, slice #14). `key` is `null` when
 * `status === "unreadable"`: a corrupt blob, a key-version drift or a poisoned grant must not
 * keep the rest of a user's vaults from opening (`[K-4]`).
 */
export interface UnlockedVault {
  readonly id: string;
  readonly type: VaultType;
  readonly role: VaultRole;
  readonly status: VaultUnlockStatus;
  readonly name: string;
  readonly key: CryptoKey | null;
  readonly wrappedVaultKey: Bytes;
}

export interface UnlockedState {
  readonly me: Me;
  readonly keyring: UnlockedKeyring;
  readonly vaults: readonly UnlockedVault[];
  readonly activeVaultId: string;
}

export const IDLE_LOCK_MS = 10 * 60 * 1000;

let state: UnlockedState | null = null;
let idleTimer: ReturnType<typeof setTimeout> | undefined;
const listeners = new Set<() => void>();

function notify(): void {
  for (const listener of listeners) {
    listener();
  }
}

function armIdleTimer(): void {
  if (idleTimer !== undefined) {
    clearTimeout(idleTimer);
  }
  idleTimer = setTimeout(lock, IDLE_LOCK_MS);
}

export function unlock(next: UnlockedState): void {
  state = next;
  armIdleTimer();
  notify();
}

export function lock(): void {
  if (idleTimer !== undefined) {
    clearTimeout(idleTimer);
    idleTimer = undefined;
  }
  // CryptoKey handles cannot be zeroed; dropping every reference (keyring + every vault key and
  // wrapped blob) is all JS allows (ADR-0006).
  state = null;
  notify();
}

export function current(): UnlockedState | null {
  return state;
}

export function touch(): void {
  if (state) {
    armIdleTimer();
  }
}

export function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

/** The vault the UI is currently showing; falls back to the first entry if `activeVaultId` is stale. */
export function activeVault(current_: UnlockedState): UnlockedVault {
  return current_.vaults.find((v) => v.id === current_.activeVaultId) ?? current_.vaults[0]!;
}

export function setActiveVault(vaultId: string): void {
  if (!state || !state.vaults.some((v) => v.id === vaultId)) {
    return;
  }
  state = { ...state, activeVaultId: vaultId };
  notify();
}

/** After creating a shared vault, add it to the list and select it. */
export function addVault(vault: UnlockedVault): void {
  if (!state) {
    return;
  }
  state = { ...state, vaults: [...state.vaults, vault], activeVaultId: vault.id };
  notify();
}

/** After leaving a shared vault (or being removed), drop it and select another open vault. */
export function removeVault(vaultId: string): void {
  if (!state) {
    return;
  }
  const vaults = state.vaults.filter((v) => v.id !== vaultId);
  if (vaults.length === state.vaults.length) {
    return;
  }
  const activeVaultId =
    state.activeVaultId === vaultId ? (vaults.find((v) => v.status === "open") ?? vaults[0])?.id ?? vaultId : state.activeVaultId;
  state = { ...state, vaults, activeVaultId };
  notify();
}
