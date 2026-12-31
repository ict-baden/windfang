# Installation and configuration

All commands: [command-line.md](command-line.md)

Contents: [Install](#install) · [Firewall](#firewall) · [Three addresses](#three-addresses) · [Where things are](#where-things-are) · [Requirements](#requirements) · [Service](#service) · [Container](#container) · [Data folder](#data-folder) · [Vault on another disk](#vault-on-another-disk) · [Configuration](#configuration) · [HTTPS of the administration](#https) · [Host names](#host-names) · [PostgreSQL](#postgresql) · [Monitoring](#monitoring) · [Connections the server opens](#connections-the-server-opens) · [Updates](#updates) · [Removing](#removing) · [Check a download](#check-a-download) · [Forgotten password](#forgotten-password)

## Install

Choose your system, then go on with [the first start](#first-start). All files are also on the page of the [latest release](https://github.com/ict-baden/windfang/releases/latest); the addresses below always lead to the current version. .NET is included everywhere.

Put the server into a network of its own between office and plant, not into one of the two. Why, and which ports have to be open: [Firewall](#firewall).

### Windows

1. Download [`windfang-win-x64.msi`](https://github.com/ict-baden/windfang/releases/latest/download/windfang-win-x64.msi) and open it. It sets up the program, its service, an entry in the start menu and two rules in the firewall of Windows, for the office (TCP 9341) and the plant (TCP 9342). You can leave out either of them.
2. Read the setup code in a PowerShell window that you opened with *Run as administrator*:

   ```powershell
   Get-Content "$env:ProgramData\ICT-Baden\Windfang\einrichtungscode.txt"
   ```
3. Open *Windfang* in the start menu.

The file is not code-signed yet. If Windows shows *Windows protected your PC*, [check the download](#check-a-download), then choose *More info* › *Run anyway*.

### Debian and Ubuntu

```bash
curl -fLO https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.deb
sudo apt install ./windfang-linux-x64.deb
sudo cat /var/lib/ictbaden/windfang/einrichtungscode.txt        # the setup code
```

The service starts at once and with every start of the system. For ARM computers take `windfang-linux-arm64.deb`.

### Fedora, RHEL and relatives

```bash
sudo dnf install https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.rpm
sudo systemctl enable --now ictbaden-windfang
sudo cat /var/lib/ictbaden/windfang/einrichtungscode.txt        # the setup code
```

These systems never start a new service by themselves; the second line does it. For ARM computers take `windfang-linux-arm64.rpm`.

### Container

```bash
docker run -d --name windfang --restart unless-stopped -p 127.0.0.1:9340:9340 -p 9341:9341 -p 9342:9342 \
  -v windfang:/var/lib/ictbaden/windfang ghcr.io/ict-baden/windfang:1.0
docker logs windfang        # shows the setup code
```

More about it, also with PostgreSQL and ClamAV: [Container](#container).

### Without installation

[`windfang-win-x64.zip`](https://github.com/ict-baden/windfang/releases/latest/download/windfang-win-x64.zip), [`windfang-linux-x64.tar.gz`](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.tar.gz) and [`windfang-linux-arm64.tar.gz`](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-arm64.tar.gz) contain the program alone. Unpack one and start `windfang` (on Linux `./windfang`); the setup code appears in the console. To run it as a service, see [Service](#service). The same program is all that is needed for [`send` and `fetch`](automation.md) on other computers.

To look around first, `windfang --demo` starts with made-up data and leaves nothing behind.

### First start

Open `http://127.0.0.1:9340` on the server. The administration answers only there until you [change its address](#configuration). If the server has no screen, take the address along through SSH and open it on your own computer:

```bash
ssh -L 9340:127.0.0.1:9340 <server>
```

The assistant asks for the setup code and creates the first administrator. The code is in the file named above, on the console and in the log, and disappears after the setup. Without the assistant: `setup.adminUser` together with `setup.adminPasswordFile`, see [Configuration](#configuration).

*First steps* then shows what is left, in this order:

1. **Addresses and certificate.** Office and plant are reached under a name, for example `transfer.example.com`. Until there is a certificate, both sides stay closed. See [Three addresses](#three-addresses).
2. **Virus scanner.** Windfang contains none. [Set one up](scanners.md); for ClamAV plan 6 GB of memory. Without a scanner that passes its tests no route can start.
3. **First route:** direction, what is allowed, who approves.
4. **People** with their [roles](sign-in.md#roles-and-permissions). An administrator has no right on any route, and nobody else has one until you grant it there.

Then set up the [daily backup](backup.md) and [monitoring](#monitoring). Begin with one route and files that can wait.

## Firewall

Windfang stands between two networks, so the firewall between them decides whether it is worth anything. What matters is what is **closed**:

| From | To | Port | Allow |
|---|---|---|---|
| Office network | Windfang | TCP 9341 | yes |
| Plant network | Windfang | TCP 9342 | yes |
| Named computers of administrators | Windfang | TCP 9340 | only if you do not use SSH or a console, see [HTTPS](#https) |
| Office network | Windfang | TCP 9342 | **no** |
| Plant network | Windfang | TCP 9341 | **no** |
| Windfang | Office network | sign-in service (TCP 636, 443), mail (TCP 587), mirror for signatures | only what you use |
| Windfang | Internet | TCP 443 to the servers of your scanner's signatures | only if there is no mirror |
| Windfang | Plant network | everything | **no** |
| Office network | Plant network | everything | **no** |

- Windfang never opens a connection into the plant. Both sides call it. If a rule from Windfang to the plant seems necessary, something else is set up wrong.
- Which side somebody is on depends on the port alone. If the office can reach port 9342, somebody there still needs an account of the plant side, but the network no longer helps.
- One network adapter in the network between the two is enough. Two adapters, one in each network, would make the server itself the bridge you want to avoid. If you have two, switch off routing (`net.ipv4.ip_forward=0`; on Windows it is off by default) and bind every side to its own address: `"officeUrls": ["https://10.10.0.5:9341"], "plantUrls": ["https://10.20.0.5:9342"]`.
- Do not send HTTPS through a proxy that opens it: `send` and `fetch` would refuse its certificate, and it would see the files.

**On the server itself**, in addition. In these examples `10.10.0.0/16` is the office, `10.20.0.0/16` the plant.

`ufw` (Debian, Ubuntu):

```bash
sudo ufw allow from 10.10.0.0/16 to any port 9341 proto tcp
sudo ufw allow from 10.20.0.0/16 to any port 9342 proto tcp
sudo ufw deny out to 10.20.0.0/16
```

`firewalld` (Fedora, RHEL):

```bash
sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address=10.10.0.0/16 port port=9341 protocol=tcp accept'
sudo firewall-cmd --permanent --add-rich-rule='rule family=ipv4 source address=10.20.0.0/16 port port=9342 protocol=tcp accept'
sudo firewall-cmd --reload
```

Windows: the rules of the MSI open the two ports for every address. To limit them, leave them out (`ADDLOCAL=Main`) and create your own; an update of the MSI would replace changed ones:

```powershell
New-NetFirewallRule -DisplayName 'Windfang office' -Direction Inbound -Protocol TCP -LocalPort 9341 -RemoteAddress 10.10.0.0/16 -Action Allow
New-NetFirewallRule -DisplayName 'Windfang plant'  -Direction Inbound -Protocol TCP -LocalPort 9342 -RemoteAddress 10.20.0.0/16 -Action Allow
New-NetFirewallRule -DisplayName 'Windfang never calls the plant' -Direction Outbound -RemoteAddress 10.20.0.0/16 -Action Block
```

Replies to connections from the plant are not affected by the last line in any of the examples. Docker publishes ports past `ufw` and `firewalld`; there, limit the addresses at the firewall between the networks.

## Three addresses

| | Office | Plant | Administration |
|---|---|---|---|
| For | people and programs in the office network | people and programs in the plant network | administrators, monitoring |
| Setting | `officeUrls` | `plantUrls` | `urls` |
| Default | `https://*:9341` | `https://*:9342` | `http://127.0.0.1:9340` |
| Offers | hand in, approve if the route allows it, collect | hand in, approve, collect | routes, scanners, people, evidence. **Never files.** |

Each side only knows its own pages. An address of another side does not exist there (404), and sign-in is separate, see [Three sides, three sign-ins](sign-in.md#three-sides-three-sign-ins). `"officeUrls": ["none"]` closes a side.

**Certificate for office and plant.** Both sides speak only HTTPS, except on `127.0.0.1`. The simplest way is the own certificate authority of Windfang:

1. *Administration › Access*, or on the console `windfang certificate access --name transfer.example.com`. Enter every name and address the computers of both sides use, **also those you plan to use**: the authority is created for exactly these, see [below](#another-name-later).
2. From the browser it is valid at once; after the console, restart the server.
3. Distribute the certificate of the authority (`windfang-ca.crt`) to the computers of both sides. On Windows by group policy: *Computer Configuration › Policies › Windows Settings › Security Settings › Public Key Policies › Trusted Root Certification Authorities*. `send` and `fetch` can also take it with `--ca`.

The authority is valid for 15 years, the certificate of the server for about 13 months; the server renews it by itself, without a restart and without anything to do on the computers. The private keys are encrypted with the master key and are part of the [backup](backup.md).

If your computers already trust an authority of your own, use certificates of that one, one for each side or the same for both: `officeHttps.certificate` and `officeHttps.key`, `plantHttps.certificate` and `plantHttps.key`. A renewed file is picked up while the server runs.

**What the authority may do.** The computers trust it for everything, not only for Windfang. It is therefore limited when it is created: it is valid only for web servers with the names and addresses you entered (critical name constraints, RFC 5280) and for names below them. Even somebody who gets the folder `zertifikate` *and* the master key can only imitate this server, not a bank or a sign-in page. Keep both safe nevertheless.

<a id="another-name-later"></a>
**Another name later.** The limit is part of the certificate the computers already have, and nobody can change it there. With the same authority you can use fewer names or names below the existing ones. For any other name the computers would refuse the certificate altogether, under the old names as well. Windfang does not let it come to that and says why (WFG-1043). If you need the name:

1. Stop the server and move the folder `zertifikate` out of the data folder.
2. Start it and issue a certificate for all names, old and new. This creates a new authority.
3. Distribute the new `windfang-ca.crt`. Leave the old one in place until all have the new one, then remove it.

To avoid the gap, prefer a name to an address: a name such as `transfer.example.com` can move to another server or address without touching the authority.

## Where things are

| | Windows (MSI) | Linux (deb, rpm) |
|---|---|---|
| Program | `C:\Program Files\ICT Baden\Windfang` | `/opt/ictbaden/windfang`, command `windfang` |
| Data, with vault, logs and backups | `C:\ProgramData\ICT-Baden\Windfang` | `/var/lib/ictbaden/windfang` |
| Settings needed for the start | `windfang.json` in the data folder | `/etc/ictbaden/windfang/windfang.env` (with examples), or `windfang.json` in the data folder |
| Service | `ictbaden-windfang`, displayed as *Windfang* | `ictbaden-windfang` |
| Restart | `Restart-Service ictbaden-windfang` | `sudo systemctl restart ictbaden-windfang` |
| Messages | folder `logs` in the data folder; warnings also in the event viewer under *Windows Logs › Application* | `sudo journalctl -u ictbaden-windfang` |

Only administrators and the service can open the data folder.

On Linux, run commands with `sudo windfang …`, for example `sudo windfang backup`. In the deb and rpm packages the command uses the settings from `/etc/ictbaden/windfang/windfang.env`, and what it creates in the data folder belongs to the service afterwards.

On Windows, open PowerShell as Administrator and use the full path. With a data folder of your own, add it to every command:

```powershell
& "C:\Program Files\ICT Baden\Windfang\windfang.exe" backup
& "C:\Program Files\ICT Baden\Windfang\windfang.exe" backup --data "D:\Windfang"
```

**Without questions:** `msiexec /i windfang-win-x64.msi /qn` installs silently and never restarts Windows by itself. Further values go at the end of the line:

| Value | |
|---|---|
| `ADDLOCAL=Main` | without the firewall rules. With one of them: `ADDLOCAL=Main,FirewallOffice` or `ADDLOCAL=Main,FirewallPlant` |
| `DATAFOLDER="D:\Windfang"` | another data folder, without a backslash at the end. Only for the first installation; an update keeps it. |
| `INSTALLFOLDER="D:\Programs\Windfang"` | another folder for the program; an update keeps it |
| `/l*v install.log` | write a log, if something goes wrong |

## Requirements

| System | |
|---|---|
| Windows | x64, Windows Server 2019 or Windows 10 (1809) or newer |
| Linux | x64 or arm64 with glibc 2.28 or newer and systemd. The packages are tested on Debian 13, Ubuntu 24.04, Fedora 45 and CentOS Stream 10 (RHEL 10); they bring in what they need. For the archive, install `libicu` and `ca-certificates` yourself. |
| Container | see [below](#container) |
| Memory | plan 1 GB for Windfang, and up to 1 GB more for every file that is checked at the same time. ClamAV needs 6 GB of its own, see [Virus scanners](scanners.md#memory). |
| Disk | everything that is handed in lies in the vault, by default for 30 days after it was collected. Below 1 GB of free space no upload begins. |

## Service

The MSI and the deb and rpm packages have already done this. With the zip or tar.gz, run as Administrator or root, from the folder where the program is going to stay, for example `C:\Program Files\Windfang` or `/opt/ictbaden/windfang`:

```bash
windfang service install
```

On Windows the service runs under its own account `NT SERVICE\ictbaden-windfang`, on Linux under a dynamic systemd user. With a data folder of your own on Linux, name the account that owns it: `windfang service install --data /srv/windfang --user transfer`. `service uninstall` removes the service and keeps the data.

If you prefer to install the files yourself on Linux, use the unit from the package. It is the same definition for the fixed folder `/opt/ictbaden/windfang`. Use either this unit or `service install`, not both.

```bash
sudo mkdir -p /opt/ictbaden
sudo tar -xzf windfang-linux-x64.tar.gz -C /opt/ictbaden
sudo cp /opt/ictbaden/windfang/ictbaden-windfang.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now ictbaden-windfang
sudo journalctl -u ictbaden-windfang        # shows the setup code
```

The unit sets no limit for the start (`TimeoutStartSec=infinity`): after an update the server first backs up and converts the database, and with a large one that takes longer than the 90 seconds systemd usually allows.

Settings such as addresses go into `windfang.json` in the data folder, into `/etc/ictbaden/windfang/windfang.env` (deb and rpm), or into the unit with `systemctl edit ictbaden-windfang`:

```ini
[Service]
Environment=WINDFANG_ACCESS_NAMES=transfer.example.com
```

The socket of a ClamAV on the same computer usually belongs to a group; how the service gets into it is described for [Debian](scanners.md#debian-and-ubuntu) and [Fedora](scanners.md#fedora-and-red-hat-and-its-relatives-with-epel).

## Container

The image `ghcr.io/ict-baden/windfang` is based on Ubuntu 24.04 and exists for amd64 and arm64. The server runs without root (user 1654) and needs no writable file system besides its volume and `/tmp`.

```bash
docker run -d --name windfang -p 127.0.0.1:9340:9340 -p 9341:9341 -p 9342:9342 \
  -e WINDFANG_ACCESS_NAMES=transfer.example.com -v windfang:/var/lib/ictbaden/windfang ghcr.io/ict-baden/windfang:1.0
docker logs windfang        # shows the setup code
```

`1.0.0` is one version, `1.0` the newest correction of it, `latest` the newest version. To build it yourself, from the root of the repository: `docker build -f packaging/Dockerfile -t windfang .`

[`packaging/compose.yaml`](../packaging/compose.yaml) is an example with PostgreSQL, [`packaging/clamav/`](../packaging/clamav/compose.clamav.yaml) adds ClamAV in an internal network. For both together you need these three files, in the same folders as here:

```bash
echo "WINDFANG_DB_PASSWORD=$(openssl rand -hex 24)" > packaging/.env
echo "WINDFANG_ACCESS_NAMES=transfer.example.com" >> packaging/.env
docker compose -f packaging/compose.yaml -f packaging/clamav/compose.clamav.yaml up -d
```

Then enter the scanner *ClamAV* with the address `tcp://clamav:3310`. Fetching the signatures takes a few minutes at the first start.

- The administration listens on all addresses of the container with plain HTTP on port 9340. The examples publish the port on `127.0.0.1` only. For other computers put a [reverse proxy](#https) in front of it or configure a certificate; then also replace the health check of the image.
- The volume contains the vault and the master key `schluessel`, even if the data is in PostgreSQL. Without the key nothing can be read any more. See [backup.md](backup.md).
- A folder of the host as volume has to belong to user 1654.
- After an update the server first backs up and converts the database, which can take minutes with a large one. Until then the container is `starting`, for up to an hour, and not `unhealthy`. An orchestrator with probes of its own needs the same patience (Kubernetes: a `startupProbe`).
- Commands run with `docker exec windfang ./windfang admin reset-password anna --generate`.

## Data folder

| System | Default |
|---|---|
| Windows | `%ProgramData%\ICT-Baden\Windfang` |
| Linux | `/var/lib/ictbaden/windfang` |

Another folder: `--data <folder>`, or `WINDFANG_DATA` when you start the program yourself or in the container. A service gets its folder when it is set up (`DATAFOLDER` of the MSI, `service install --data`) and ignores `WINDFANG_DATA`. The folder contains the SQLite database, the master key (`schluessel`), the certificate authority for office and plant (`zertifikate`), the vault (`tresor`), logs, backups and `windfang.json`. With SQLite exactly one server may use a folder.

The files of the shipments are in `tresor`, each encrypted with a key of its own and under a random name. The virus scanner of the server cannot look into them there and does not need to; exclude the folder if it slows things down. [Backups](backup.md) do not contain the vault.

Only the account of the server and administrators may read the folder, because whoever can read it has every secret and whoever can write to it can make himself an administrator. The server therefore checks an existing folder at every start:

- Access for general groups such as *Users* or *Everyone* (Linux: group and others) is removed. The log names them. If they had access before, consider the master key and the passwords as known.
- A folder or database that belongs to somebody else is refused on Windows. If the content is in order, an administrator takes it over with the `icacls` command from the message; `service install` does so itself as long as the folder is empty. On Linux the server starts, but shows a notice.
- An open folder with files that are not from Windfang is refused, so that no rights are changed there. Use an empty folder.
- Single accounts that somebody entered on purpose keep their access and appear in a notice.

## Vault on another disk

Large files need room. `vaultFolder` moves the vault; the folder should be for Windfang alone. On Windows give the account `NT SERVICE\ictbaden-windfang` the right to change it. On Linux the service may write only to its own data folder, so give it access once, here for `/srv/windfang-vault`:

```bash
sudo groupadd --system windfang-vault
sudo mkdir -p /srv/windfang-vault
sudo chgrp windfang-vault /srv/windfang-vault
sudo chmod 2770 /srv/windfang-vault
sudo systemctl edit ictbaden-windfang
```

In the editor, enter these lines, save, and restart the service with `sudo systemctl restart ictbaden-windfang`:

```ini
[Unit]
RequiresMountsFor=/srv/windfang-vault

[Service]
Environment=WINDFANG_VAULT_FOLDER=/srv/windfang-vault
ReadWritePaths=/srv/windfang-vault
SupplementaryGroups=windfang-vault
```

Do this before the first shipment. To move an existing vault, stop the server and copy all files with their names, also `tresor-kennung`: by this file the server recognizes its vault. If the drive is not connected one day, the server deletes nothing and [says what to do](backup.md#the-vault-is-missing).

### A disk for unpacking

To check a large archive, Windfang unpacks it piece by piece into `tmp/pruefung` in the data folder, encrypted and only as long as the check runs. It never takes the last gigabyte there. If you check many large archives, give this folder a disk of its own with `inspectionFolder`; then it shares its room with nobody, and the check may use nearly all of it. It has to be larger than the largest file inside an archive. Another folder on the same disk gains nothing: Windfang notices that, keeps the last gigabyte free and counts announced uploads as before. Set up the rights as for the vault above, with `WINDFANG_INSPECTION_FOLDER`. The folder should be for Windfang alone.

## Configuration

Values come from `windfang.json` in the data folder, then from environment variables, then from the command line; the later one wins. Unknown entries in the file stop the start, so that typing errors are noticed. Everything that is not needed to start the server is configured in the browser instead.

```json
{
  "accessNames": ["transfer.example.com"],
  "urls": ["https://*:9443"],
  "https": { "certificate": "server.pem", "key": "server.key" },
  "database": { "kind": "postgresql", "connectionString": "Host=db;Database=windfang;Username=windfang;Password=…" }
}
```

| File | Environment | Default | Meaning |
|---|---|---|---|
| `officeUrls` | `WINDFANG_OFFICE_URLS` | `https://*:9341` | Addresses of the office side, several separated by `;`. `none` closes it. Plain `http://` only on `127.0.0.1`. |
| `plantUrls` | `WINDFANG_PLANT_URLS` | `https://*:9342` | The same for the plant side |
| `urls` | `WINDFANG_URLS` | `http://127.0.0.1:9340` | Addresses of the administration. The three need ports of their own. |
| `accessNames` | `WINDFANG_ACCESS_NAMES` | – | Names and addresses of office and plant in a certificate Windfang issues itself. Without this entry they are set in the browser. |
| `officeHttps.certificate`, `.key`, `.password` | `WINDFANG_OFFICE_HTTPS_CERTIFICATE`, `_KEY`, `_PASSWORD` | – | Certificate of your own for the office side, PFX or PEM |
| `officeHttps.hsts` | `WINDFANG_OFFICE_HTTPS_HSTS` | `true` | As `https.hsts` |
| `plantHttps.certificate`, `.key`, `.password` | `WINDFANG_PLANT_HTTPS_CERTIFICATE`, `_KEY`, `_PASSWORD` | – | Certificate of your own for the plant side, PFX or PEM |
| `plantHttps.hsts` | `WINDFANG_PLANT_HTTPS_HSTS` | `true` | As `https.hsts` |
| `trustedProxies` | `WINDFANG_TRUSTED_PROXIES` | – | Addresses of the reverse proxies whose `X-Forwarded-…` headers count, see [HTTPS](#https) |
| `proxyHops` | `WINDFANG_PROXY_HOPS` | 1 | Number of trusted proxies a request passes one after the other |
| `allowedHosts` | `WINDFANG_ALLOWED_HOSTS` | – | Further names of this server, see [Host names](#host-names) |
| `metrics` | `WINDFANG_METRICS` | `true` | Offer `/metrics` |
| `maxRequestMegabytes` | `WINDFANG_MAX_REQUEST_MEGABYTES` | 64 | Largest single request, 1 to 1024. Files are uploaded in pieces of 16 MB and can be much larger. |
| `vaultFolder` | `WINDFANG_VAULT_FOLDER` | `tresor` | Folder for the encrypted files, relative to the data folder or a path of its own, see [above](#vault-on-another-disk). Several servers need the same folder. |
| `inspectionFolder` | `WINDFANG_INSPECTION_FOLDER` | `tmp/pruefung` | Folder in which large archives are unpacked for the check, relative to the data folder or a path of its own, see [above](#a-disk-for-unpacking). |
| `scannerCommands` | – | – | Virus scanners that are started as a program, see [scanners.md](scanners.md#command-line). Only possible in the file. |
| `database.kind` | `WINDFANG_DATABASE_KIND` | `sqlite` | `sqlite` or `postgresql` |
| `database.connectionString` | `WINDFANG_DATABASE_CONNECTION_STRING` | – | PostgreSQL connection |
| `https.certificate` | `WINDFANG_HTTPS_CERTIFICATE` | – | PFX or PEM file, relative to the data folder |
| `https.key` | `WINDFANG_HTTPS_KEY` | – | Private key for PEM |
| `https.password` | `WINDFANG_HTTPS_PASSWORD` | – | Password of the certificate or key |
| `https.hsts` | `WINDFANG_HTTPS_HSTS` | `true` | Tell browsers to use only HTTPS for this name from now on |
| `log.level` | `WINDFANG_LOG_LEVEL` | `information` | `trace`, `debug`, `information`, `warning`, `error` |
| `log.file` | `WINDFANG_LOG_FILE` | `true` | Write log files |
| `log.retainDays` | `WINDFANG_LOG_RETAIN_DAYS` | 30 | Days to keep log files |
| `log.maxFileMegabytes` | `WINDFANG_LOG_MAX_FILE_MEGABYTES` | 20 | Size at which a new file begins |
| `log.eventLog` | `WINDFANG_LOG_EVENT_LOG` | `false` | Also write warnings and errors to the Windows event log (*Windows Logs › Application*, source `ictbaden-windfang`). The Windows service always does |
| `setup.code` | `WINDFANG_SETUP_CODE` | random | Fixed setup code, at least 12 letters or digits |
| `setup.adminUser` | `WINDFANG_SETUP_ADMIN_USER` | – | Set up without the assistant |
| `setup.adminPassword` | `WINDFANG_SETUP_ADMIN_PASSWORD` | – | Its first password; has to be changed at the first sign-in |
| `setup.adminPasswordFile` | `WINDFANG_SETUP_ADMIN_PASSWORD_FILE` | – | The same from a file (container secrets) |
| `setup.instanceName` | `WINDFANG_SETUP_INSTANCE_NAME` | computer name | Name of the installation |
| – | `WINDFANG_MASTER_KEY` | file `schluessel` | Key for stored secrets, 32 bytes in Base64. Deliberately not possible in the file. |

## HTTPS

This section is about the administration; for office and plant see [Three addresses](#three-addresses). By default it answers only on the server itself, and the best way there from another computer is SSH as in [First start](#first-start). If other computers shall reach it directly, passwords should travel encrypted, and the firewall should let through only the computers of the administrators.

- **Own certificate:** set `https.certificate` (and `https.key`) and use an `https://` address. A renewed file is picked up while the server runs. If you put the file into the data folder before the first start, close the folder for other accounts first (Linux: `chmod 700`); the server refuses an open folder with foreign files.
- **Self-signed:** `windfang certificate create --name transfer.example.com` writes `zertifikat.pfx` into the data folder. It is used automatically when no other certificate is configured. Browsers show a warning until the certificate is trusted.
- **Reverse proxy:** let the proxy handle HTTPS, enter its address in `trustedProxies` and make it send `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host`. For `/api/v1/events` buffering must be off.

Every computer in `trustedProxies` can claim any address for its requests. Enter the single addresses of the proxies, not a network that also contains users: otherwise they can get around the allowed networks of API clients and the limits for wrong passwords. The proxy has to *append* the address of its caller to `X-Forwarded-For` or replace the header (both are common defaults). With several proxies in a row, list all of them and set `proxyHops` to their number.

Over HTTPS the server sends `Strict-Transport-Security` for half a year. Browsers then refuse plain HTTP **for the whole host name, on every port**. If another service with plain HTTP runs under the same name, give Windfang its own name or set `https.hsts` to `false`.

## Host names

The server only answers requests for names that belong to it. Otherwise a foreign website could point its own name to the address of your server and use it from the browser of a visitor. These names are always accepted: IP addresses, `localhost`, the name of the computer with and without its domain, names in the addresses and the certificate, and the public addresses from the settings. Others, for example an alias in the DNS or the service name inside a container network that Prometheus uses, belong in `allowedHosts`:

```json
{ "allowedHosts": ["transfer.example.com", "*.plant.example.com", "windfang"] }
```

Otherwise the answer is 400 with the code WFG-1019.

## PostgreSQL

Create an empty database and an account that owns it, then set the connection. The tables are created at the first start. Several servers can share one PostgreSQL database; all of them need the same master key (`WINDFANG_MASTER_KEY`, or a copy of the file `schluessel`). They also need the same vault (`vaultFolder` on shared storage) and the same folder `zertifikate`: issue the certificate on one of them and copy the folder to the others, otherwise every server has an authority of its own. Choose the collation of the database according to the preferred order of names in lists.

The database has to know letters beyond ASCII: names differing only in upper and lower case (“Ärzte”, “ÄRZTE”) are the same name for Windfang, and the search ignores case. With `LC_CTYPE` `C` from the operating system this fails for umlauts and accents; the server then shows a notice. Create the database with ICU, for example:

```sql
CREATE DATABASE windfang OWNER windfang TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'und';
```

## Monitoring

| Address | Answer |
|---|---|
| `/health/live` | 200 as long as the program runs |
| `/health/ready` | 200 if the database answers and the drive with the data folder has at least 64 MB left, otherwise 503. A restart does not help against a full disk; the message on the pages of Windfang and `windfang status` name the reason. |
| `/metrics` | Prometheus text; from the same computer, or with an API client that has the permission |

`windfang status` checks server, scanners, age of the signatures and notices in one call and tells the result by its [exit code](command-line.md#windfang-status), as text or JSON.

**Behind a reverse proxy on the same computer** every request reaches Windfang from `127.0.0.1`. It recognises requests from outside by the headers `X-Forwarded-For`, `Forwarded` or `Via`. Make sure the proxy sends one of them, as described under [HTTPS](#https), or do not pass `/metrics` on at all; otherwise the figures (numbers and the version of the server, no names or contents) are open to everybody who reaches the proxy. `WINDFANG_METRICS=false` switches them off.

## Connections the server opens

Only to systems somebody has entered: virus scanners, sign-in services, mail servers and webhook targets. It never looks for updates of its own and never connects to a computer that hands in or collects files. ClamAV fetches its signatures itself.

**Addresses in your own network and `127.0.0.1` are allowed**, because such systems are there. So whoever may manage webhooks can make the server send a signed `POST` to any computer and port it reaches; its answer is not shown and redirects are not followed. Give this right only to people who may do that, and limit the outgoing connections of the server with a [firewall](#firewall). Then it holds even if somebody makes a mistake here.

## If the server breaks down

Some errors end the whole program, for example a file that exhausts its memory. The service or container then starts again. So that the same work does not take it down again and again, Windfang notes the beginning and the end of work that reads foreign content, and of scheduled tasks. What was interrupted twice this way is refused with WFG-7022, and everything else goes on; a scheduled task pauses for six hours.

The note applies to the version of the server that broke down. After an update the content is tried again. The log names the work that was refused. Please [report](../SECURITY.md) such a case, because one file should never be able to stop the server.

## Updates

Make a [backup](backup.md) first: `windfang backup` works while the server runs. Then install the new version over the old one. Data, settings and changes to the service stay.

| | |
|---|---|
| Windows | open the new `windfang-win-x64.msi`, or `msiexec /i windfang-win-x64.msi /qn` |
| Debian, Ubuntu | download the new file, then `sudo apt install ./windfang-linux-x64.deb` |
| Fedora, RHEL | `sudo dnf install https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.rpm` |
| Container | pull the new image and create the container again with the same volume |
| Archive | stop the server, replace all files of the program, start it again |

The service restarts by itself, except with the archive. At the first start of a new version the server adapts the database, which can take minutes with a large one; do not interrupt it. A server that is older than its database refuses to start, so there is no way back without the backup. With several servers, stop all of them first.

There is no package source that updates itself: `apt upgrade` and `dnf upgrade` do not find new versions. *Watch* › *Custom* › *Releases* on GitHub tells you about them.

**From the archive to a package:** run `windfang service uninstall` with the old program, then install the package. It uses the data in the default folder. On Windows, name another data folder with `DATAFOLDER`.

## Removing

Removing the program keeps the data folder, so that a later installation goes on where you stopped.

| | Remove | Delete the data too |
|---|---|---|
| Windows | *Settings › Apps*, or `msiexec /x windfang-win-x64.msi /qn` | then delete `C:\ProgramData\ICT-Baden\Windfang` |
| Debian, Ubuntu | `sudo apt remove ictbaden-windfang` | `sudo apt purge ictbaden-windfang` |
| Fedora, RHEL | `sudo dnf remove ictbaden-windfang` | then `sudo rm -r /var/lib/private/ictbaden/windfang /var/lib/ictbaden/windfang` |
| Container | `docker rm -f windfang` | `docker volume rm windfang` |
| Archive | `windfang service uninstall`, then delete the program | then delete the data folder |

Deleted data cannot be brought back, including the master key, all files in the vault and the certificate authority your computers trust. `purge` also deletes `/etc/ictbaden/windfang`; `dnf remove` keeps a changed `windfang.env` as `windfang.env.rpmsave`. A vault in a folder of its own (`vaultFolder`) stays in every case; without the master key nobody can read it.

Afterwards, remove the certificate authority (`windfang-ca.crt`) from the computers of both sides and close the ports in the firewall.

## Check a download

`SHA256SUMS.txt` in every release contains the checksums of all files. On Linux, in the folder with the download:

```bash
curl -fLO https://github.com/ict-baden/windfang/releases/latest/download/SHA256SUMS.txt
sha256sum --check --ignore-missing SHA256SUMS.txt
```

On Windows, compare the output of `Get-FileHash windfang-win-x64.msi` with the line in that file.

The [GitHub CLI](https://cli.github.com/) proves in addition that a file was built from this source, on any system:

```bash
gh attestation verify windfang-linux-x64.deb -R ict-baden/windfang
```

`windfang-sbom.cdx.json` lists all parts of the packages (CycloneDX).

## Forgotten password

```bash
windfang admin reset-password anna --generate
```

This also lifts a lock and works while the server runs. `--make-administrator` gives the account the administrator role.
