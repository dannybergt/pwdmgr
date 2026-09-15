import { api } from "./client";
import type { AdminPasswordReset, AdminUser, CreatedAdminUser, KeyringWire, Me, SecretSummaryWire, SecretVersionWire, VaultWire } from "./types";

export const auth = {
  login: (tenantSlug: string, email: string, password: string) =>
    api<void>("POST", "/auth/login", { tenantSlug, email, password }),
  logout: () => api<void>("POST", "/auth/logout"),
  me: () => api<Me>("GET", "/auth/me"),
  changePassword(currentPassword: string, newPassword: string) {
    return api<void>("POST", "/auth/password", { currentPassword, newPassword });
  }
};

export const admin = {
  listUsers: () => api<AdminUser[]>("GET", "/admin/users"),
  createUser: (email: string, displayName: string, role: "user" | "tenantAdmin") =>
    api<CreatedAdminUser>("POST", "/admin/users", { email, displayName, role }),
  setUserStatus: (id: string, status: "active" | "disabled") =>
    api<AdminUser>("PATCH", `/admin/users/${id}`, { status }),
  resetPassword: (id: string) => api<AdminPasswordReset>("POST", `/admin/users/${id}/password-reset`)
};

export const keyring = {
  get: () => api<KeyringWire>("GET", "/me/keyring"),
  enrol: (record: KeyringWire) => api<KeyringWire>("PUT", "/me/keyring", record)
};

export const vaults = {
  list: () => api<VaultWire[]>("GET", "/vaults"),
  create: (id: string, nameCiphertext: string, wrappedVaultKey: string) =>
    api<VaultWire>("POST", "/vaults", { id, type: "personal", nameCiphertext, wrappedVaultKey })
};

export const secrets = {
  list: (vaultId: string) => api<SecretSummaryWire[]>("GET", `/vaults/${vaultId}/secrets`),
  create: (vaultId: string, body: { id: string; type: string; nameCiphertext: string; payloadCiphertext: string; wrappedDek: string; aadHash: string }) =>
    api<SecretVersionWire>("POST", `/vaults/${vaultId}/secrets`, body),
  latest: (secretId: string) => api<SecretVersionWire>("GET", `/secrets/${secretId}/versions/latest`),
  remove: (secretId: string) => api<void>("DELETE", `/secrets/${secretId}`)
};
