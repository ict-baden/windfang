# Security

## Reporting a vulnerability

Please **do not open a public issue**. Report vulnerabilities privately:

- on GitHub: [private vulnerability report](https://github.com/ict-baden/windfang/security/advisories/new)
- without a GitHub account: by email to [security@ict-baden.de](mailto:security@ict-baden.de) (policy: <https://ict-baden.de/en/security/>)

It helps to know the affected version, the steps to reproduce and the possible impact. If a file is needed to reproduce it, please do not send it unasked; describe how to make it.

Especially welcome: ways to get a file out without a release, from one side to the other without the right, or past a check that should have held it.

## What to expect

| Step | Time |
|---|---|
| Acknowledgement | 3 business days |
| Assessment | 10 business days |
| Fix | as soon as possible, depending on severity |

We publish fixed vulnerabilities as a GitHub security advisory and credit you as the finder if you wish.

## Supported versions

Security fixes are provided for the **latest released version**. Customers with a support contract also receive them for the previous major version until twelve months after its successor appears, and get security information in advance.

## Security design

Office, plant and administration are separate addresses, and files leave only through one gate, see [README](README.md#security) and [Three addresses](docs/installation.md#three-addresses). The rules behind it are in [ARCHITEKTUR.md](ARCHITEKTUR.md) (sections 4, 5, 6 and 13, in German). What we know to be missing is in [Limitations](docs/limitations.md).

There has been **no independent security test** so far.
