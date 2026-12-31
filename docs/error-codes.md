# Error codes

Every error of the API has the same form:

```json
{
  "error": {
    "code": "WFG-1003",
    "key": "common.invalid",
    "args": {},
    "message": "Please check the marked entries.",
    "fields": { "admin.userName": [{ "key": "common.required", "args": {}, "message": "Please fill in" }] },
    "requestId": "0HNR0K67LO3J8"
  }
}
```

- `code` is stable and never reused. Programs decide by it, not by the HTTP status alone.
- `key` is the key of the translated message in `wwwroot/i18n`; `args` holds the values for its placeholders.
- `message` is the same as a sentence, in the language of `Accept-Language`, for programs without texts of their own. Its wording may change at any time.
- `fields` appears with WFG-1003. Paths use the names of the request, with dots between levels.
- `requestId` also stands in the log next to unexpected errors.

## Ranges

| Range | Module |
|---|---|
| 1000-1999 | General, sign-in, accounts, audit log |
| 2000-2499 | `routes` |
| 3000-3999 | `vault` |
| 4000-4999 | `shipments` |
| 5000-5499 | `inspection` |
| 5500-5999 | `approval` |
| 6000-6499 | `package` |
| 6500-6999 | `reports` |
| 7000-7999 | Operations |

WFG-1900 to WFG-1919 are reserved for the browser: the user interface uses them for failures that never reached the
server, such as a lost connection. The server does not send them.

## Codes

A test compares this table with the code. New codes are declared next to the module that uses them (see
[development.md](development.md)).

