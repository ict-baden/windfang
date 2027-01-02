<p align="center">
  <img src="docs/assets/banner.png" alt="Windfang – Two doors, never both open. The self-hosted file transfer lock between office and plant networks: hand in, check, approve, pick up on the other side." width="100%">
</p>

<p align="center">
  <a href="https://github.com/ict-baden/windfang/releases/latest"><img alt="Download: current version" src="https://img.shields.io/github/v/release/ict-baden/windfang?label=Download&logo=github&logoColor=white&color=2ea44f"></a>
  <img alt="Windows x64" src="https://img.shields.io/badge/Windows-x64-0078D4">
  <img alt="Linux x64 and arm64" src="https://img.shields.io/badge/Linux-x64%20%7C%20arm64-E95420?logo=linux&logoColor=white">
  <a href="docs/installation.md#container"><img alt="Container: ghcr.io/ict-baden/windfang" src="https://img.shields.io/badge/Container-ghcr.io-2496ED?logo=docker&logoColor=white"></a>
  <img alt=".NET 10" src="https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white">
  <img alt="User interface in English, German, Spanish, French and Chinese" src="https://img.shields.io/badge/UI-en%20%7C%20de%20%7C%20es%20%7C%20fr%20%7C%20zh--Hans-6B7280">
  <a href="LICENSE"><img alt="Licence: MIT" src="https://img.shields.io/badge/Licence-MIT-blue"></a>
  <a href="https://github.com/ict-baden/windfang/actions/workflows/build.yml"><img alt="Build" src="https://github.com/ict-baden/windfang/actions/workflows/build.yml/badge.svg"></a>
</p>

<p align="center">
  <b><a href="#install">Download</a></b>
  &nbsp;·&nbsp; <a href="#try-it-in-one-minute">Try it</a>
  &nbsp;·&nbsp; <a href="#how-it-works">How it works</a>
  &nbsp;·&nbsp; <a href="#where-it-stands">Where it stands</a>
  &nbsp;·&nbsp; <a href="#documentation">Documentation</a>
  &nbsp;·&nbsp; <a href="#what-windfang-does-not-do">Limits</a>
</p>

<br>

<p align="center">
  <b>Windfang brings recipes, firmware and documents from the office into the plant network, and back.</b><br>
  Files are handed in on one side, checked in the middle, approved by a person and picked up on the other side.<br>
  Afterwards you can show who sent what, who approved it and what was checked.
</p>

<p align="center">
  <sub>For plants where files travel on USB sticks today, or through a shared folder nobody watches.<br>
  It runs on your own server, on Windows, Linux or in a container. No cloud, no editions, no licence key.</sub>
</p>

<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/overview-dark.png">
    <img alt="Overview: a drawn house in cross-section. On the left the office, on the right the plant hall, between them a small room with two doors. A parcel lies on the table there under a lamp and waits for its approval. Both doors are closed." src="docs/assets/screenshots/overview-light.png" width="860">
  </picture>
</p>

A *Windfang* is the small room between two front doors. You come in through one, it closes, then the other opens. That is the whole idea: **two doors, never both open.**

<p align="center">
  <a href="docs/assets/windfang-demo-en.mp4"><img src="docs/assets/demo-preview.webp" alt="Short preview of the demo video: a recipe is handed in, checked, approved and picked up in the real user interface" width="800"></a><br>
  <sub><a href="docs/assets/windfang-demo-en.mp4"><b>Watch the demo video</b></a> &nbsp;·&nbsp; <a href="docs/assets/windfang-demo-de.mp4">German version</a></sub>
</p>

## Try it in one minute

The demo shows a made-up plant with four routes and three months of history. It needs no installation, contacts nothing outside your computer and deletes its data at the end.

**Windows**, in PowerShell:

```powershell
Invoke-WebRequest https://github.com/ict-baden/windfang/releases/latest/download/windfang-win-x64.zip -OutFile windfang.zip
Expand-Archive windfang.zip
.\windfang\windfang.exe --demo
```

**Linux:**

```bash
curl -fL https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.tar.gz | tar -xz
./windfang/windfang --demo
```

Then open the three addresses side by side: the office at `http://127.0.0.1:9341`, the plant at `http://127.0.0.1:9342`, the administration at `http://127.0.0.1:9340`. The console shows the accounts and the password. Hand in a file of your own on one side, approve it as another person and collect it on the other. Only the virus scanner is simulated, and it says so.

The demo speaks the language of your system; `--language en`, `de`, `es`, `fr` or `zh-Hans` chooses another one.

## How it works

1. **Hand in.** Somebody in the office chooses a route, for example *Recipes → Line 2*, drops the files and writes what they are for. From then on nobody can change them.
2. **Check.** Windfang looks at names, real file types, archives, macros and signatures, and hands every file to your virus scanner. If something cannot be checked, the shipment is held. No answer never counts as *clean*.
3. **Approve.** Somebody else decides, normally in the plant, and sees what was checked and what was not. Nobody approves their own files unless you allow it on that route.
4. **Pick up.** The files are ready on the other side, in the browser, by a scheduled command, or as a signed package for a USB drive.
5. **Look it up.** Every step is recorded with name, time and checksum.

