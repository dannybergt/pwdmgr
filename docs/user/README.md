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

Planned topics:

- Vault unlock.
- Personal vaults.
- Shared vaults.
- Creating credentials.
- Creating protected files.
- Using templates for credit cards, certificates, licenses and custom records.
- Browser extension.
- Windows agent.
- Recovery codes.

