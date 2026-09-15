import { type Bytes, toHex } from "./encoding";
import { KeyringError, X25519_PUBLIC_KEY_LENGTH } from "./keyring";

const GROUP_COUNT = 8;
const GROUP_HEX_CHARS = 4;
const FINGERPRINT_HEX_CHARS = GROUP_COUNT * GROUP_HEX_CHARS;

/**
 * A short, human-comparable fingerprint of an X25519 public key: SHA-256 of the raw 32-byte key,
 * truncated to its first 16 bytes and rendered as 8 groups of 4 hex digits (ADR-0011, `[K-3]`).
 * Truncation only shortens what two humans read out loud or eyeball side by side; 128 bits of
 * preimage resistance is far beyond what catching a substituted key over a phone call needs.
 *
 * The caller decides the source of `publicKey`: for the account's **own** fingerprint that must
 * always be `UnlockedKeyring.publicKey` from *after* a successful unlock (AAD-verified, ADR-0009)
 * — never a public key taken from an unauthenticated wire record, which a compromised server
 * could shape to match a substituted key before the victim ever unlocks (ADR-0011 §4).
 */
export async function fingerprint(publicKey: Bytes): Promise<string> {
  if (publicKey.length !== X25519_PUBLIC_KEY_LENGTH) {
    throw new KeyringError("invalid public key length");
  }
  const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", publicKey)) as Bytes;
  const hex = toHex(digest).slice(0, FINGERPRINT_HEX_CHARS);
  const groups: string[] = [];
  for (let i = 0; i < GROUP_COUNT; i += 1) {
    groups.push(hex.slice(i * GROUP_HEX_CHARS, (i + 1) * GROUP_HEX_CHARS));
  }
  return groups.join(" ");
}
