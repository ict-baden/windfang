# Changelog

All notable changes to Windfang are documented here. Format: [Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions: [SemVer](https://semver.org/).

## [Unreleased]

### Changed

- **Mails, the page *Collect*, the shipment, the slip and `windfang verify` say how a shipment really got through,** in the same words everywhere. “Checked and approved” only appears where both are true; after an exception, an emergency release or without an approval it says so and names the files that could not be checked.
- `windfang send` makes several shipments out of a folder with more than 200 files, with more than the route allows in one shipment, or with names that differ only in upper and lower case. Before, such a folder was never handed in. A single file that is too large for the route stays where it is and is named; the others are handed in, and the command ends with 1.
- `windfang fetch` treats a shipment as done if its folder or package is already there with the same contents, for example after a backup was restored.
- **Large files take turns at the scanner:** from 100 MB on one after the other, smaller ones beside them. Two large archives at once could take all the memory of ClamAV.
- **The example for ClamAV** plans 6 GB instead of 4, starts again by itself if `clamd` ends, and fetches the signatures in a container of its own. If you use it, take over the new Compose file.
- `/health/ready` answers 503 when the disk with the data folder is full.
- If something is found in files that an API access has collected, everybody who may collect on the route gets the mail.

### Fixed

- **Scanners now see what is inside an archive or document, not only its packaging.** ClamAV 1.4.7 answered `OK` to the EICAR test file in small ZIP files with ZIP64 sizes, in 7z files with BZip2, Deflate or newer filters, in some TAR and GZ files and in others, and Windfang let them pass. Every scanner now gets each unpacked part as well as the whole file. Archives and documents take up to about twice as long for it. [Which ways of packing](docs/scanners.md#what-clamav-keeps-quiet-about)
- **A vault on a drive that is not connected no longer counts as lost.** After a restore, an empty mount point made the server destroy the keys of all files. The vault now carries an identifier that matches the database. If it is missing, nothing is deleted, shipments wait, and the log, a notice and `windfang status` say what to do. An administrator can [give up a vault that is really lost](docs/backup.md#the-vault-is-missing).
- **Whoever has collected some of the files is always warned about a later finding,** also if the shipment waited for an approval or was held in between. Before, only the sender got a mail then, and there was no critical event.
- **What somebody wants to collect is checked first after new signatures.** It used to wait behind everything else that was being renewed. What lies ready is now renewed before what has been collected already.
- If new signatures arrived while an archive was being checked, the old ones could count as the newest for up to a minute. The archive could be collected in that time, and others were checked twice.
- Checks wait while the vault is not connected and go on as soon as it is back. Before, each attempt counted as a failure, and the next one could be six hours away.
- A collected shipment no longer says “passed on with an exception” if a later check could not check another file, about which nobody has decided.
- Mails and webhooks no longer contain a broken link while the addresses of office and plant have not been entered (Linux).
- **After the clock of the server had been ahead for a while,** Windfang believed what it had noted about a scanner in that time until that date came: a missing scanner looked ready, a healthy one stayed blocked, and a shipment could leave without the check with new signatures. Such notes no longer count. For the same reason sessions from that time end, and an emergency release from that time can be acknowledged.
- A full disk is called that (`WFG-1022`) instead of “the database cannot be reached”, and `WFG-3001` says that the reserve is already taken off.
- `windfang fetch` leaves no folder with empty files behind when the server refuses a shipment.
- Whoever may not manage an account because of its side is told so, and the list of roles shows on how many routes a role has rights instead of “0”.
- Commands explain errors in a sentence instead of showing internal names.
- The demo with a folder of your own says that the data stays there.
- The guides now say what happens to approvals and numbers after a restore, that withdrawn files are deleted only after some days, and where four eyes end when a program hands in.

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
- **A picture** says where a shipment is: a house in cross-section with two doors, never both open.

### Checking files

- **Names, real types, archives, documents and programs:** misleading names, contents that do not match the ending, hidden parts in archives, macros, active contents, external links and changed signatures. Archives are looked through without unpacking them into folders. What two programs could read in two ways is blocked, and what the check does not know counts as *not checked*.
- **Virus scanners** through ClamAV, ICAP or a program of your own; Microsoft Defender is experimental. A scanner has to prove regularly that it finds something, also at the end of the largest file. [Details](docs/scanners.md)
- **In doubt, nothing passes:** no answer, an unknown answer or old signatures mean *not checked*. After new signatures, waiting files are checked again.

### By itself

- `windfang send` and `windfang fetch` for scheduled transfers from both sides, over interruptions and with checksums, and a [guide for SFTP](docs/automation.md#sftp-with-openssh) with the OpenSSH of the operating system.
- `windfang status` for monitoring, `windfang scanner test` for the scanners.

### Evidence and operation

- **Evidence** for a period or a single shipment, to print and sign, as CSV and XLSX, and an audit log that shows changed and removed entries.
- **Encrypted vault:** every file has its own key; contents are deleted after days you choose, evidence stays.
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
