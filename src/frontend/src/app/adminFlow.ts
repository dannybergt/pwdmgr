import { admin } from "../api/endpoints";
import type { AdminUser } from "../api/types";

export type { AdminUser } from "../api/types";
export type AdminRole = "user" | "tenantAdmin";

/** Result of creating a user or resetting a password: the one-time password, shown exactly once. */
export interface OneTimePassword {
  userId: string;
  email: string;
  password: string;
}

/** Thin wrapper over `api/endpoints.ts` (same shape as `secretFlow.ts`/`unlockFlow.ts`) so `AdminPage` never talks to `fetch` directly. No crypto here — the server holds no vault key material for this surface (ADR-0010). */
export function listUsers(): Promise<AdminUser[]> {
  return admin.listUsers();
}

export async function createUser(email: string, displayName: string, role: AdminRole): Promise<OneTimePassword> {
  const created = await admin.createUser(email, displayName, role);
  return { userId: created.id, email: created.email, password: created.initialPassword };
}

export function setUserStatus(id: string, status: "active" | "disabled"): Promise<AdminUser> {
  return admin.setUserStatus(id, status);
}

export async function resetPassword(id: string, email: string): Promise<OneTimePassword> {
  const reset = await admin.resetPassword(id);
  return { userId: reset.id, email, password: reset.newPassword };
}
