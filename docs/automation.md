# Automation

Two commands do by themselves what people otherwise do in the browser: `windfang send` hands files in, `windfang fetch` collects what is ready. They run on computers of the office or the plant network, started by the task scheduler or cron. The server watches no folders and calls nobody; the computers always call the server.

Nothing is skipped on the way. A shipment from a script is checked like any other, and a person approves it unless the route says that inconspicuous files may pass without an approval.

Contents: [Prepare](#prepare) · [Hand in](#hand-in) · [Collect](#collect) · [Every few minutes](#every-few-minutes) · [Signed packages](#signed-packages) · [SFTP with OpenSSH](#sftp-with-openssh) · [Your own programs](#your-own-programs)

## Prepare

**1. The program.** Take the archive for the system from the [latest release](https://github.com/ict-baden/windfang/releases/latest) and unpack it. It is the same program as the server; nothing has to be installed, and .NET is included.

**2. A key.** In the administration, under *Users › API access*, create one access for each computer and each side:

- **Side:** office or plant. The key is worth nothing on the other one.
- **Role:** one with the right *hand in* or *collect* on the route. An access can never approve, whatever its role says.
- **Allowed networks:** the address of this computer.

Windfang only knows the access, not the person behind it. Whoever knows the key, or may put files into the folder that `send` empties, should therefore not approve on the same route: Windfang cannot notice that somebody approves their own files that way.

The key is shown once. Put it into a file that only the account of the task can read:

```bash
sudo install -m 600 -o transfer /dev/null /etc/windfang.key && sudo nano /etc/windfang.key     # Linux, for the account “transfer”
```

```powershell
Set-Content C:\Windfang\key.txt 'wfg_…'                                             # Windows
icacls C:\Windfang\key.txt /inheritance:r /grant '*S-1-5-18:R' '*S-1-5-32-544:F'   # only the system and administrators
```

Use `--key-file <file>`, or the environment variable `WINDFANG_API_KEY`. The key is deliberately not possible as an argument: every user of a computer can see the arguments of all programs.

**3. The certificate.** If Windfang has issued it itself and the computer does not trust it yet, add `--ca windfang-ca.crt`. The file is under *Administration › Access*.

## Hand in

```bash
windfang send /srv/recipes --server https://transfer.example.com:9341 --route "Recipes" \
  --reason "Nightly recipes for line 2" --then move --key-file /etc/windfang.key
```

- **A folder becomes one shipment** with all files directly in it. Subfolders, hidden files and links are left out; pack folders into a ZIP file if their structure matters. With a single file as argument only that one is sent.
- **A large folder becomes several shipments.** At most 200 files fit into one, no more than the size the route allows, and no two whose names differ only in upper and lower case. `send` distributes them by itself and numbers the titles: *Measurements (1/3)*. Each shipment is checked and approved on its own. If something fails on the way, what has been handed in stays handed in, and with `--then` the next run sends only the rest.
- **A single file above the size the route allows** fits into no shipment. `send` names it and leaves it where it is, hands in the others and ends with 1, in every run until somebody takes the file away or the route allows more.
- **A file counts only when it is at rest:** unchanged for five seconds (`--settle`) and not open in another program. Files ending in `.part`, `.partial`, `.filepart` or `.crdownload` are never taken. So whoever puts files there should write them under such a name and rename them at the end.
- **What happens to the files afterwards** is up to `--then`: `move` puts them into the folder `sent` under the number of the shipment, `delete` removes them. Without `--then` they stay, and the next run would send them again. Prefer `move`: a shipment that is blocked or declined does not come back.
- **Interruptions do no harm.** If the connection breaks or the server restarts, `send` goes on where the server stopped, for up to ten minutes without progress. Then it gives up, nothing has been handed in, and the files are still there.
- **Checksums:** every piece and every whole file is compared with what the server has stored. If the vendor has published a SHA-256, hand it over with `--sha256`; whoever approves sees whether it matches.

With `--wait` the command stays until the decision has been made, for up to 60 minutes or `--timeout <minutes>`. If a folder has become several shipments, it waits for all of them, and the highest code counts:

| Exit code | |
|---|---|
| 0 | handed in, and with `--wait` also ready on the other side. Also if there was nothing to send. |
| 1 | failed, a file is too large for the route, or with `--wait`: not decided in time. The output says which. |
| 2 | wrong call |
| 5 | with `--wait`: held, because something could not be checked |
| 6 | with `--wait`: blocked, declined, withdrawn or expired |

## Collect

```bash
windfang fetch --to /srv/line2 --server https://transfer.example.com:9342 --route "Recipes" --key-file /etc/windfang.key
```

- **Each shipment gets a folder with its number**, for example `W-2041`. While files are on the way it is called `W-2041.part`; it gets its real name in one step when everything has arrived and every SHA-256 matches. A program that looks only at finished folders never sees half a shipment. If the server refuses before anything has arrived, nothing stays behind.
- **`--flat`** puts the files directly into the folder instead. If one of them exists already with different contents, the shipment is left alone and reported; `--replace` overwrites it.
- **Collected once is enough.** What this route has already handed out completely is not fetched again. If a run was interrupted, the next one finishes it. `--shipment W-2041` gets a certain one once more, as long as its contents are still there.
- **What is already there stays as it is.** If the folder or the package of a shipment exists with the same contents, `fetch` only confirms it and ends with 0, for example after a backup of the server was restored. If the contents differ, it touches nothing and says so; rename the folder, and the next run collects the shipment.
- **How it got through:** if something could not be checked, or nobody waited for the approval, `fetch` says so in its output, in the same words as the mail and the slip.
- **If something is found later,** the people who collected get a mail. When an API access has collected, Windfang does not know who works with the files, so everybody with the right *collect* on this route gets it, besides the sender and those who approve.
- **Confirmation:** when a file has been stored and checked, the command tells the server. The evidence therefore distinguishes *sent completely* from *confirmed by the receiver*. A browser cannot do that.
- **On Windows** the files are marked as coming from another computer, as with a browser. Explorer, SmartScreen and Office are then more careful with them. `--no-mark` leaves that out, for programs that cannot deal with it.
- **The folder has to exist.** It is not created, because a missing folder often means that a drive is missing.

`fetch` ends with 0 if everything that was ready is there, also if there was nothing. With 1, at least one shipment could not be collected; the others are there nevertheless.

If new virus signatures have arrived in the meantime, the server checks waiting files again first, and what somebody wants to collect before everything else. `fetch` then says so, and the next run collects them.

## Every few minutes

Both commands can be started as often as you like. If the last run is not finished yet, the new one ends at once.

**Linux**, cron:

```cron
*/5 * * * * transfer /opt/windfang/windfang fetch --to /srv/line2 --server https://transfer.example.com:9342 --route "Recipes" --key-file /etc/windfang.key >> /var/log/windfang-fetch.log 2>&1
```

**Windows**, task scheduler, in a PowerShell window that you opened as administrator:

```powershell
$do = New-ScheduledTaskAction -Execute 'C:\Windfang\windfang.exe' -Argument 'fetch --to D:\Line2 --server https://transfer.example.com:9342 --route Recipes --key-file C:\Windfang\key.txt'
$when = New-ScheduledTaskTrigger -Once -At (Get-Date) -RepetitionInterval (New-TimeSpan -Minutes 5)
Register-ScheduledTask -TaskName 'Windfang fetch' -Action $do -Trigger $when -User 'SYSTEM'
```

Results and errors are in German at present; scripts should use the exit codes.

## Signed packages

`fetch --package` stores one signed file for each shipment instead of the single files, ready for a USB drive. It is checked right after the download. Later, on a computer without any connection:

```bash
windfang verify W-2041.windfang.zip
windfang verify W-2041.windfang.zip --fingerprint "12345 67890 …"
```

`verify` ends with 0 only if the package is complete, unchanged and correctly signed. It shows the fingerprint of the server that signed it, and how the shipment got through: checked and approved, or with an exception, as an emergency or without an approval. Compare it once with the one of your server, which is printed on the slip of every shipment, on another way than the package itself, for example by telephone. Then give it with `--fingerprint`: anybody can sign a package, but only your server has this key. The package is an ordinary ZIP file; the files are in the folder `files`. Its [format](package-format.md) is open and can be checked with common tools.

A valid signature says where the files come from and that nobody has changed them. It does not say that they are harmless.

## SFTP with OpenSSH

Some machines and suppliers can only do SFTP. Windfang has no SFTP server of its own; the one of the operating system does this well. Files arrive in a folder, and a scheduled `send` hands them in. The example is for Linux, on a computer of the side the files come from, **not on the Windfang server**.

An account that can do nothing but SFTP, in a folder it cannot leave:

```bash
sudo groupadd sftp-in
sudo useradd --gid sftp-in --home-dir /srv/sftp/press7 --no-create-home --shell /usr/sbin/nologin press7
sudo mkdir -p /srv/sftp/press7/in
sudo chown root:root /srv/sftp /srv/sftp/press7 && sudo chmod 755 /srv/sftp /srv/sftp/press7
sudo chown press7:sftp-in /srv/sftp/press7/in && sudo chmod 770 /srv/sftp/press7/in
```

`/etc/ssh/sshd_config.d/50-windfang.conf`, then `sudo systemctl reload ssh` (Fedora, RHEL: `sshd`):

```
Match Group sftp-in
    ChrootDirectory /srv/sftp/%u
    ForceCommand internal-sftp -u 0007
    AuthorizedKeysFile /etc/ssh/keys/%u
    PasswordAuthentication no
    AllowTcpForwarding no
    AllowAgentForwarding no
    PermitTunnel no
    X11Forwarding no
```

Put the public key of the machine into `/etc/ssh/keys/press7` (owner root, mode 644). Then let a task hand the files in, under an account that may move them:

```cron
* * * * * root /opt/windfang/windfang send /srv/sftp/press7/in --server https://transfer.example.com:9341 --route "From the press" --reason "Measurements of press 7" --then move --settle 30 --key-file /etc/windfang.key
```

- SFTP has no sign for *finished*. If the machine can do it, let it upload under a name ending in `.part` and rename the file afterwards. If not, choose `--settle` longer than its longest pause.
- `send` ignores links, so nobody can use one to hand in a file of the computer that he cannot read himself.
- The files that were sent stay in `in/sent`. Delete old ones from time to time: `find /srv/sftp/press7/in/sent -mtime +30 -type f -delete`

The other direction works the same way: `fetch --to` into a folder that an SFTP account can only read.

These settings were tried on Debian 13. On Windows, OpenSSH is an optional feature (*Settings › System › Optional features › OpenSSH Server*); we have not tried it there.

## Your own programs

Everything the commands do is part of the API, on the port of the respective side and with `Authorization: Bearer <key>`. `/api/v1/openapi.json` describes all fields; conventions and errors are in [api-foundation.md](api-foundation.md).

**Hand in**

| Step | Request |
|---|---|
| Find the route | `GET /api/v1/routes/mine` |
| New shipment | `POST /api/v1/shipments` with `routeId`, `subject`, `purpose` |
| Announce a file | `POST /api/v1/shipments/{id}/files` with `name`, `size` and, if known, `vendorSha256`; the answer names its `position` |
| Send a piece | `PATCH /api/v1/shipments/{id}/files/{position}/content?offset=…`, the bytes as body, their SHA-256 in the header `X-Content-SHA256`. At most 64 MB, 16 MB are sensible. |
| Where to go on | `GET` on the same address: `received` |
| Hand in | `POST /api/v1/shipments/{id}/submit` |
| What became of it | `GET /api/v1/shipments/{id}`: `state`, `stateReason` |

**Collect**

| Step | Request |
|---|---|
| What is ready | `GET /api/v1/pickup` |
| Get a file | `GET /api/v1/shipments/{id}/files/{position}/download`, also with `Range`. The `ETag` is the SHA-256 of the whole file, the header `X-Windfang-Pickup` names the pickup. |
| Or the package | `GET /api/v1/shipments/{id}/package` |
| Confirm | `POST /api/v1/pickups/{pickup}/confirm` with `fileId` and `sha256`, after the file has been stored |

Treat names of files as text, never as a path. The server lets no dangerous ones through, but your program should not depend on that.
