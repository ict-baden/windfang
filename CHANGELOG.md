# Changelog

All notable changes to Windfang are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions: [SemVer](https://semver.org/).

## [Unreleased]

## [1.0.0] - 2026-12-31

The first public version of Windfang, the self-hosted file transfer lock between office and plant networks. Files are handed in on one side, checked, approved and picked up on the other. It runs on Windows, Linux or in a container, with SQLite or PostgreSQL.

To look around first, start `windfang --demo`: a made-up plant with four routes and three months of history, in your language. It connects to nothing outside your computer.

### On the way

- **Three separate addresses** for office, plant and administration. Accounts, sessions and keys of one side are worth nothing on another, and the server never opens a connection into the plant network by itself.
- **Routes** from office to plant or back, each with its own rules: allowed files, size, who hands in, who approves, who collects.
- **Hand in** in the browser: large files are uploaded in pieces and go on where they stopped. From then on the contents are fixed.
- **Approve** with everything for the decision on one page, also what could *not* be checked. Nobody approves their own files unless a route allows it. Deputies, exceptions with a reason, and an emergency release that replaces the approval but never the check.
- **Mails** to those who have to do something or are waiting for it, at most one per person and event, with a link to the right side.
- **Collect** in the browser, or as a signed package for a USB drive that `windfang verify` checks without a server.
- **How it really got through** stands everywhere in the same words: in mails, on the page *Collect*, on the slip and in `windfang verify`. “Checked and approved” only appears where both are true. After an exception, an emergency release or without an approval it says so and names the files that could not be checked.
- **A picture** says where a shipment is: a house in cross-section with two doors, never both open.

### Checking files

- **Names, real types, archives, documents and programs:** misleading names, contents that do not match the ending, hidden parts in archives, macros, active contents, external links and changed signatures. Archives are looked through without unpacking them into folders. What two programs could read in two ways is blocked, and what the check does not know counts as *not checked*.
- **Virus scanners** through ClamAV, ICAP or a program of your own; Microsoft Defender is experimental. A scanner has to prove regularly that it finds something, also at the end of the largest file. [Details](docs/scanners.md)
- **Scanners see what is inside,** not only the packaging: they get the whole file and each part the check unpacks from archives and documents. ClamAV alone overlooks some ways of packing. [Which ones](docs/scanners.md#what-clamav-keeps-quiet-about)
- **Large files take turns at the scanner:** from 100 MB on one after the other, smaller ones beside them, so that ClamAV does not run out of memory.
- **In doubt, nothing passes:** no answer, an unknown answer or old signatures mean *not checked*. After new signatures, waiting files are checked again, first those somebody wants to collect. If something is found in files that have already been collected, everybody involved gets a mail.

### By itself

- `windfang send` and `windfang fetch` for scheduled transfers from both sides, over interruptions and with checksums, and a [guide for SFTP](docs/automation.md#sftp-with-openssh) with the OpenSSH of the operating system.
- `windfang status` for monitoring, `windfang scanner test` for the scanners.

### Evidence and operation

- **Evidence** for a period or a single shipment, to print and sign, as CSV and XLSX, and an audit log that shows changed and removed entries.
- **Encrypted vault:** every file has its own key; contents are deleted after days you choose, evidence stays. If the drive with the vault is not connected, shipments wait and nothing is deleted.
- **Sign-in** with accounts on the server, Active Directory, LDAP, Microsoft Entra ID or OpenID Connect, chosen for each side; keys for programs.
- **Installation** as MSI for Windows, deb and rpm for Linux, archive or container ([step by step](docs/installation.md#install)). HTTPS with a certificate authority of the server's own, valid only for the names you enter, or with your own certificate.
- Daily backup, alerts by mail and webhook, health checks, Prometheus metrics and a complete API.
- Interface in English, German, Spanish, French and Chinese, light and dark.

### Good to know

- Nobody outside has tested the security of Windfang yet, it has not been tried in a real plant, and the files are not code-signed. Please begin with one route and files that can wait.
- A real ClamAV 1.4.7 was tested. ICAP and Microsoft Defender were tested against replicas only.
- ClamAV checks nothing above 2 GB; such files are held.
- The complete list is in [Limitations](docs/limitations.md).

[Unreleased]: https://github.com/ict-baden/windfang/compare/v1.0.0...HEAD
[1.0.0]: https://github.com/ict-baden/windfang/releases/tag/v1.0.0