| Code | Status | Key | Meaning |
|---|---|---|---|
| WFG-1000 | 500 | `common.internal` | The server hit an unexpected error. The log contains the details under the request id. |
| WFG-1001 | 400 | `common.badRequest` | The request is malformed: invalid JSON, an unknown query parameter or a value of the wrong type. `args.name` names the parameter if it is known. |
| WFG-1002 | 503 | `common.unavailable` | The database cannot be reached at the moment. Trying again later is safe. |
| WFG-1003 | 422 | `common.invalid` | At least one field is invalid. `fields` lists the reasons per field path. |
| WFG-1004 | 404 | `common.notFound` | The object does not exist, or the caller may not know that it exists. |
| WFG-1005 | 409 | `common.changed` | Somebody else changed the object in the meantime. Read it again and repeat the change. |
| WFG-1006 | 409 | `common.nameTaken` | The name is already in use. Upper and lower case and extra spaces make no difference. |
| WFG-1007 | 428 | `common.versionRequired` | Changing an object needs the version it was read with, as `If-Match` or as `version`. |
| WFG-1008 | 429 | `common.tooManyRequests` | Too many attempts or requests. `Retry-After` gives the wait in seconds. |
| WFG-1009 | 503 | `common.setupRequired` | The server has not been set up yet. Only the setup endpoints answer. |
| WFG-1010 | 401 | `security.signInRequired` | Not signed in, or the session has ended. |
| WFG-1011 | 403 | `common.forbidden` | The caller lacks a permission. `args.permission` names it. |
| WFG-1012 | 403 | `security.passwordChangeRequired` | The password has to be changed before anything else. |
| WFG-1013 | 403 | `common.crossSite` | A writing browser request without the header `X-Windfang: 1` or from a foreign origin. |
| WFG-1014 | 401 | `security.invalidCredentials` | Sign-in refused. The answer never says whether the name, the password, the state of the account or the side of the server was the reason; the audit log does. |
| WFG-1015 | 413 | `common.tooLarge` | The request body is larger than this endpoint accepts. |
| WFG-1016 | 405 | `common.notAllowed` | The address exists, but not with this HTTP method. |
| WFG-1017 | 415 | `common.unsupportedMedia` | The body has the wrong content type; JSON endpoints expect `application/json`. |
| WFG-1018 | 409 | `common.inUse` | The object is still in use elsewhere and cannot be deleted. |
| WFG-1019 | 400 | `common.unknownHost` | The request names a host (`args.host`) that does not belong to this server. Enter the name in `allowedHosts` or as the public address, see [installation.md](installation.md#host-names). |
| WFG-1020 | 403 | `security.setupCodeWrong` | The setup code is wrong. The file `einrichtungscode.txt` in the data folder contains the current one. |
| WFG-1021 | 409 | `security.setupDone` | The server is already set up. |
| WFG-1022 | 507 | `common.diskFull` | The disk of the server is full, so nothing could be written. Trying again helps only after somebody has made room. |
| WFG-1030 | 409 | `security.lastAdministrator` | The change would leave the server without an active administrator with a local account. Accounts of sign-in providers do not count. |
| WFG-1031 | 409 | `security.notYourself` | Nobody may lock, disable or delete their own account, or set its password without knowing the present one. |
| WFG-1032 | 403 | `security.cannotGrant` | Nobody can grant or take away more rights than they have themselves, or manage accounts on a side they may not use themselves. `args.permissions` lists what is missing; `args.side` is `office`, `plant` or `management` if it is a side, otherwise `none`. |
| WFG-1033 | 409 | `security.roleBuiltIn` | Built-in roles can be changed but not deleted. |
| WFG-1034 | 409 | `security.administratorFixed` | The rights and the state of the administrator role are fixed. |
| WFG-1035 | 409 | `security.externalAccount` | The account comes from an external directory, which manages this property. |
| WFG-1036 | 409 | `security.externalGroup` | Membership in this group comes from an external directory. |
| WFG-1040 | 401 | `security.apiKeyInvalid` | The API key is unknown, expired, disabled, not allowed from this address, or belongs to another side of the server. The audit log gives the reason. |
| WFG-1041 | 409 | `security.tooManyKeys` | The API client already has the largest number of keys. |
| WFG-1042 | 409 | `security.certificate.configured` | The certificate for the office and the plant side is set in the configuration (`accessNames`, `officeHttps`, `plantHttps`) and has to be changed there. |
| WFG-1043 | 409 | `security.certificate.nameNotCovered` | The certificate authority of this server is valid only for `args.permitted`, not for `args.names`. Another name needs a new authority on every computer. |
| WFG-1044 | 409 | `security.reauthenticationUnsupported` | The caller cannot confirm their identity again, for example because it is an API client. |
| WFG-1045 | 403 | `security.otherIdentity` | At the external provider, somebody else signed in than the person whose identity was to be confirmed. |
| WFG-1050 | 503 | `security.providerUnavailable` | The external sign-in provider cannot be reached. |
| WFG-1051 | 403 | `security.noAccount` | The external sign-in worked, but there is no account and none may be created. |
| WFG-1052 | 409 | `security.accountConflict` | A different account with the same user name already exists. |
| WFG-1054 | 400 | `security.externalSignInFailed` | The external sign-in was cancelled, has expired or returned something invalid. |
| WFG-1055 | 409 | `security.browserOnly` | The function needs a browser session and is not available to API clients. |
| WFG-1056 | 403 | `security.tooManyGroups` | The provider sent a reference instead of the list of groups. See [Sign-in](sign-in.md). |
| WFG-1057 | 409 | `security.syncImplausible` | Comparing with the directory would have locked most accounts and was stopped. |
| WFG-1058 | 409 | `security.syncRunning` | The directory is being compared at the moment. |
| WFG-1059 | 409 | `security.providerInUse` | Accounts still belong to the sign-in provider. |
| WFG-1060 | 409 | `audit.verifyRunning` | The audit log is already being verified. |
| WFG-2001 | 409 | `routes.notActive` | The route is not accepting anything at the moment. |
| WFG-2002 | 409 | `routes.noScanner` | A route cannot become active without a required scanner that is ready. |
| WFG-2003 | 409 | `routes.hasShipments` | There are shipments on the route. It can be retired, but not deleted, and its direction is fixed. |
| WFG-2004 | 409 | `routes.openShipments` | Shipments are still on their way (`args.count`). The route can be retired once they have arrived or ended; until then it can be paused. |
| WFG-2010 | 409 | `routes.fileTypeInUse` | Routes still allow this file type. |
| WFG-3001 | 507 | `vault.diskFull` | Not enough free space for this sender, counting what other uploads have announced and running checks still need (`args.needed`, `args.free` in MB). The reserve that always stays free (`args.reserve`) is already taken off `args.free`. One sender gets at most three quarters of it. |
| WFG-3002 | 409 | `vault.offsetMismatch` | The chunk does not follow what has arrived. Continue at `args.expected`. |
| WFG-3003 | 422 | `vault.chunkCorrupt` | The SHA-256 of the chunk does not match. Send it again. |
| WFG-3004 | 409 | `vault.incomplete` | Data are still missing (`args.received` of `args.size` bytes). |
| WFG-3005 | 500 | `vault.corrupt` | The stored content is damaged or was changed. It is not handed out. |
| WFG-3006 | 410 | `vault.erased` | The content has been deleted. Checksum, findings and decisions remain. |
| WFG-3007 | 503 | `vault.folderUnavailable` | The folder of the vault (`vaultFolder`) cannot be reached or written to, or it is not the one that belongs to the database. Nothing is deleted, see [backup.md](backup.md#the-vault-is-missing). |
| WFG-3008 | 413 | `vault.tooMuch` | More data arrived than was announced (`args.size` bytes). |
| WFG-3009 | 409 | `vault.folderReady` | The right vault is there, so there is nothing to give up. |
| WFG-4001 | 409 | `shipments.frozen` | The shipment has been submitted; its contents are fixed. A change is a new shipment. |
| WFG-4002 | 409 | `shipments.state` | The action does not fit the state of the shipment (`args.state`). |
| WFG-4003 | 409 | `shipments.empty` | A shipment needs at least one file. |
| WFG-4004 | 409 | `shipments.uploadPending` | Files (`args.count`) have not arrived completely yet. |
| WFG-4005 | 422 | `shipments.tooManyFiles` | More files than a shipment may have (`args.max`). |
| WFG-4006 | 422 | `shipments.tooLarge` | Larger than the route allows (`args.max` in MB). |
| WFG-4007 | 422 | `shipments.vendorMismatch` | A file (`args.name`) does not have the checksum of the manufacturer that was entered. |
| WFG-4010 | 422 | `shipments.confirmMismatch` | The checksum confirmed by the receiver differs from that of the file. |
| WFG-5001 | 409 | `inspection.scannerNotReady` | The scanner (`args.name`) is not ready (`args.reason`). |
| WFG-5002 | 409 | `inspection.running` | The shipment is already being checked. |
| WFG-5003 | 409 | `inspection.lastScanner` | The last required scanner cannot be removed or switched off while routes are active. |
| WFG-5004 | 422 | `inspection.commandUnknown` | The configuration file on the server has no scanner command with this id (`args.id`). |
| WFG-5005 | 409 | `inspection.testRunning` | The scanner is being tested at the moment. |
| WFG-5501 | 403 | `approval.ownShipment` | Nobody approves a shipment they submitted themselves, unless the route allows it. |
| WFG-5502 | 409 | `approval.outdated` | The shipment or its inspection has changed since the caller read it. |
| WFG-5503 | 409 | `approval.exceptionNotAllowed` | The route does not allow passing on files that could not be checked. |
| WFG-5504 | 409 | `approval.technicalHold` | The shipment is held for a technical reason. Nobody can override that; the server tries again by itself. |
| WFG-5505 | 409 | `approval.emergencyNotAllowed` | The route does not allow emergency releases. |
| WFG-5506 | 409 | `approval.notReleased` | The shipment cannot be collected (`args.reason`): it is not available, or there is no valid approval for exactly these contents. |
| WFG-5507 | 409 | `approval.reinspecting` | There are new signatures; the shipment is being checked once more. Trying again shortly is right. |
| WFG-5508 | 410 | `approval.expired` | The time for collecting has passed. |
| WFG-5509 | 409 | `approval.alreadyAcknowledged` | Somebody has already acknowledged this emergency release. |
| WFG-5510 | 403 | `approval.ownEmergency` | Whoever gave an emergency release cannot acknowledge it. |
| WFG-6001 | 422 | `package.signatureInvalid` | The signature of the package is wrong. |
| WFG-6002 | 422 | `package.unreadable` | Not a package from Windfang, or one from a newer version. |
| WFG-6003 | 422 | `package.incomplete` | Parts of the package are missing (`args.missing`). |
| WFG-6004 | 422 | `package.fileCorrupt` | A file in the package (`args.file`) is damaged or was changed. |
| WFG-6005 | 422 | `package.otherSender` | The package is intact, but its fingerprint (`args.actual`) is not the expected one (`args.expected`). |
| WFG-6006 | 422 | `package.altered` | The package was changed outside of its files: directory, headers or appended data. |
| WFG-6501 | 422 | `reports.periodInvalid` | The period is empty or longer than allowed (`args.max` in days). |
| WFG-7010 | 409 | `operations.noticeNotDismissible` | This notice reports a lasting problem and disappears only when the problem is solved. |
| WFG-7011 | 409 | `operations.taskRunning` | The task is already running. |
| WFG-7012 | 409 | `operations.backupUnsupported` | Windfang backs up SQLite only; use the tools of PostgreSQL. |
| WFG-7020 | 500 | `operations.secretUnreadable` | A stored secret was encrypted with another master key. |
| WFG-7021 | 429 | `operations.tooManyStreams` | Too many open event streams for one session. |
| WFG-7022 | 422 | `operations.workCrashed` | The server broke down `args.count` times while doing this, for example while reading the same content or running the same task. It is not tried again until another version of the server runs, see [installation.md](installation.md#if-the-server-breaks-down). |
| WFG-7100 | 409 | `mail.notConfigured` | No mail server is set up. |
| WFG-7101 | 502 | `mail.hostUnknown` | The name of the mail server cannot be resolved. |
| WFG-7102 | 502 | `mail.connectFailed` | The mail server does not answer. |
| WFG-7103 | 502 | `mail.tlsFailed` | The encrypted connection failed: invalid certificate, or the port does not offer this kind of encryption. |
| WFG-7104 | 502 | `mail.signInFailed` | The mail server rejected the user name or the password. |
| WFG-7105 | 502 | `mail.senderRefused` | The mail server does not accept the sender address. |
| WFG-7106 | 502 | `mail.recipientRefused` | The mail server does not accept the recipient. |
| WFG-7107 | 502 | `mail.refused` | The mail server rejected the message. |
| WFG-7108 | 409 | `mail.noAddress` | No email address is known for a recipient. |
| WFG-7109 | 409 | `mail.nothingToRetry` | The mail was delivered or never had an address and cannot be sent again. |
| WFG-7120 | 502 | `alerts.webhookUnreachable` | A webhook target does not answer. |
| WFG-7121 | 502 | `alerts.webhookRefused` | A webhook target answered with something other than 2xx (`args.status`). Redirects count as refused. |
| WFG-7122 | 409 | `alerts.webhookOff` | The webhook target was deleted or switched off before the call was sent. |

WFG-7100 to WFG-7109 and WFG-7120 to WFG-7122 also appear as the reason of a failed delivery in the lists of mails and alerts. `args.detail` holds the answer of the other side.

## Codes of the browser

The interface reports these itself. They never appear in answers of the API.

| Code | Key | Meaning |
|---|---|---|
