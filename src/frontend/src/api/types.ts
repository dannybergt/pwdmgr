export interface Me {
  userId: string;
  tenantId: string;
  tenantSlug: string;
  email: string;
  displayName: string;
  // Optional so literals in tests/other slices that predate slice #13 (e.g. unlockFlow.test.ts,
  // UnlockPage.test.tsx) keep type-checking without touching those files (outside this slice's
  // `pfade`). Server (`/auth/me`) always sends both.
  role?: "user" | "tenantAdmin";
  mustChangePassword?: boolean;
}

export interface AdminUser {
  id: string;
  email: string;
  displayName: string;
  role: "user" | "tenantAdmin";
  status: "active" | "disabled" | "locked" | "pendingDeletion";
  createdAt: string;
  hasKeyring: boolean;
}

/** The one-time password is present exactly here, exactly once (ADR-0010); never persisted. */
export interface CreatedAdminUser {
  id: string;
  email: string;
  displayName: string;
  role: "user" | "tenantAdmin";
  initialPassword: string;
}

export interface AdminPasswordReset {
  id: string;
  newPassword: string;
}

export interface KeyringWire {
  cryptoVersion: number;
  kdf: { algorithm: string; memoryKib: number; iterations: number; parallelism: number };
  kdfSalt: string;
  publicKey: string;
  encryptedPrivateKey: string;
}

export interface VaultWire {
  id: string;
  type: string;
  nameCiphertext: string;
  cryptoVersion: number;
  keyVersion: number;
  wrappedVaultKey: string;
  role: string;
}

export interface VaultMemberWire {
  userId: string;
  email: string;
  displayName: string;
  role: string;
}

export interface UserLookupWire {
  userId: string;
  email: string;
  displayName: string;
  publicKey: string;
}

export interface SecretSummaryWire {
  id: string;
  vaultId: string;
  type: string;
  nameCiphertext: string;
  latestVersionNo: number;
  createdAt: string;
  updatedAt: string | null;
}

export interface SecretVersionWire {
  secretId: string;
  vaultId: string;
  versionNo: number;
  payloadCiphertext: string;
  wrappedDek: string;
  aadHash: string;
  cryptoVersion: number;
  createdAt: string;
}