<table>
  <tr>
    <td width="50%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/send-dark.png">
        <img alt="Hand in: the page says what is allowed on the chosen route before anything is uploaded. Two files are in the box, below them the name of the shipment and what it is needed for." src="docs/assets/screenshots/send-light.png" width="430">
      </picture>
    </td>
    <td width="50%" align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/approval-dark.png">
        <img alt="Approve: on the left what is waiting, on the right who handed it in and what for, what was checked, what was not, and that one file has the vendor’s checksum." src="docs/assets/screenshots/approval-light.png" width="430">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Hand in</b><br>
      Large files go on where they stopped, even after the browser was closed.</td>
    <td valign="top"><b>Approve</b><br>
      Everything for the decision on one page, in whole sentences.</td>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/pickup-dark.png">
        <img alt="Collect: large cards, one button each, with the checksum of every file." src="docs/assets/screenshots/pickup-light.png" width="430">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/shipment-dark.png">
        <img alt="One shipment: a manual that calls itself a PDF is really a Windows program. The parcel stands in a red cage, both doors are closed, and a sentence says why." src="docs/assets/screenshots/shipment-light.png" width="430">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Collect</b><br>
      Large enough for gloves and a touch panel.</td>
    <td valign="top"><b>Every shipment</b><br>
      Where it is, what was found, and what to do about it.</td>
  </tr>
  <tr>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/routes-dark.png">
        <img alt="Routes: office and plant with four routes drawn as paths between them." src="docs/assets/screenshots/routes-light.png" width="430">
      </picture>
    </td>
    <td align="center" valign="middle">
      <picture>
        <source media="(prefers-color-scheme: dark)" srcset="docs/assets/screenshots/evidence-dark.png">
        <img alt="Evidence for the last 30 days: shipments, collected, blocked, exceptions and emergency releases at the top, below them every shipment with its check, its decisions and its state." src="docs/assets/screenshots/evidence-light.png" width="430">
      </picture>
    </td>
  </tr>
  <tr>
    <td valign="top"><b>Routes</b><br>
      Each has its own rules: which files, who sends, who approves, who collects.</td>
    <td valign="top"><b>Evidence</b><br>
      For a period or one shipment, to print and sign, or as CSV and XLSX.</td>
  </tr>
</table>

### By itself, at night

```bash
windfang send  /srv/recipes --server https://transfer.example.com:9341 --route "Recipes" --reason "Nightly recipes" --then move
windfang fetch --to /srv/line2 --server https://transfer.example.com:9342 --route "Recipes"
```

The same program works on the computers of both sides, for example from the task scheduler. `fetch` shows a shipment only when it is complete and every checksum matches. The checks and the approval stay the same. [Automation, also with SFTP](docs/automation.md)

### Without a network

*Package for a USB stick* gives you one signed file. On a computer that has no connection at all, `windfang verify` shows where it comes from and whether anything in it was changed.

## Where it stands

Windfang belongs in a network of its own between office and plant, often called DMZ. **Both sides call the server. It never opens a connection into the plant.**

| From | To | Port | |
|---|---|---|---|
| Office | Windfang | 9341 | HTTPS |
| Plant | Windfang | 9342 | HTTPS |
| Computers of the administrators | Windfang | 9340 | closed to the network until you change it |
| Windfang | Office | as needed | only what you set up there: sign-in service, mail server, virus signatures |
| Windfang | Plant | – | **nothing** |
| Office | Plant | – | **nothing** |

