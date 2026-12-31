# Command line

One program is both the server and its commands. `windfang --help` shows all of them; this page describes those that are not explained elsewhere: [installation](installation.md), [forgotten password](installation.md#forgotten-password), [backup](backup.md).

| Command | Runs on | For |
|---|---|---|
| `windfang`, `--demo` | server | the server itself |
| [`send`](#windfang-send), [`fetch`](#windfang-fetch) | any computer of the office or the plant | hand in and collect by themselves |
| [`verify`](#windfang-verify) | any computer, also without a network | check a signed package |
| [`status`](#windfang-status), [`scanner test`](#windfang-scanner-test) | server | monitoring |
| `backup`, `restore`, `audit verify`, `admin reset-password`, `certificate`, `service` | server | operation |

The commands for the server work on its data folder directly. Run them there as administrator (Linux: `sudo windfang …`, or `docker exec windfang ./windfang …`), and name the folder with `--data` if it is not the default one. Whoever can do this has every right on the server; what the commands change appears in the audit log as *Konsole*.

`send`, `fetch` and `verify` need neither a data folder nor special rights.

The help is in English. Results and errors are in German at present, apart from the first lines of the demo; scripts should use the exit codes and `status --json`.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Done. `status`: everything is fine. |
| 1 | Failed. The reason is on the error output, with its [code](error-codes.md) if there is one. |
| 2 | Wrong call: unknown command, unknown option or a missing value. |
| 3 | `status` only: something needs attention. |
| 4 | `status` only: serious problem, or the server is not running. |
| 5 | `send --wait` only: held, because something could not be checked. |
| 6 | `send --wait` only: blocked, declined, withdrawn or expired. |

## windfang --demo

```bash
windfang --demo [--language <code>] [--urls <address>] [--office-urls <address>] [--plant-urls <address>] [--data <folder>]
```

Starts a server with a made-up plant and shows the accounts and their password: office at `http://127.0.0.1:9341`, plant at `http://127.0.0.1:9342`, administration at `http://127.0.0.1:9340`. It listens only on this computer, contacts nothing outside, ignores the settings of an installed server and deletes its data at the end (`Ctrl+C`), unless you name a folder with `--data`. The virus scanner is simulated and checks nothing.

`--language` chooses the language of the made-up names and remarks and of the server: `en`, `de`, `es`, `fr` or `zh-Hans`. By default it is the one of the system, or English if it is none of these. The interface itself follows the browser, as always.

## Options of send and fetch

| Option | |
|---|---|
| `--server <url>` | the office or the plant side of the server, for example `https://transfer.example.com:9341`. Plain `http://` works only on the same computer. |
| `--route <name>` | name of the route, upper and lower case do not matter, or its id |
| `--key-file <file>` | file with the key of an API access; otherwise the environment variable `WINDFANG_API_KEY`. Not possible as an argument. |
| `--ca <file>` | certificate of the authority that issued the one of the server (`windfang-ca.crt`). Then only this authority counts. |

How to set them up, with examples for cron, the task scheduler and SFTP: [automation.md](automation.md).

## windfang send

```bash
windfang send <file or folder> --server <url> --route <name> --reason <text>
              [--subject <text>] [--then move|delete] [--wait] [--timeout <minutes>] [--sha256 <checksum>] [--settle <seconds>]
```

| Option | |
|---|---|
| `--reason <text>` | what the files are for. Whoever approves decides by this. |
| `--subject <text>` | title of the shipment; by default the name of the file or folder. A folder with more than 200 files, or with more than the route allows in one shipment, becomes several shipments, numbered (1/3), (2/3) … |
| `--then move` | afterwards move the files into `sent/<number>` next to them |
| `--then delete` | afterwards delete them |
| `--wait` | wait until the shipment is ready, held or refused |
| `--timeout <minutes>` | with `--wait`: at most this long, 60 by default |
| `--sha256 <checksum>` | checksum published by the vendor, for a single file. Spaces, colons and capital letters do not matter. |
| `--settle <seconds>` | a file counts when it has not changed for so long; 5 by default, 0 to 3600 |

## windfang fetch

```bash
windfang fetch --to <folder> --server <url> --route <name>
               [--shipment <number>] [--flat] [--replace] [--package] [--no-mark]
```

| Option | |
|---|---|
| `--to <folder>` | an existing folder. Every shipment gets a folder with its number in it. |
| `--shipment <number>` | only this one, also if it was collected before. If its folder is still there with the same contents, that counts as done. |
| `--flat` | files directly into the folder |
| `--replace` | with `--flat`: overwrite existing files |
| `--package` | the signed package instead of the single files |
| `--no-mark` | Windows: without the mark *from the internet* |

## windfang verify

```bash
windfang verify <package> [--fingerprint <fingerprint>]
```

Checks a signed package from the beginning to the end without unpacking it, and shows the shipment, how it got through (*Durchgang*), the decisions, all files with their SHA-256 and the fingerprint of the server that signed it. With `--fingerprint` it also has to be this server; spaces do not matter. Exit code 0 only if everything is right.

## windfang status

```bash
windfang status [--json]
```

For monitoring systems and scheduled jobs. It reads the database and does not need a running server, but reports 4 if there is none.

| Result | When |
|---|---|
| 0 | none of the following |
| 3 | a warning is shown in the administration, or a scanner that is not required is not ready |
| 4 | the server is not running, a critical notice is shown, or a **required scanner is not ready**: then nothing gets through |

Shipments that are held or blocked do not change the result; that is what Windfang is there for. Notices about the certificates of the server are only known to the running server and do not appear here; look at them in the administration.

```json
{ "state": "critical",
  "server": { "running": true, "version": "1.0.0" },
  "scanners": [ { "name": "ClamAV", "kind": "clamAv", "required": true, "enabled": true, "ready": false,
                  "reason": "…", "engine": "ClamAV 1.4.7",
                  "signaturesAt": "2026-12-22T09:24:11.000Z", "checkedAt": "2026-12-31T08:02:40.000Z" } ],
  "notices": [ { "id": "disk.low", "severity": "warning", "text": "…" } ] }
```

`state` is `ok`, `attention` or `critical`. The texts are English with `--json`. A check for Nagios, Icinga or Checkmk maps 3 to *warning* and 1, 2 and 4 to *critical*.

## windfang scanner test

```bash
windfang scanner test [name]
```

Runs the [four tests](scanners.md#how-windfang-tests-a-scanner) of one scanner, or of all that are switched on, like *Test now* in the administration. It works while the server runs. With large files the limit test takes a minute or longer. The end is 0 only if every tested scanner is ready.
