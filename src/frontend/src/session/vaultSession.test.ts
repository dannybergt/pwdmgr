// @vitest-environment jsdom
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { IDLE_LOCK_MS, activeVault, addVault, current, lock, removeVault, setActiveVault, subscribe, touch, unlock } from "./vaultSession";
import type { UnlockedState, UnlockedVault } from "./vaultSession";

function vault(overrides: Partial<UnlockedVault> = {}): UnlockedVault {
  return {
    id: "v1",
    type: "personal",
    role: "owner",
    status: "open",
    name: "Personal",
    key: {} as CryptoKey,
    wrappedVaultKey: new Uint8Array(92),
    ...overrides
  };
}

function makeState(vaults: UnlockedVault[]): UnlockedState {
  return {
    me: { userId: "u", tenantId: "t", tenantSlug: "dev", email: "a@b.c", displayName: "A", role: "user", mustChangePassword: false },
    keyring: {} as never,
    vaults,
    activeVaultId: vaults[0]!.id
  };
}

const fakeState = makeState([vault()]);

describe("vaultSession", () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => {
    lock();
    vi.useRealTimers();
    vi.restoreAllMocks();
  });

  it("locks after the idle timeout and notifies subscribers", () => {
    const seen: boolean[] = [];
    const off = subscribe(() => seen.push(current() !== null));
    unlock(fakeState);
    expect(current()).not.toBeNull();
    vi.advanceTimersByTime(IDLE_LOCK_MS - 1000);
    expect(current()).not.toBeNull();
    vi.advanceTimersByTime(1000);
    expect(current()).toBeNull();
    expect(seen).toEqual([true, false]);
    off();
  });

  it("activity resets the idle timer", () => {
    unlock(fakeState);
    vi.advanceTimersByTime(IDLE_LOCK_MS - 1000);
    touch();
    vi.advanceTimersByTime(IDLE_LOCK_MS - 1000);
    expect(current()).not.toBeNull();
    vi.advanceTimersByTime(1000);
    expect(current()).toBeNull();
  });

  it("never writes to browser storage, cookies or IndexedDB", () => {
    const setItem = vi.spyOn(Storage.prototype, "setItem");
    const cookie = vi.spyOn(document, "cookie", "set");
    const idb = { open: vi.fn() };
    vi.stubGlobal("indexedDB", idb);
    unlock(fakeState);
    touch();
    lock();
    expect(setItem).not.toHaveBeenCalled();
    expect(cookie).not.toHaveBeenCalled();
    expect(idb.open).not.toHaveBeenCalled();
    expect(localStorage.length).toBe(0);
    expect(sessionStorage.length).toBe(0);
    vi.unstubAllGlobals();
  });

  it("lock clears every vault and every wrapped-key blob, even with several vaults unlocked", () => {
    const state = makeState([vault({ id: "personal" }), vault({ id: "shared", type: "shared", role: "editor" })]);
    unlock(state);
    expect(current()?.vaults).toHaveLength(2);
    lock();
    expect(current()).toBeNull();
  });

  it("setActiveVault switches the active vault and notifies; an unknown id is ignored", () => {
    const state = makeState([vault({ id: "a" }), vault({ id: "b", type: "shared" })]);
    unlock(state);
    const seen: string[] = [];
    const off = subscribe(() => seen.push(current()!.activeVaultId));
    setActiveVault("b");
    expect(current()!.activeVaultId).toBe("b");
    setActiveVault("does-not-exist");
    expect(current()!.activeVaultId).toBe("b");
    expect(seen).toEqual(["b"]);
    off();
  });

  it("addVault appends and selects the new vault", () => {
    unlock(makeState([vault({ id: "personal" })]));
    addVault(vault({ id: "new-shared", type: "shared", role: "owner" }));
    expect(current()!.vaults.map((v) => v.id)).toEqual(["personal", "new-shared"]);
    expect(current()!.activeVaultId).toBe("new-shared");
  });

  it("removeVault drops a vault and falls back to another open one when the active vault is removed", () => {
    unlock(makeState([vault({ id: "personal" }), vault({ id: "shared", type: "shared", role: "editor" })]));
    setActiveVault("shared");
    removeVault("shared");
    expect(current()!.vaults.map((v) => v.id)).toEqual(["personal"]);
    expect(current()!.activeVaultId).toBe("personal");
  });

  it("removeVault of a non-active vault leaves the active selection untouched", () => {
    unlock(makeState([vault({ id: "personal" }), vault({ id: "shared", type: "shared", role: "editor" })]));
    removeVault("shared");
    expect(current()!.vaults.map((v) => v.id)).toEqual(["personal"]);
    expect(current()!.activeVaultId).toBe("personal");
  });

  it("activeVault falls back to the first vault if activeVaultId is stale", () => {
    const state = makeState([vault({ id: "only" })]);
    expect(activeVault({ ...state, activeVaultId: "gone" }).id).toBe("only");
  });
});