Which side somebody is on is decided by the port, never by anything in the request. An account, a session or a key of the office is worth nothing on the plant side. [Firewall rules for common systems](docs/installation.md#firewall)

## Install

.NET is included everywhere. The recommended file sets up the service, too.

| System | Recommended | Without installation |
|---|---|---|
| **Windows** x64 | [windfang-win-x64.msi](https://github.com/ict-baden/windfang/releases/latest/download/windfang-win-x64.msi) | [windfang-win-x64.zip](https://github.com/ict-baden/windfang/releases/latest/download/windfang-win-x64.zip) |
| **Debian, Ubuntu** x64 | [windfang-linux-x64.deb](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.deb) | [windfang-linux-x64.tar.gz](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.tar.gz) |
| **Debian, Ubuntu** arm64 | [windfang-linux-arm64.deb](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-arm64.deb) | [windfang-linux-arm64.tar.gz](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-arm64.tar.gz) |
| **Fedora, RHEL** x64 | [windfang-linux-x64.rpm](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.rpm) | [windfang-linux-x64.tar.gz](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-x64.tar.gz) |
| **Fedora, RHEL** arm64 | [windfang-linux-arm64.rpm](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-arm64.rpm) | [windfang-linux-arm64.tar.gz](https://github.com/ict-baden/windfang/releases/latest/download/windfang-linux-arm64.tar.gz) |
| **Container** amd64, arm64 | `ghcr.io/ict-baden/windfang:1.0` | |

Afterwards open `http://127.0.0.1:9340` on the server. An assistant asks for the setup code; *First steps* then leads you through certificate, scanner, first route and people. [Step by step](docs/installation.md#install)

**You also need a virus scanner.** Windfang contains none, and without one nothing gets through. If you have none for this purpose, take ClamAV, which is free: [Virus scanners](docs/scanners.md). Plan 6 GB of memory for it.

The files are not code-signed yet, so Windows may ask before the installation. [How to check a download](docs/installation.md#check-a-download).

## What Windfang does not do

- **It cannot prove that a file is harmless.** It reports what its rules and your scanners find. A project file for a controller, for example, is recognised, but nobody judges the program inside.
- **It does not change files.** No disarming (CDR), no sandbox, no data loss prevention. What comes out is bit for bit what went in; otherwise the signature of a firmware would break.
- **It replaces neither a firewall nor a data diode.**
- **ClamAV checks nothing above 2 GB.** Such files are held unless another required scanner can handle them.
- **One server.** No high availability, no approval in several stages, no guests from outside.

And, openly, because it matters here more than elsewhere:

- **No independent security test so far.** Nobody outside has tried to break in.
- **Not tried in a real plant so far.** Please begin with one route and files that can wait.
- **Not code-signed.**
- **Only ClamAV was tested as a real scanner.** ICAP and Microsoft Defender were tested against replicas.

The complete list: [Limitations](docs/limitations.md). What the software helps with in terms of the usual guidelines, and what it does not claim: [Guidelines](docs/guidelines.md).

## Security

- **In doubt, nothing passes.** An error, a timeout, a missing scanner, old signatures or an answer nobody knows all mean *not checked*. Nobody can override a blocked file, not even an administrator.
- **One gate.** Files leave only with a release for exactly this content. There is no second way, not even for administrators or for troubleshooting.
- **Administrators do not get to the files.** They set up routes and accounts. If they give themselves a right on a route, the audit log says so.
- **Encrypted at rest.** Every file has its own key and a random name on the disk.
- **Foreign files are opened in a separate process** without keys, paths or settings. If a file brings it down, only that file is affected.
- **Your data stays with you.** No telemetry, no account with us. [What is stored and where the server connects](docs/data-and-privacy.md)

Please report vulnerabilities privately: [SECURITY.md](SECURITY.md).

## Documentation

| Set up and run | For programs and the curious |
|---|---|
| [Installation, firewall and configuration](docs/installation.md) | [Automation: send, fetch, SFTP](docs/automation.md) |
| [Virus scanners](docs/scanners.md) | [Command line](docs/command-line.md) |
| [Sign-in](docs/sign-in.md) | [Format of the signed package](docs/package-format.md) |
| [Backup and restore](docs/backup.md) | [API foundation](docs/api-foundation.md) · [error codes](docs/error-codes.md) |
| [Data and privacy](docs/data-and-privacy.md) | [Development](docs/development.md) · [contributing](CONTRIBUTING.md) |
| [Limitations](docs/limitations.md) · [Guidelines](docs/guidelines.md) | [Architecture](ARCHITEKTUR.md) (German) · [Changelog](CHANGELOG.md) |

A running server describes its API at `/api/v1/openapi.json`, for each side its own part.

## Publisher and support

Windfang is published by **ICT Baden GmbH** – free and open source software under the [MIT licence](LICENSE).

| | |
|---|---|
| Support | free via GitHub, guaranteed with a [support contract](SUPPORT.md) |
| Product page | [ict-baden.de/en/products/windfang](https://ict-baden.de/en/products/windfang/) · [deutsch](https://ict-baden.de/produkte/windfang/) |
| Legal notice (Impressum) | [ict-baden.de/impressum](https://ict-baden.de/impressum/) |
| Data and privacy | [what the server stores and where it connects](docs/data-and-privacy.md) |
| Security | [SECURITY.md](SECURITY.md) |
| Third-party licences | [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) |

<sub>ClamAV is a trademark of Cisco Systems, Inc. Microsoft, Windows, Windows Server, Active Directory, Entra and Microsoft Defender are trademarks of the Microsoft group of companies. Other names are trademarks of their owners. They are used only to describe what Windfang works with; it is not affiliated with these companies.</sub>

<br>

<p align="center">
  <img src="docs/assets/logo.svg" alt="" width="48"><br>
  <sub><b>Windfang</b> · Two doors, never both open · published by ICT Baden GmbH · <a href="https://ict-baden.de/impressum/">Impressum</a></sub>
</p>
