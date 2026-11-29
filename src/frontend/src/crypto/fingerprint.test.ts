import { describe, expect, it } from "vitest";
import { fingerprint } from "./fingerprint";
import { KeyringError } from "./keyring";

/**
 * Frozen vector, derived independently of this codebase: public key = bytes `0x00..0x1f` (32
 * bytes, incrementing). `openssl dgst -sha256` on those exact bytes gives
 * `630dcd2966c4336691125448bbb25b4ff412a49c732db2c8abc1b8581bd710dd`; the fingerprint keeps the
 * first 32 hex chars (16 bytes) and groups them 4 at a time. If this ever changes, every
 * fingerprint a user has already compared out of band changes meaning.
 */
const KEY = new Uint8Array(Array.from({ length: 32 }, (_, i) => i));
const EXPECTED = "630d cd29 66c4 3366 9112 5448 bbb2 5b4f";

describe("fingerprint", () => {
  it("matches the frozen vector", async () => {
    expect(await fingerprint(KEY)).toBe(EXPECTED);
  });

  it("is deterministic and a single flipped bit changes it", async () => {
    expect(await fingerprint(KEY)).toBe(await fingerprint(KEY));
    const flipped = KEY.slice();
    flipped[31] ^= 0x01;
    expect(await fingerprint(flipped)).not.toBe(EXPECTED);
  });

  it("rejects a key of the wrong length instead of hashing it silently", async () => {
    await expect(fingerprint(new Uint8Array(31))).rejects.toBeInstanceOf(KeyringError);
    await expect(fingerprint(new Uint8Array(33))).rejects.toBeInstanceOf(KeyringError);
    await expect(fingerprint(new Uint8Array(0))).rejects.toBeInstanceOf(KeyringError);
  });
});
