# Virus scanners

Windfang does not contain a virus scanner. It talks to one that you install, and it lets a file pass only if **every** required scanner says explicitly that it found nothing. No answer, a late answer, an answer it does not know, old signatures: all of these mean *not checked*, never *clean*.

Even *clean* only means that this scanner found nothing with its signatures of that day.

Contents: [Which one?](#which-one) · [ClamAV](#clamav) · [Signatures without internet](#signatures-without-internet) · [ICAP](#icap) · [Command line](#command-line) · [Microsoft Defender](#microsoft-defender-experimental) · [How Windfang tests a scanner](#how-windfang-tests-a-scanner) · [Settings](#settings) · [Reasons and warnings](#reasons-and-warnings) · [What has been tested](#what-has-been-tested)

## Which one?

| | Use it if | Largest file |
|---|---|---|
| **ClamAV** (`clamd`) | you have no scanner for this purpose yet. Free, runs on the same server, next to it or in a container. | 2000 MB |
| **ICAP** | you already run a scanner with an ICAP server | what the scanner proves, up to 64 GB |
| **Command line** | your scanner has a program that returns different exit codes for *clean* and *found* | as above |
| **Microsoft Defender** | experimental, see [below](#microsoft-defender-experimental) | as above |

You can require several. Files larger than the limit of a required scanner are held, because nobody checked them.

## ClamAV

ClamAV must be told to report what it did **not** check. With its default settings it answers `OK` for archives that are nested too deeply, contain too many files or unpack to too much. Windfang notices this and does not accept such a scanner. The settings that work are in [`packaging/clamav/clamd.conf`](../packaging/clamav/clamd.conf):

| Setting | Why |
|---|---|
| `AlertExceedsMax yes` | reports reached limits instead of `OK`. **Required.** |
| `AlertEncrypted yes` | reports encrypted archives and documents, which nobody can look into |
| `StreamMaxLength 2000M`, `MaxFileSize 2000M` | the largest file. Both must be at least as large as the limit in Windfang. ClamAV cannot check more than 2 GB. |
| `MaxScanSize 12000M` | counts the file *and* everything unpacked from it. If it is not well above `MaxFileSize`, the end of large archives is not checked. |
| `MaxScanTime 600000` | 10 minutes. Keep it below the time limit in Windfang (15 minutes). |

`clamd` has **no sign-in and no encryption**. Whoever reaches its port can use it, reload it and stop it. Use the Unix socket, `127.0.0.1` or a network with nobody else in it.

### Memory

**Plan 6 GB of memory for ClamAV.** Measured with version 1.4.7:

| | |
|---|---|
| at rest, with all signatures | 1 GB |
| one ZIP file of 1.8 GB, packed without compression | 2.1 GB more |
| new signatures, loaded beside the old ones | about 1 GB more, for a short time |
| all of it at once, with three files of 99 MB | 4.0 GB |

If the memory is too small, the operating system ends `clamd`. Nothing passes then: Windfang holds the shipments and tries again when the scanner is back.

So that memory does not grow with every large file, Windfang gives a scanner **files from 100 MB on one after the other**. Smaller ones are checked beside them and do not wait. This counts for each server: if several servers or other programs use the same `clamd`, each of them can send a large file at the same time.

ClamAV also needs space in its temporary folder for the files that are checked at the same time, including what is unpacked from them. A file of 2000 MB took between one and three minutes on our computer.

### Container

[`packaging/clamav/compose.clamav.yaml`](../packaging/clamav/compose.clamav.yaml) adds the official image to the Compose file of Windfang:

```bash
docker compose -f packaging/compose.yaml -f packaging/clamav/compose.clamav.yaml up -d
```

Then add a scanner *ClamAV* with the address `tcp://clamav:3310`. ClamAV and Windfang share an internal network without any other way out. New signatures are fetched by a container of its own, `clamav-updates`.

`clamd` is the main process of its container, so the container starts again when `clamd` ends. With the start script of the image it would seem to go on running, and nobody would check anything.

With Podman and without Compose, for Windfang on the same computer:

```bash
podman volume create clamav-signatures
podman run --rm -v clamav-signatures:/var/lib/clamav docker.io/clamav/clamav:1.4 freshclam --stdout
podman run -d --name clamav --restart unless-stopped --memory 6g -p 127.0.0.1:3310:3310 \
  -v clamav-signatures:/var/lib/clamav \
  -v ./packaging/clamav/clamd.conf:/etc/clamav/clamd.conf:ro,Z \
  docker.io/clamav/clamav:1.4 clamd --foreground
podman run -d --name clamav-updates --restart unless-stopped --no-healthcheck \
  -v clamav-signatures:/var/lib/clamav \
  docker.io/clamav/clamav:1.4 freshclam --daemon --foreground --stdout --checks=4
```

Do not skip the second line. Otherwise `clamd` starts with the old signatures from the image, and Windfang shows *signatures too old* until the new ones have arrived.

### Debian and Ubuntu

```bash
sudo apt install clamav-daemon clamav-freshclam
```

1. Set the values of the table above in `/etc/clamav/clamd.conf`. Change the lines that are there, and keep `LocalSocket` and `User` as the package set them.
2. Let the service of Windfang use the socket: `sudo systemctl edit ictbaden-windfang`, and enter

   ```ini
   [Service]
   SupplementaryGroups=clamav
   ```
3. `sudo systemctl restart clamav-daemon ictbaden-windfang`
4. Add a scanner *ClamAV*. The address is the value of `LocalSocket` with `unix:` in front, normally `unix:/run/clamav/clamd.ctl`.

`clamd` does not start before the first signatures are there: `systemctl status clamav-freshclam`.

So that `clamd` comes back by itself if it ends, enter `Restart=on-failure` under `[Service]` with `sudo systemctl edit clamav-daemon`.

### Fedora, and Red Hat and its relatives with EPEL

```bash
sudo dnf install clamd clamav-freshclam
```

1. Set the values of the table above in `/etc/clamd.d/scan.conf` and make sure that `LocalSocket /run/clamd.scan/clamd.sock` is active.
2. The folder of the socket belongs to the group `virusgroup`: `sudo systemctl edit ictbaden-windfang`, and enter

   ```ini
   [Service]
   SupplementaryGroups=virusgroup
   ```
3. Fetch the signatures once, then start everything:

   ```bash
   sudo freshclam
   sudo systemctl enable --now clamav-freshclam clamd@scan
   sudo systemctl restart ictbaden-windfang
   ```
4. Add a scanner *ClamAV* with the address `unix:/run/clamd.scan/clamd.sock`.

### Windows

1. Install the 64-bit package from [clamav.net](https://www.clamav.net/downloads).
2. In its folder, copy `conf_examples\freshclam.conf.sample` to `freshclam.conf` and `conf_examples\clamd.conf.sample` to `clamd.conf`. Remove the line `Example` in both.
3. In `clamd.conf`, set the values of the table above and also

   ```
   TCPSocket 3310
   TCPAddr 127.0.0.1
   ```
4. In a command prompt that you opened as administrator, in the same folder:

   ```
   freshclam
   freshclam --install-service
   clamd --install-service
   ```
   Then start both services in *Services*.
5. Add a scanner *ClamAV* with the address `tcp://127.0.0.1:3310`.

Another virus scanner on the same server can remove the temporary files of ClamAV while it works. Exclude the temporary folder of ClamAV there.

### What ClamAV keeps quiet about

Even with `AlertExceedsMax yes`, ClamAV 1.4.7 answered `OK` in our tests, although it had not looked at everything, for ZIP files

- with an entry that is larger than `MaxFileSize` when unpacked. In TAR, GZ, BZ2, XZ and 7z it does report this.
- with an entry packed with PPMd, Zstandard, XZ or some kinds of LZMA
- whose end is cut off
- that use the long form of the format (ZIP64), however small they are. Programs write it when they do not know the size beforehand, for example 7-Zip when it packs from a pipe.

To find out more, we packed the harmless EICAR test file in 364 ways. To 164 of them ClamAV said `OK`:

| Packed as | ClamAV 1.4.7 about the file |
|---|---|
| ZIP: stored, Deflate, Deflate64, BZip2, sizes behind the data, comments, extra fields, any names, 10,000 entries, five levels | finds it |
| ZIP with ZIP64 sizes in front of the data, a ZIP64 position or a ZIP64 end | **`OK`** |
| ZIP with LZMA, PPMd, Zstandard, XZ | `OK` (LZMA from 7-Zip: finds it) |
| TAR: old, POSIX, PAX, GNU, long names | finds it |
| TAR with a binary length, or with the length only in the PAX attributes | **`OK`** |
| GZ, also with a name, comment, extra field or checksum of its header | finds it |
| GZ with a wrong checksum of its header | **`OK`** |
| 7z with LZMA, LZMA2, PPMd, stored, also with the filters BCJ and ARM | finds it |
| 7z with BZip2 or Deflate, or with the filters BCJ2, ARM64, ARM Thumb, PowerPC, SPARC, IA-64, RISC-V, Delta | **`OK`** |
| Word, old Word, objects in them, attachments in PDF files with the usual filters | finds it |
| the same written as ZIP64, PDF attachments with a predictor | **`OK`** |
| data behind a picture or a program; Base64 in XML and SVG; text in UTF-16 | **`OK`** |

**Windfang therefore gives the scanner what is inside as well.** Its own file check unpacks archives and documents anyway. Every scanner gets the whole file and, in addition, each unpacked part on its own, at every level. How something was packed then no longer matters: in the same 364 ways, nothing got through. Ordinary archives are not held more often than before.

What the file check cannot unpack, it holds, at every level: a ZIP file inside another archive, in a Word document, attached to a PDF file or behind a program is treated like one that arrives alone. The sender can pack it again as an ordinary ZIP file. Only these methods are accepted in ZIP files: stored, Deflate, Deflate64 and BZip2. An entry larger than the smallest limit of the required scanners counts as *not checked*; the rest of the archive is still examined.

What this costs: archives and documents keep the scanner busy for up to about twice as long. Measured: ZIP files with 1.8 GB in one entry 70 seconds more, with 10,000 small files 10 seconds more. Files that contain nothing else take no longer. Scanners that start a program for every file (command line, Defender) get small parts together in one plain ZIP file, built like the one of the limit test. One scanner may work on the parts of one file for 30 minutes altogether; after that the check counts as failed and is repeated.

Where Windfang does not look inside, it says so and holds the file: ZIP archives behind a program (self-extracting files), objects in RTF files, saved e-mails.

Some parts of the analysis have limits of their own that ClamAV never reports, for example `PCREMaxFileSize` (100 MB) and `MaxEmbeddedPE` (40 MB): for larger files it leaves out *some* signatures. Raising them costs time. This is one more reason why *clean* is not a proof.

## Signatures without internet

Windfang warns when signatures are 3 days old and stops accepting the scanner at 7 days. Both can be changed. Somebody has to bring new signatures regularly:

**A computer that reaches both sides**, for example in the office network, runs a mirror:

```bash
pip3 install cvdupdate
cvd config set --dbdir /srv/clamav      # a folder of your web server
cvd update                              # daily, for example with cron
```

The web server has to support range requests; the common ones do. On the ClamAV server, in `freshclam.conf`, instead of `DatabaseMirror`:

```
PrivateMirror http://mirror.example:8000
ScriptedUpdates no
DNSDatabaseInfo no
```

**No connection at all:** fetch `main.cvd`, `daily.cvd` and `bytecode.cvd` with `cvd update` on a computer with internet access, together with the files ending in `.sign` that newer versions of ClamAV use. Carry them over and copy them to the signature folder (`/var/lib/clamav` on Linux) under a temporary name, then rename them, and give them to the user of ClamAV. `clamd` looks for new files every ten minutes. Check in Windfang that the date has changed.

Do not download the files from `database.clamav.net` with a browser or script of your own: the operators block that and ask to use the two tools above.

After new signatures arrive, Windfang checks again what waits for an approval, lies ready or has been collected and is still there, in the background and in this order: first what still waits or lies ready, then what has been collected. New shipments go first. Whoever wants to collect something in the meantime is told that it is being checked, and it goes to the front as well.

If new signatures arrive while an archive is being checked, its result counts for the old ones, and the archive is checked once more.

## ICAP

Address: `icap://scanner.example:1344/service`, or `icaps://…` for an encrypted connection with a certificate that the server trusts (default port 11344). The name of the service is in the manual of your scanner.

Plain ICAP is not encrypted: everybody on the way can read the files and forge the answer *clean*. Use it on the same computer, in a protected network or with `icaps`.

Set up the scanner so that it

- **blocks if it cannot check a file**: timeout, limit reached, encrypted, unknown. Windfang cannot see that a scanner lets something pass because of its own error settings.
- checks files up to the size you enter in Windfang, of every type, including `application/octet-stream`
- does not change files. A file that comes back changed counts as a finding.

Windfang sends each file with `RESPMOD`, always completely and without a preview. *Clean* is only

- `204`, or
- `200` with exactly the same content,

and none of the headers `X-Infection-Found`, `X-Virus-ID`, `X-Virus-Name`, `X-Violations-Found` (other than 0) and `X-Response-Info` (other than `Allowed`).

ICAP does not tell how old the signatures are. Windfang shows a permanent warning, and another one if the identifier of the service has not changed for 7 days since the server started. Monitor the age in the scanner itself.

## Command line

For scanners with a program. Programs can only be entered **in the configuration file on the server**, never in the browser: otherwise an administrator of the web interface could start any program. The browser only shows the names to choose from.

The entries are in `windfang.json` in the data folder; changes take effect after a restart. The example is the program `clamscan` of ClamAV, for files up to 50 MB (enter the same size in the browser). It loads all signatures for every file and is therefore slow; prefer `clamd`.

```json
{
  "scannerCommands": {
    "clamscan": {
      "program": "/usr/bin/clamscan",
      "arguments": ["--no-summary", "--stdout", "--alert-exceeds-max=yes", "--alert-encrypted=yes",
                    "--max-filesize=50M", "--max-scansize=300M", "{file}"],
      "cleanExitCodes": [0],
      "infectedExitCodes": [1],
      "threatPattern": "^.*: (.+) FOUND$",
      "versionArguments": ["--version"]
    }
  }
}
```

| Value | |
|---|---|
| `program` | full path. No `.cmd` or `.bat`. |
| `arguments` | one by one; `{file}` is the file. There is no shell, so quotes, `*`, `%NAME%` and `>` have no special meaning. |
| `cleanExitCodes`, `infectedExitCodes` | every other code is an error, and the file is not checked |
| `threatPattern` | optional regular expression for the name in the output, first group. Without back-references and look-around. |
| `versionArguments` | optional; prints the version. The age of the signatures is read from it if it looks like the one of ClamAV. |
| `signaturePath` | optional file or folder with the signatures; the newest date of change counts as their age |

Without `versionArguments` and `signaturePath`, the age of the signatures is unknown and Windfang shows a permanent warning.

The program gets a file with a random name in the working folder, readable only for the account of Windfang, and runs under that account. During the check the content is on the disk **unencrypted**; afterwards it is deleted. If the file has changed or disappeared, that counts as a finding: probably another virus scanner removed it. Exclude the working folder there, otherwise you do not learn the name of the threat. The program sees only a few general environment variables, none of the settings of Windfang.

## Microsoft Defender (experimental)

Uses `MpCmdRun.exe` of the Defender on the same Windows server, one file at a time and always with `-DisableRemediation`. Built from the documentation of Microsoft and **only tested against a replica**, not on a real Windows. In particular it is not known whether the account of the service is allowed to do this. If the tests below pass on your server, it works there; the warning remains.

Exit code 0 of this program can also mean *found and removed*. Windfang therefore accepts it only if Defender is switched on and the file is still there, unchanged. If another virus scanner is installed, Defender is usually off, and the scanner is not ready.

## How Windfang tests a scanner

A scanner that finds nothing proves nothing. Before a scanner may decide about files, it has to pass four tests: when the server starts, after every change, daily, and when you choose *Test now*. Results are valid for two days and only for the same version of the scanner.

| Test | What is sent | Expected | Proves |
|---|---|---|---|
| **Self-test** | the [EICAR test file](https://www.eicar.org/download-anti-malware-testfile/), which every scanner reports and which does no harm | found | It finds something. |
| **Harmless file** | a short text | clean | It does not simply reject everything. |
| **Limit test** | an uncompressed ZIP file of exactly the largest size, with EICAR as the last entry | found | It reads files of this size to the end. |
| **Overrun test** | EICAR inside 120 nested ZIP files | anything but clean | It admits when it has not looked at everything. |

The last test is there because the limit test alone is not enough: ClamAV with its default settings passes it at 100 MB and still answers `OK` for archives beyond its other limits.

The test files are created in memory while they are sent. Scanners on the command line and Defender need them as a file for a moment. Another virus scanner on the server may report EICAR then.

## Settings

| Setting | Default | |
|---|---|---|
| Largest file | 2000 MB | the size of the limit test. Larger files are not sent and count as not checked. |
| At the same time | 4 | below `MaxThreads` of `clamd`. Always 1 for Defender. Of files from 100 MB on, never more than one, see [Memory](#memory). |
| Time limit per file | 15 minutes | including sending. Longer than the limit in the scanner. |
| Connecting | 10 seconds | also for asking the scanner for its version |
| Standstill while sending | 60 seconds | |
| Warn about old signatures | 3 days | |
| Not ready with old signatures | 7 days | |
| Accept silent limits | off | lets a scanner work that fails *only* the overrun test, with a permanent warning. Never necessary with ClamAV. |

## Reasons and warnings

**The scanner cannot decide at the moment.** Windfang tries again by itself, and nobody can override it.

| Reason | What to do |
|---|---|
| `scanner.unreachable` | Is the service running? Address, permission for the socket, firewall? |
| `scanner.timeout` | overloaded, or the time limit is too short |
| `scanner.disconnected`, `scanner.unexpected-reply`, `scanner.error` | look into the log of the scanner. Often: memory or temporary folder full. |
| `scanner.signatures-stale` | too old: is `freshclam` running, does it reach its server? Restart `clamd` once. |
| `scanner.signatures-unknown` | no believable date: no signatures loaded, `VERSION` switched off in `clamd`, or a wrong clock |
| `scanner.inactive` | Defender is switched off |
| `scanner.not-checked`, `scanner.check-overdue` | the tests have not run yet, or not with this version |
| `scanner.self-test-missed` | does not find EICAR: signatures missing? |
| `scanner.harmless-rejected` | reports everything: wrong service or wrong exit codes |
| `scanner.limit-test-missed` | does not read large files to the end. ClamAV: `MaxFileSize`, `MaxScanSize`. Or enter a smaller largest file in Windfang. |
| `scanner.limits-silent` | ClamAV: `AlertExceedsMax yes` is missing |
| `scanner.work-folder` | working folder missing, full or not writable |
| `scanner.source-failed`, `scanner.failed` | not the scanner: see the log of Windfang. If the drive of the vault is not connected, checks wait for it and a notice says so, see [backup.md](backup.md#the-vault-is-missing). |

**The scanner cannot check this file.** Trying again does not help; a person decides, if the route allows it.

| Reason | |
|---|---|
| `scanner.too-large` | larger than the largest file. In the limit test: `StreamMaxLength` in `clamd` is smaller than the size in Windfang. |
| `scanner.limit-exceeded` | the scanner stopped at one of its limits, for example too deeply nested |
| `scanner.encrypted` | encrypted content |
| `scanner.entry-too-large` | an entry of a ZIP file is larger than the largest file when unpacked |
| `scanner.archive-unreadable` | ZIP file with an unusual method or a damaged directory |
| `scanner.file-damaged` | the scanner calls the file damaged |

**With a finding without a name:** `scanner.content-changed` (the scanner replaced or changed the content), `scanner.file-removed` (the file disappeared during the check).

**Warnings**, the scanner keeps working: `scanner.signatures-aging`, `scanner.signature-age-unknown`, `scanner.signatures-unchanged`, `scanner.silent-limits`, `scanner.experimental`, `scanner.demo`.

## What has been tested

| | |
|---|---|
| ClamAV 1.4.7, official container image, on Linux x64 with Podman, over TCP and over the Unix socket, with our settings | **tested with the real program**: all four tests, files up to 2000 MB, EICAR alone and [packed in 364 ways](#what-clamav-keeps-quiet-about), encrypted ZIP and 7z, exceeded limits, reloading signatures, three archives of 1.8 GB at once with 4 GB of memory |
| the same image with its default settings | tested: is refused, as intended |
| the program `clamscan` 1.4.7 with the entry above | tested with the real program |
| ClamAV 1.5 and other versions | not tested |
| ClamAV from the packages of Debian and Fedora, and on Windows | the steps above follow the documentation and the packages; not tried |
| the Compose file | its steps were tried one by one with Podman, also that the container starts again when `clamd` is ended; not with Docker Compose |
| a mirror for signatures | from the documentation of ClamAV, not tried |
| ICAP | built from RFC 3507 and tested against a strict replica only. **Not tested with the product of any manufacturer.** The four tests show you whether yours works. |
| Microsoft Defender | replica only, not on a real Windows |
| Failures (switched off, hanging, cut off while sending, old signatures, nonsense answers) | tested against replicas |

To repeat the tests with a real ClamAV, start one container with our settings and one with the default settings on `127.0.0.1`, then (it takes some minutes and sends files of up to 2000 MB; with `--logger "console;verbosity=detailed"` it prints the answer to each way of packing):

```bash
WINDFANG_TEST_CLAMD=tcp://127.0.0.1:3310 WINDFANG_TEST_CLAMD_STOCK=tcp://127.0.0.1:3311 \
  dotnet test tests/IctBaden.Inspection.Tests -c Release --filter FullyQualifiedName~RealClamAv
```

The whole way of a shipment, from the queue to its state, with the same container (files up to 2 MB, signatures of any age):

```bash
WINDFANG_TEST_CLAMD=tcp://127.0.0.1:3310 dotnet test tests/Windfang.Tests -c Release --filter FullyQualifiedName~RealClamAvFlow
```

`WINDFANG_TEST_CLAMSCAN` (path of `clamscan`) and `WINDFANG_TEST_WORK` (an existing folder) add the test of the command line. Without these variables the tests are skipped.

For an ICAP server, for example c-icap with ClamAV in a container on `127.0.0.1`, `WINDFANG_TEST_ICAP_MB` is the largest file it is set up for (5 MB if missing):

```bash
WINDFANG_TEST_ICAP=icap://127.0.0.1:1344/service WINDFANG_TEST_ICAP_MB=5 \
  dotnet test tests/IctBaden.Inspection.Tests -c Release --filter FullyQualifiedName~RealIcap
```

We have not run this test against a real server yet.
