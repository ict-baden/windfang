# Guidelines

What Windfang helps with, in the words of the usual guidelines. The table is meant for your own documentation.

**It is not a statement of conformity.** Windfang is not certified, and no software makes a plant conform to NIS2, IEC 62443 or IT-Grundschutz. That depends on your organisation, your network and how you use it.

| Guideline | What it is about | What Windfang contributes | What remains yours |
|---|---|---|---|
| BSI IT-Grundschutz, edition 2023, **IND.3.2.A9** | exchanging files for remote maintenance of OT: check for malware, started from the OT side, with a record | check with your scanner before every release; the plant side collects and decides; record with name, time and checksum | scanner with current signatures; rules on who may do what |
| BSI IT-Grundschutz, **IND.1.A16** (increased protection needs) | systems with a check at the interface between networks, in a DMZ | is such a system: checks and holds until somebody releases | the network itself and its firewalls |
| BSI IT-Grundschutz, **OPS.1.1.4.A11** (increased protection needs) | several scan engines for the exchange of data | several scanners can be required for every file | a second scanner of your own |
| BSI **ICS Security Compendium** 2.0 | connections between IT and OT through a DMZ, ideally opened from the zone with the higher protection needs | both sides call the server; it never opens a connection into the plant | firewall rules, see [installation.md](installation.md#firewall) |
| **NIST SP 800-82 Rev. 3** | no direct traffic between the enterprise and the operations network; services in a DMZ instead | is such a service for files | the DMZ, monitoring of the server |

The requirements are described here in our own words and shortened. Only the documents themselves are binding, and newer editions may number them differently.

Sources:

- [IT-Grundschutz-Kompendium, edition 2023](https://www.bsi.bund.de/SharedDocs/Downloads/DE/BSI/Grundschutz/IT-GS-Kompendium/IT_Grundschutz_Kompendium_Edition2023.pdf?__blob=publicationFile&v=4) (German)
- [ICS-Security-Kompendium 2.0](https://www.bsi.bund.de/SharedDocs/Downloads/DE/BSI/ICS/ICS-Security_kompendium_pdf.pdf?__blob=publicationFile) (German)
- [NIST SP 800-82 Rev. 3](https://nvlpubs.nist.gov/nistpubs/SpecialPublications/NIST.SP.800-82r3.pdf)

What it cannot do: [limitations.md](limitations.md).
