# Limitations

What is missing or different than you might expect. Windfang stands at a sensitive place, so this list is long on purpose.

## Not verified

- **No independent security test.** Nobody outside has tried to break in yet (penetration test).
- **Not tried in a real plant.** So far Windfang has only run on test systems.
- **Windows** gets less practice than Linux. All tests and the installer run there automatically before every release, but nobody has worked with Windfang on a Windows Server for a longer time yet.
- **Not code-signed.** Windows may ask before the first start. The deb and rpm packages carry no signature of their own. [How to check a download](installation.md#check-a-download)
- **Virus scanners:** only ClamAV 1.4.7 on Linux was tested as a real program. ICAP is built from RFC 3507 and was tested against a strict replica, not with the product of any manufacturer. **Microsoft Defender is experimental** and has not run on a real Windows Server; it is not known whether the account of the service may use it. What exactly was tested: [scanners.md](scanners.md#what-has-been-tested)
- **Sign-in services** were tested against test servers of our own that speak LDAP and OpenID Connect, not against every product. *Test* and *Try sign-in* show at once whether yours works.
- **Archives of engineering tools** (TIA Portal, CODESYS, Rockwell and others) were not available to us. The strict check of ZIP files was tried with common packers, NuGet and Java archives. If a proper project is blocked, please [tell us](../SUPPORT.md), without sending the file.
- **Spanish, French and Chinese** have not been read by native speakers.

## What Windfang does not do

- **It cannot prove that a file is harmless.** It reports what its rules and your scanners find. A scanner finds what it knows.
- **No scanner is included,** and without one that passes its tests nothing is released.
- **No disarming of files** (CDR), no sandbox, no data loss prevention.
- **No approval in several stages**, no freely drawn workflows, no guests from outside, no kiosk for USB drives.
- **No import of signed packages** into a second server yet; `windfang verify` checks them. It is planned for 1.1 with the same format.
- **No folders watched by the server,** no SFTP of its own. [`send` and `fetch`](automation.md) and the OpenSSH of the operating system do that.
- **It replaces neither a firewall nor a data diode.** Whoever takes over the server can reach both sides as far as the [firewall](installation.md#firewall) lets it.

## Checking files

- **ClamAV checks nothing above 2 GB.** Such files are held, unless another required scanner can handle them, and they can never pass without a person. The limits ClamAV keeps quiet about are described in [scanners.md](scanners.md#what-clamav-keeps-quiet-about).
- **What scanners get to see:** the whole file and everything the file check takes out of it. Not taken out, so only as visible as the scanner makes it: Base64 in JSON, CSV and plain text and in the text of web pages, pictures and fonts inside PDF files, installers inside MSI packages, and comments and extra fields of archives. No ordinary program unpacks these by itself, but a program made for it could.
- **Archives take longer:** because of this, checking them can take about twice as long as a scan of the file alone.
- **Large files take turns:** a scanner gets files from 100 MB on one after the other, because ClamAV keeps large archives in memory. Several large ones therefore take longer; smaller files are checked beside them. Several servers do not know of each other here.
- **Projects of controllers:** the container is recognised, the contents are not judged. A manipulated project can use weaknesses of the engineering tool that opens it, or simply contain a wrong program.
- **RAR, CAB and ISO** are recognised but not opened, so they count as not checked. The same goes for everything encrypted and for unknown types. A person can pass them on with a reason if the route allows that.
- **Scripts** (`.ps1`, `.bat`, `.vbs` and others) cannot be chosen as a type of their own. They are blocked, except on a route that takes everything the check knows *and* allows programs; there they pass with a remark, like programs.
- **Programs that carry a ZIP file inside**, such as self-extracting installers, and **saved e-mails** (`.eml`, `.mbox`) are always held, even where programs are allowed: nobody looks inside.
- **7z files** are held if they use a method the check cannot read, for example Deflate64. Files without the usual entries about their parts, which 7-Zip itself does not write, can be held or blocked by mistake.
- **Old PowerPoint files** (`.ppt`) are never checked for macros completely.
- **Office documents** are read according to the public descriptions of the formats. We tried this with files from LibreOffice and with rebuilt ones, not with Microsoft Office itself. A part whose type the check does not know holds the document, and so does an unknown stream in an old `.doc` or `.xls`, or an old Word file whose text cannot be put together. In `.xlsb` only macro sheets, macros and links to other programs are looked for; the cells are not read.
- **Office documents saved as XML** (Word 2003, Excel 2003, *Word XML*, flat OpenDocument) always get a remark, because a double-click opens them in Office. Visio 2003 drawings as XML are held.
- **Other OpenDocument files** (databases, formulas, charts, and files from StarOffice and OpenOffice 1) are searched for macros, but the rest is not known, so they are always held.
- **PDF:** the table of contents of the file has to match what is in it. Damaged files that a viewer repairs silently therefore count as not checked. The same goes for packed objects with LZW or an unusual predictor.
- **Web pages** are blocked as soon as they contain scripts, frames or embedded objects, and that is true for most pages saved from the internet. XHTML must be well-formed.
- **TAR files** with extra attributes the check does not know count as not checked, and sparse files are blocked.
- **Very long paths:** an entry with a path of more than 1024 characters or 64 folders blocks the archive.
- **GZ files with several parts**, as `bgzip` writes them, are blocked, because data behind the end of an archive is a well-known hiding place.
- **Signatures** are checked for Windows programs (EXE, DLL, SYS), not for MSI packages. *Signed* means where a file comes from and that it is unchanged, not that it is harmless. Without internet access, revoked certificates are not noticed.
- **On Linux** the root certificates of Microsoft are missing in the system. Correctly signed programs from Microsoft therefore appear as *publisher not known here* until you enter their certificate at the route.
- **The process that opens foreign files** gets no keys, no paths and no settings, and its memory and time are limited. But it runs under the same account as the server and is not a full sandbox.
- **If the check of a file itself fails** because of time, memory, missing disk space or a crash, the shipment is held for a technical reason. The server tries again, at last every six hours, and nobody can override that. A longer time limit on the route often helps; otherwise the sender recalls the shipment. After three failures in a row because of time or memory the file counts as *not checked* instead: then a person can pass it on with a reason if the route allows that, and the server stops trying.
- **Room for unpacking:** all checks together get up to 8 GB, on large disks up to half of what is free, and only as long as 1 GB stays free. If there is too little room at the moment, the file waits. A single part that needs more than that counts as *not checked*, and the server does not try again. [A disk of its own](installation.md#a-disk-for-unpacking) for `inspectionFolder` helps.
- **Waiting files** are taken in turn, one sender after the other. A single very slow file still occupies its place until its time limit is reached.
- **After new signatures** everything that lies ready is checked again and cannot be collected until then. What somebody asks for goes to the front, but it does not interrupt what is being checked at that moment.
- **Scanners on the command line and Defender** need the file unencrypted on the disk for the time of the check. Under Windows, older scanners cannot open it if the data folder has a very long path (more than about 215 characters). The result is then *not checked*, without a message of its own about the path.

## Shipments and approval

- **A shipment** holds at most 200 files and no two whose names differ only in upper and lower case, because Windows could not store them next to each other. `send` makes several shipments out of a larger folder; in the browser you divide it yourself.
- **Four eyes and API keys:** if somebody hands in with an API key they know and then approves as a person, Windfang cannot tell that it was the same one. The same goes for somebody who may put files into a folder that `send` empties. Give keys to programs, not to people who approve.
- **Withdrawing is not deleting at once.** The contents of a withdrawn shipment stay for the days in the settings (7 by default), encrypted and out of reach for everybody. There is no button that deletes them immediately.
- **A later finding** warns everybody who has begun to collect from the shipment, even if the file in question was not among what they got. If a blocked shipment is checked again and the finding is confirmed, they are warned once more.
- **A later finding after `fetch`:** Windfang does not know who works with files that a program has collected. The mail then goes to everybody who may collect on the route.
- **A later check** can notice something in a shipment that was released without a person. If it still lies ready, it waits for an approval again. If it has been collected already, it stays *collected*, but cannot be collected a second time, and the pages say that it has been judged differently since; hand it in again if somebody needs it.
- **An exception** is for the files somebody decided about and for what the check said about them. If a later check says anything new about a file, the shipment is held again and needs a new decision, also if it was already ready. A scanner that is not required may fail and come back without holding anything; but if it then objects to a file for the first time, for example because it is encrypted, that is new. If it has been collected already, it stays *collected*, but cannot be collected a second time.
- **Every new check counts for the approval,** also with the same result. If one ends while you are reading, you are asked to look again.
- **A download that is running** ends when something is found, the shipment is held or recalled, a new check says something the release does not cover, or the account is locked or loses the right. The server looks before every file and every 64 MB; what has left by then has left. Signing out, a new password or a deleted API key only stop the next download, not the one that is running.
- **The slip inside a signed package** is in the default language of the server, not in that of the person who collects.

## Operation

- **Announced uploads** reserve room. One sender can reserve at most three quarters of what is free, so a single file larger than that is refused although it would just fit. An upload that stands still for an hour loses its reservation and continues only if there is still room.
- **One server.** There is no high availability. SQLite is for exactly one server; a second one on the same data folder refuses to start. Several servers need PostgreSQL, the same master key, the same vault folder and the same folder `zertifikate`. We have not tried that with shipments: every server tests the scanners itself, and the page shows the result that came last.
- **A wrong clock:** if the clock of the server was ahead for a while, Windfang ignores what it noted about scanners in that time, and everybody who signed in then has to sign in again. A release or a time limit given in that time keeps the wrong date and can run out as soon as the clock is right.
- **Backups do not contain the vault.** After a loss open shipments have to be handed in again, and an administrator has to give up the old vault first. See [backup.md](backup.md#the-vault-is-missing).
- **A missing vault stops everything on the way,** but the time limits of shipments go on. A shipment that expires in the meantime does not come back with the drive.
- **Memory** grows with the number of uploads at the same time. In our test, 16 at once took between 600 and 950 MB; afterwards we changed the share for uploads and did not measure again. It is now 128 MB for the office and 128 MB for the plant. A single upload of 10 GB stayed below 300 MB.
- **Very slow uploads:** one account gets at most half of its side's share, so it cannot stop the others. Several accounts together that send as slowly as is just allowed can still make the uploads of their own side wait, but not those of the other side. A piece of 16 MB has to arrive within about ten minutes (some 30 KB per second).
- **Deleted keys** can remain for about an hour in the write-ahead log of SQLite, and in older backups, encrypted with the master key. PostgreSQL decides itself when it overwrites deleted rows.
- **PostgreSQL** is tested with version 18.
- **Linux** needs glibc 2.28 or newer; tested on Debian 13, Ubuntu 24.04, Fedora 45 and CentOS Stream 10. Alpine Linux (musl) does not work.
- **No package source:** there is no apt or dnf repository. An update means installing the newer file.
- **The console speaks German.** Results and errors of the commands are not translated yet; exit codes and `status --json` do not depend on the language.
- **Updates:** permissions that are new in a version are given automatically to the administrator role only. Other roles, including the built-in ones, have to be extended by hand.
- **Order of names:** SQLite sorts names by code point, so “Ä” comes after “Z”. PostgreSQL uses the collation of the database.
- **Unencrypted access** to the administration from other computers is possible if you configure it. The interface then shows a permanent warning. Office and plant refuse it.
- **The certificate authority cannot be replaced** in the browser, and it is valid only for the names it was created with. Another name takes a new authority on every computer. [Why](installation.md#another-name-later)

## Evidence

- **Whoever has the database *and* the master key can forge the record.** The chain of the audit log shows changed, missing and removed entries, and its end is sealed with the master key; somebody who can only write to the database cannot shorten or recalculate it unnoticed. If that is not enough for you, note the last number and its check value outside the server (they appear when the log is verified and in the server log at every start) or export the log regularly.
- **“Sent completely” is not “arrived”.** A browser cannot confirm that a file was stored. Only `fetch` does.

## Sign-in

- **Wrong passwords** make the address wait, not the account. An attacker with many addresses gets the configured number of attempts from each of them; choose the password rules accordingly.
- **LDAP:** Windfang brings its own client. Sign-in with Kerberos or NTLM (single sign-on), references to other servers (referrals) and client certificates are not supported. In a forest with several domains, create one sign-in service per domain.
- **OpenID Connect:** there is no synchronisation and no sign-out triggered by the provider. If somebody is locked there, existing sessions here end after the times in the settings.
- **Confirming once more who one is**, for an emergency release, needs a provider that reports the time of the sign-in (`auth_time`) and honours `prompt=login`. Tested against a replica, not with Entra ID or Keycloak.
