# Backup and restore

A backup consists of two parts: the **database** and the **master key** (file `schluessel` in the data folder, or `WINDFANG_MASTER_KEY`). Stored secrets, for example the password of the mail server and the private key of the certificate authority for the office and the plant side, can only be read with the matching key. Whoever has both can read them, so keep the two in different places. With the key of the certificate authority somebody could imitate this server towards the computers of both sides, but only under the names the authority is limited to.

## SQLite

```bash
windfang backup                                  # into the folder "backup" of the data folder
windfang backup --output /mnt/backup/monday.zip
windfang backup --include-key --output …         # with the master key; keep this file safe
```

The command works while the server runs. It takes a consistent copy, checks it and packs it together with a checksum. The certificate authority for the office and the plant side is part of the file. **The contents of the vault are not:** the files of the shipments stay in the folder `tresor` (or `vaultFolder`), see [below](#the-files-of-the-shipments). An existing file is never overwritten. If the server uses another data folder, add `--data <folder>`. Copying `windfang.db` by hand while the server runs does not give a usable backup.

Before an update changes the structure of the database, the server makes a backup by itself (`vor-aktualisierung-….zip`) and keeps the last three.

### Every day

*Administration › Backups* shows the backups on the server, makes one at once and leads to the schedule (*Settings › Backups*): every day at a chosen hour, keeping the last 14 or as many as you set. The first one is made a few minutes after switching it on. Only backups made by the schedule are removed; those made by hand and the database set aside while restoring stay until somebody deletes the file. If a backup fails, the page and a notice say so, and the server tries again. Permission: `operations.backup`.

These files lie on the same computer as the database. Copy the folder `backup` of the data folder to another one regularly, and the master key separately; the scheduled backups never contain it. They cannot be downloaded or deleted in the browser on purpose: a backup contains all data, and an account in the wrong hands should reach neither the copies nor the originals.

### Restore

1. Stop the server.
2. `windfang restore monday.zip`
3. Start the server.

The command checks the file completely before it touches anything. The present database is kept in `backup` as `vor-wiederherstellung-….db`; if a step fails, it stays in use. At the next start the server cleans up what belonged to the old state: all sessions end, so everybody signs in again. If the backup contains the key, the key is restored too; otherwise a note says whether the present key fits. The certificate authority comes back as well, because the computers trust that one: if the new server has already created an authority of its own, it is moved to `backup`. Without the matching key the authority cannot be opened and the server does not start. A backup of a newer version is refused: update Windfang first.

**The old state comes back,** with the exceptions [below](#the-files-of-the-shipments). Users, roles, API keys and passwords that were removed or changed after the backup are valid again. Go through them after every restore, and withdraw again what had been withdrawn.

### The files of the shipments

They are not part of a backup. They lie encrypted in the vault (`tresor`, or `vaultFolder`), are meant for days, not for years, and their keys are in the database. If the folder still exists, leave it where it is: a restored database finds its files there again.

After a restore

- open shipments are held and checked again, also those that were ready to be collected. Approvals and exceptions given before no longer count: a person decides again, except where the route needs no approval. No mails are sent about the old state;
- shipments that were handed in after the backup are not in it. Their files have to be handed in again;
- what was collected after the backup is ready once more. `windfang fetch` notices that it already has the files;
- if files of a shipment are missing in the vault, the shipment expires and has to be handed in again. Its checksums, findings, decisions and the audit log are in the database and come back;
- if the vault itself is missing, Windfang cannot know what is lost. Then nothing expires and nothing is deleted: the shipments stay held for a technical reason, see [the vault is missing](#the-vault-is-missing);
- files in the vault that the restored database does not know stay for 30 days, in case you restore a newer backup after all. Then they are removed;
- new shipments get numbers from the next full thousand on, so no number that is already printed on a slip appears twice.

**What has been deleted stays in older backups.** When the contents of a shipment are deleted, their key is destroyed in the database. A backup made before still contains that key, encrypted with the master key. This only matters to somebody who also has the master key and a copy of the vault from that time.

### The vault is missing

The vault contains a small file, `tresor-kennung`, with an identifier that is also in the database. If the file is missing or holds another identifier, the folder is not the vault of this server. Most often a drive is not connected, and only its empty mount point is there. Then

- the server deletes nothing and destroys no key, neither after a restore nor in its hourly cleanup;
- nothing can be handed in, checked or collected. Shipments that are being checked wait and go on by themselves a few seconds after the vault is back. The time limits of shipments go on;
- the log, a notice in the administration and `windfang status` (exit code 4) say so.

**Connect the drive again,** or correct `vaultFolder`. No restart is needed for the drive. After a restore, the server then finds out within an hour which files are really missing, and ends their shipments.

**If the vault is lost for good,** for example because you restore onto a new server: sign in as administrator, open *Administration › Server* and choose *Give up the vault*. The page shows how many files are not in the configured folder. Their keys are destroyed, their open shipments expire, and the senders get a mail. This cannot be undone, even if the old drive turns up again. Files that are in the folder stay usable, so if you still have a copy of the vault, put it there first. The step is in the audit log.

When you move the vault, take `tresor-kennung` along. As long as the vault should be empty anyway, the server marks a new folder by itself when it starts.

## PostgreSQL

Use the tools of PostgreSQL. `backup` and `restore` refuse to work here.

```bash
pg_dump --format=custom --file=windfang.dump windfang
```

To restore:

1. Stop all servers.
2. Load the file into an empty database: `pg_restore --dbname=windfang windfang.dump`
3. Make sure that the matching master key is in place.
4. **Do not leave this out:** run `windfang restore --after-pg-restore` on one server, with the same settings (`--data`, `WINDFANG_…`) as usual.
5. Start the servers again.

Step 4 does what `restore` does with SQLite: it ends the sessions of the old state. Without it, sessions that have been ended since then would be valid again. The command refuses to work while a server uses the database; after a dump that is only a few seconds old, wait a minute. The note above about users and API keys applies here as well.

The server does **not** back up PostgreSQL before an update. Run `pg_dump` first. The certificate authority lies in the data folder, not in the database: save the folder `zertifikate` as well.

## Check a backup

Restore it from time to time into an empty folder and start it on another port:

```bash
windfang restore monday.zip --data ./check
windfang audit verify --data ./check
windfang --data ./check --urls http://127.0.0.1:9399 --office-urls none --plant-urls none
```

This test server acts like the real one: it sends mails and calls webhooks. Separate it from the network before you start it.
