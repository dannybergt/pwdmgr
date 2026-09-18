# User Documentation

## First login

If an administrator created your account or reset your password, you sign in with a **one-time
password** they gave you. The app immediately shows **"Set a new password"** — this is the only
screen available until you replace it; every other page (including an Admin page, if you have
that role) answers "forbidden" until this step is done. Enter the one-time password as "Current
password", choose a new one (at least 12 characters, not something guessable — the app checks
this before it even asks the server), confirm it, and submit. Get the current password wrong and
you stay on this screen with an inline error — you are not signed out. Once accepted, the app
moves on to unlocking or creating your vault, exactly as on any later sign-in. Your login
password and your vault passphrase are two different secrets (see "Vault unlock" below); changing
one never affects the other.

## Unlocking your vaults

Signing in only opens a session with the server; it never unlocks your data. On "Unlock your
vault" your passphrase derives a key **in your browser** (it is never sent anywhere) that opens
your personal vault and every vault someone has shared with you. If one of them cannot be opened
on this device — a corrupted entry, or a share that used a stale key — it is shown greyed out
with a notice instead of blocking the others: a single bad vault never locks you out of your own
personal vault. If every vault turns out unreadable, you still land on the vault page with an
explanation, not an error about your passphrase (a wrong passphrase is reported immediately,
before any vault is even attempted).

## Personal vaults

Every account gets one personal vault automatically on first unlock. It cannot be shared — it is
private by design (ADR-0011).

## Shared vaults

Use **"New shared vault"** on the vault page to create one; you become its Owner. Switch between
your vaults with the selector that appears once you have more than one.

**Sharing with a colleague** (Owner only): open the vault, enter their e-mail under "Share with a
colleague" and look them up. Before you share, **compare the fingerprint shown for them with the
fingerprint on their own vault page** (shown under "Your fingerprint" once they have unlocked) —
read out **all eight groups** over a call, a chat you both trust, or in person — a partial match
is no match. This comparison is what protects
you if the server itself were ever compromised: a tampered lookup response would show a
fingerprint that does not match what your colleague sees on their own screen, and sharing would
then hand the vault key to someone else. If the fingerprints match, pick their role and share:

- **Owner** — full control, including managing membership.
- **Editor** — can create, edit and delete secrets, cannot manage membership.
- **Viewer** — can read secrets, sees no create/edit/delete controls (and the server refuses
  those requests even if attempted directly).

Any member can see who else has access. An Owner can change a member's role or remove them at
any time; removing someone revokes their access on their next unlock. Any non-Owner can leave a
shared vault themselves with the "Leave vault" button. A shared vault always keeps at least one
Owner — the last Owner cannot be removed or demoted (promote someone else first).

Removing a member does not yet rotate the vault's key (a later release adds that); until then,
treat "removed" as "no longer granted new access" rather than "provably cannot read old data
already fetched".

## Planned topics

- Creating credentials.
- Creating protected files.
- Using templates for credit cards, certificates, licenses and custom records.
- Browser extension.
- Windows agent.
- Recovery codes.

