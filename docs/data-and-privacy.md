# Data and privacy

What a Windfang server stores, where it connects, and how to delete it. In short: everything stays on your server. There is no telemetry, no update check and no account with us; ICT Baden receives no data. Whoever runs the server is responsible for the personal data in it.

## What is stored

Everything is in the database and in the [data folder](installation.md#data-folder) of the server.

| Data | Where to see and limit it |
|---|---|
| **Accounts:** name, user name, email address, language, groups, roles; passwords only as a hash | *Users* |
| **Sessions and accesses:** time, address, kind of browser | *Users*, own account |
| **Shipments:** who handed in what and when, on which route, subject, purpose, names, sizes and checksums of the files, findings, who collected them, with the network address. Kept as evidence, also after the contents are deleted. | *Shipments*, *Evidence* |
| **Contents of the files:** encrypted in the vault, only until they are no longer needed. By default: up to 30 days until somebody decides, 14 days ready, 30 days after they were collected, 7 days after they were blocked, declined, withdrawn or have expired. A draft nobody touches disappears after 7 days | how long something stays ready is set at the route, the rest in the *Settings* |
| **Decisions:** who approved, declined or passed on what and when, on whose behalf and why; deputies with their dates. Kept as evidence. | *Shipments*, *Evidence*, *Audit log* |
| **Signed packages** are not stored on the server. A package contains the files, the names of sender, approver and collector, the purpose, the reasons and the findings. Whoever has the package can read all of it. | |
| **Events and alerts:** what happened on the server and which alerts were sent | *Administration*. How long they are kept is set under *Settings › Retention*. |
| **Audit log:** who changed what and when, with the network address | *Audit log*. It cannot be changed, only exported. |
| **Mails and webhooks** that wait or were sent | *Administration* |
| **Log files** of the server | data folder, 30 days by default |

Passwords and keys for other systems are encrypted with the master key of the server (file `schluessel`), and so are the private keys of the certificate authority, the key for signing packages and the keys of the files. [Backups](backup.md) contain the same data without the contents of the files and have to be protected in the same way.

## Connections

The server connects only to systems somebody has set up on it: virus scanners, mail server, sign-in services and webhooks. It hands every file to the virus scanners; choose one that keeps the files in your house. The computers of office and plant connect to the server; it never contacts them by itself. The browser loads everything from the server itself, no fonts or scripts from elsewhere. Links to the documentation and to ict-baden.de open only when somebody clicks them.

The demo (`--demo`) uses made-up data in a temporary folder and deletes it at the end. A folder you choose with `--data` stays. For its language it looks at the language of your system. It connects only to the computer it runs on.

## Deleting

- **A person:** delete the account. The name and the network addresses it was used from stay in the audit log, which cannot be changed; the name also stays with shipments and decisions.
- **Files:** withdraw a shipment, or wait until its time is up. From then on nobody can collect it, but **the contents stay for some more days**, 7 by default; you can set fewer in the *Settings*. A shipment that has not been handed in yet can be discarded, that deletes its files at once. When they are deleted, first the key is destroyed, then the encrypted file. SQLite overwrites the place where the key was; a copy, still encrypted with the master key, can remain in its write-ahead log (`windfang.db-wal`) for about an hour, until the hourly cleanup empties it, and in [older backups](backup.md#the-files-of-the-shipments). Checksum, findings and decisions stay.
- **Everything:** stop the server, `windfang service uninstall`, then delete the data folder, a vault in a folder of its own, the PostgreSQL database if you use one, and the backups.

If you ask for help, please do not send databases, keys or files from your shipments; see [SUPPORT.md](../SUPPORT.md).
