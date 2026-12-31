# The signed package

Instead of single files, a shipment can be collected as **one signed package**, for example to carry it on a USB stick to a machine without a network. The package is an ordinary ZIP file. Any computer can open it, and `windfang verify` checks it completely without a server, a database or an internet connection.

A valid signature means: this server gave out exactly these files, after its checks and with these decisions. It does not mean that the files are harmless.

Contents: [Checking a package](#checking-a-package) · [The fingerprint](#the-fingerprint) · [What is inside](#what-is-inside) · [windfang.json](#windfangjson) · [The signature](#the-signature) · [The ZIP, byte by byte](#the-zip-byte-by-byte) · [How a reader has to check](#how-a-reader-has-to-check) · [Versions](#versions)

## Checking a package

```bash
windfang verify W-2041.windfang.zip
```

The options are described in [command-line.md](command-line.md). The check needs no Windfang server, only the program.

Unpacking the ZIP with another program does **not** check the signature. Check first, then unpack.

| Error | Meaning |
|---|---|
| `WFG-6001` | The signature is wrong, or `windfang.json` was changed. |
| `WFG-6002` | Not a package from Windfang, or one from a newer version. |
| `WFG-6003` | The package ends too early, for example because copying was interrupted. `missing` names what is not there. |
| `WFG-6004` | A file is damaged or was changed. `file` names it. |
| `WFG-6005` | The package is intact, but another server signed it. |
| `WFG-6006` | Something outside of the files was changed: headers, directory, or data was appended. |

## The fingerprint

Everybody can create a key and sign with it. A signature is therefore only worth something if you know **whose** key it is. Windfang shows the key as a fingerprint of eight groups of five digits:

```
11393 41329 90867 08402 26821 66193 29491 55796
```

Compare it once with the server, by a way that does not lead through the package: by phone, or on a printed slip. The server shows its fingerprint at the bottom of every slip and at `GET /api/v1/package/identity`. The name of the server and the page `slip.html` in the package prove nothing.

The key is created when it is needed for the first time and stays the same. It is stored encrypted in the database and is part of a backup; without the master key of the server it cannot be used. A new installation has a new key.

## What is inside

| Entry | Content |
|---|---|
| `windfang.json` | who, what, where to, how it was checked, who decided, and size and checksums of everything that follows |
| `windfang.sig` | signature over exactly the bytes of `windfang.json`, 384 bytes |
| `slip.html` | the slip as a page to read and print, without scripts and without links to anywhere. It says whether everything could be checked and whether somebody approved; that follows from `decisions` and the `verdict` of the files. |
| `files/<position>/<name>` | the files, unchanged. The position is the one in the shipment and keeps equal names apart. |

The entries always come in this order. A name that is not an ordinary file name on every system (reserved names such as `CON`, control characters, slashes …) is replaced by `file` in the path; the original name is then only text in `windfang.json`. The checks of a route block such names anyway.

## windfang.json

UTF-8, one JSON object. Times are ISO 8601 in UTC with milliseconds, checksums lower-case hexadecimal.

| Field | Content |
|---|---|
| `format`, `version` | `windfang-package`, `1` |
| `createdAt` | when the package was given out |
| `server` | `name`, `fingerprint`, `publicKey` (PEM, SubjectPublicKeyInfo) |
| `shipment` | `id`, `number`, `subject`, `purpose`, `route` (`id`, `name`, `from`, `to` as `office` or `plant`), `sender`, `submittedAt`, `manifestSha256` |
| `collectedBy` | who collected the package |
| `slip` | `path`, `size`, `sha256`, `crc32` |
| `files[]` | `position`, `path`, `name`, `size`, `sha256`, `crc32`, `vendorSha256`, `typeId`, `verdict` (`allowed`, `notice`, `unchecked`), `check` |
| `files[].check` | last check: `finishedAt`, `rulesVersion`, `complete`, `findings[]` (`id`, `verdict`, `path`, `values`), `scans[]` (`scanner`, `outcome`, `threat`, `reason`, `engine`, `signaturesAt`) |
| `decisions[]` | `at`, `person`, `onBehalfOf`, `kind` (`approved`, `exception`, `emergency`, `acknowledged`, `declined`), `reason`, `own` |

People and programs are objects with `id`, `name` and `kind` (`user`, `apiClient`, `system`). An `approved` by `system` means that the route does not ask for an approval when nothing was noticed. `own` marks a decision about the person's own shipment, which only some routes allow.

`manifestSha256` is what check and approval refer to: the SHA-256 of this JSON without white space, built from the other fields.

```json
{"format":1,"route":"<route.id>","sender":"<sender.kind>:<sender.id>","subject":"…","purpose":"…","files":[{"name":"…","size":5,"sha256":"…"}]}
```

A package contains names of people. Treat it like any other document with personal data.

## The signature

RSA with 3072 bits, RSASSA-PSS with SHA-256, MGF1 with SHA-256 and a salt of 32 bytes. `windfang.sig` holds the 384 bytes of the signature and nothing else.

The signature can be checked with OpenSSL and Python alone. This covers `windfang.json`; compare the files with the checksums in it yourself:

```bash
unzip W-2041.windfang.zip -d package && cd package
python3 -c "import json; print(json.load(open('windfang.json'))['server']['publicKey'])" > key.pem
openssl dgst -sha256 -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:32 -verify key.pem -signature windfang.sig windfang.json
sha256sum files/*/*
```

The fingerprint is calculated from the public key in DER form (SubjectPublicKeyInfo): take its SHA-512, split the first 40 bytes into eight groups of five, read each as a big-endian number and write the remainder of a division by 100,000 with five digits.

## The ZIP, byte by byte

The ZIP follows completely from `windfang.json` and the signature. For one `windfang.json` there is exactly one correct sequence of bytes.

- Entries follow each other without gaps, starting at byte 0. Nothing comes before the first and nothing after the end record.
- Every entry is stored without compression (method 0), with flags `0x0800` (names in UTF-8) and version 20. The local header contains the real size and CRC-32; there are no data descriptors.
- The time of every entry is `createdAt` in UTC, rounded down to two seconds.
- Entries of 4,294,967,295 bytes or more have version 45, `0xFFFFFFFF` in both size fields and a ZIP64 field (`0x0001`) with both sizes. In the directory, an offset from that value on is given the same way, behind the sizes.
- The directory lists the entries in the same order, *made by* 45, all other fields zero, no comments. The ZIP64 end record and its locator are present only if the directory starts at or beyond 4,294,967,295 or there are 65,535 entries or more.

## How a reader has to check

1. Read `windfang.json` (at most 32 MiB) and `windfang.sig` from the start of the file. Up to here nothing is trusted.
2. Check format and version, then the signature with the key from `windfang.json`. The key must have 3072 bits.
3. Calculate the fingerprint from the key. It must be the one in `windfang.json` and the one you expect.
4. Read `windfang.json` strictly: no unknown, missing or repeated fields; positions rise; every path is `files/<position>/<name>`; `manifestSha256` is right.
5. Calculate every header from it and compare it byte by byte with the package. Compare size, SHA-256 and CRC-32 of every file.
6. Compare directory and end record the same way. Nothing may follow.

Never take sizes, names or positions from the ZIP itself, and never create files under names from a package that did not pass every step. In Windfang this is `PackageReader.VerifyAsync` in `src/Windfang.Core/Package`; it reads the package once from start to end and writes nothing.

## Versions

This page describes version 1. Every change, even a new field, gets a new version number. A program refuses versions it does not know with `WFG-6002` instead of guessing.
