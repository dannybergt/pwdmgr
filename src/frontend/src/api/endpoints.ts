import { api } from "./client";
import type { AdminPasswordReset, AdminUser, CreatedAdminUser, KeyringWire, Me, SecretSummaryWire, SecretVersionWire, UserLookupWire, VaultMemberWire, VaultWire } from "./types";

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
  create: (id: string, type: "personal" | "shared", nameCiphertext: string, wrappedVaultKey: string) =>
    api<VaultWire>("POST", "/vaults", { id, type, nameCiphertext, wrappedVaultKey })
};

export const vaultMembers = {
  list: (vaultId: string) => api<VaultMemberWire[]>("GET", `/vaults/${vaultId}/members`),
  add: (vaultId: string, body: { userId: string; role: string; wrappedVaultKey: string }) =>
    api<VaultMemberWire>("POST", `/vaults/${vaultId}/members`, body),
  updateRole: (vaultId: string, userId: string, role: string) =>
    api<VaultMemberWire>("PATCH", `/vaults/${vaultId}/members/${userId}`, { role }),
  remove: (vaultId: string, userId: string) => api<void>("DELETE", `/vaults/${vaultId}/members/${userId}`)
};

/** The only route that reveals another account (ADR-0011); exact e-mail match, same tenant, server-side rate-limited. */
export const userLookup = {
  // POST on purpose: the e-mail travels in the body, never in a URL that every hop's access log keeps.
  find: (email: string) => api<UserLookupWire>("POST", "/users/lookup", { email })
};

export const secrets = {
  list: (vaultId: string) => api<SecretSummaryWire[]>("GET", `/vaults/${vaultId}/secrets`),
  create: (vaultId: string, body: { id: string; type: string; nameCiphertext: string; payloadCiphertext: string; wrappedDek: string; aadHash: string }) =>
    api<SecretVersionWire>("POST", `/vaults/${vaultId}/secrets`, body),
  latest: (secretId: string) => api<SecretVersionWire>("GET", `/secrets/${secretId}/versions/latest`),
  remove: (secretId: string) => api<void>("DELETE", `/secrets/${secretId}`)
};
