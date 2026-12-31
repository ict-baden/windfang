# Sign-in

People can sign in to Windfang with a local account, with an account from a directory (Active Directory or another LDAP server) and through OpenID Connect (Microsoft Entra ID, Keycloak and others). Several services can be active at the same time. Other programs use an API client with a key of its own, see [Foundation API](api-foundation.md#10-api-clients--apiclientsmanage).

Everything here is under **Users → Sign-in services** and needs the permission *Set up sign-in services* (`users.authentication`).

## Three sides, three sign-ins

Office, plant and administration are separate addresses, and a session is valid only on the side where it began. Whoever works on two sides signs in twice, even in the same browser.

- **Local accounts** say on which sides they may sign in (*Sides* at the account).
- **Sign-in services** say on which sides they are offered. All their accounts are valid exactly there. A directory of the office does not open the plant side that way, and a stolen office password does not either. Think twice before you offer one service on both.
- **API clients** belong to exactly one side. The key is useless on the others.

On the wrong side the sign-in is refused with the same words as a wrong password. The audit log names the reason.

## How accounts work

- **A sign-in service proves who somebody is. Windfang decides what they may do.** Rights come from roles and groups here, never directly from the provider.
- With *Create accounts at the first sign-in* everybody the service lets in gets an account. Without it, only people who already have one can sign in. Limit who gets in with the filter for accounts (LDAP) or by assigning users to the application (Entra ID).
- An account belongs to exactly one service and is recognised by an ID that never changes, not by its name. If somebody is renamed there, the account here follows. If another account already has the user name, the sign-in is refused (`security.accountConflict`); nothing is merged automatically.
- *Roles for everyone from this service* are given once, when the account is created.
- **Linked groups:** link a group of the directory to a group in Windfang. Its members get the roles of that group. Membership is corrected at every sign-in and every synchronisation, in both directions. Groups that are not linked are ignored.
- Passwords of other services are never stored. The password of the service account and the client secret are encrypted with the master key and never shown again.

### Emergency access

A local account with the administrator role always remains. The last one can neither be deleted, locked nor lose the role; accounts of sign-in services do not count. Keep its password in a safe place. If it is lost, `windfang admin reset-password` on the server sets a new one, see [Installation](installation.md).

New services are switched off. Test them first, then turn them on.

### Confirming once more who one is

An emergency release asks for a fresh proof of identity: accounts with a password here or in a directory enter it again, accounts of an OpenID Connect provider sign in there again in a small window. The provider has to report when that happened (claim `auth_time`); one that ignores `prompt=login` or leaves out the claim cannot be used for it, and the attempt ends with `security.externalSignInFailed`.

## Roles and permissions

What somebody may do comes from roles, given directly or through a group; several roles add up. There are two kinds of rights:

- **Rights on routes** decide who hands in, approves, inspects and collects. They are granted per route and count on the office and the plant side.
- **Permissions in the administration** decide who sets up what. On the other two sides they have no effect.

Six roles are supplied. The rights on a route are a suggestion; nobody has any until they are granted at the route:

| Role | On a route | In the administration |
|---|---|---|
| **Administrator** | none | everything, always |
| **Sender** | hand in | – |
| **Approver** | approve | – |
| **Inspector** | inspect | – |
| **Collector** | collect | – |
| **Viewer** | see | *See routes* (`routes.view`), *See scanners* (`scanners.view`), *See reports* (`reports.view`), *See the audit log* (`audit.view`) |

**Administrators do not get to the files.** They can grant themselves a right on a route, and that is in the audit log.

Everything else belongs to administrators until you create a role for it under **Users → Roles**, for example a role for backups with *Backups* (`operations.backup`) and *See server information* (`operations.system`), or one for whoever looks after routes and scanners with *Manage routes* (`routes.manage`) and *Manage scanners* (`scanners.manage`). Nobody can give away permissions he does not have himself.

**Whoever manages accounts without being an administrator** can only change accounts that may do no more than they may themselves. That includes the sides: to look after people of the plant, their own account has to be valid on the plant side too. An API client belongs to exactly one side and can therefore only look after accounts of that side: one for the administration can manage accounts that are valid only there, but not those of people in the office or the plant.

## Active Directory

You need

- the name of at least one domain controller, as it appears in its certificate, for example `dc1.company.example`
- an ordinary domain account for the server. It needs no special rights, *Domain Users* is enough. A password that does not expire avoids surprises.
- a certificate on the domain controllers for LDAPS. A domain with its own certificate authority (AD CS) usually has one already. If Windfang does not run on a computer of the domain, export the certificate of the authority as *Base-64 encoded X.509*.

Step by step:

1. In **Users → Sign-in services** choose *New sign-in service* and *Active Directory*.
2. **Name on the sign-in page:** what people see, for example “Company account”.
3. **Servers:** one domain controller per entry. If the first one does not answer, the next takes over. Port only if it is unusual.
4. **Encryption:** *LDAPS (port 636)*, or *StartTLS (port 389)*. Without encryption only a directory on the same computer is allowed. Paste the certificate of your own authority under *Own certificate authority* if this server does not know it. The check of the certificate cannot be switched off.
5. **Search base:** for example `DC=company,DC=example`, or an organisational unit if only its accounts may get in.
6. **Service account:** `windfang@company.example` or the distinguished name, and its password.
7. Press *Test* with the name of a person. Every step is shown: server and certificate, service account, account found, groups. With the password of the person the sign-in itself is tested as well. Nobody is signed in and no account is created.
8. Save. On the tab *Groups* search for groups of the directory and link them to groups here. The primary group and groups within groups count.
9. *Turn on*. The sign-in page now offers the service.

People sign in with `anna`, `COMPANY\anna` or `anna@company.example`.

**Only some people:** give a filter for accounts, for example only members of a group (`{user}` stands for the entered name, `1.2.840.113556.1.4.1941` includes groups within groups):

```
(&(objectCategory=person)(objectClass=user)(|(sAMAccountName={user})(userPrincipalName={user}))(memberOf:1.2.840.113556.1.4.1941:=CN=Windfang,OU=Groups,DC=company,DC=example))
```

### Synchronisation

With a service account Windfang compares the known accounts at the chosen interval: names, e-mail and linked groups are updated, accounts that are locked, expired or deleted in the directory are locked here and signed out. When the directory knows them again, they are unlocked. Accounts locked by an administrator stay locked. Nobody new is created; that happens at the first sign-in.

If a comparison would lock more than five accounts and more than half of all, or everybody, it stops with a notice (`security.syncImplausible`). Usually a filter, the search base or a right to read has changed. If the accounts are really gone, lock or delete them under *Users*.

### Without a service account

*Directly with the account of the person signing in* needs no password on the server, but the name pattern, for example `{user}@company.example`. There is no synchronisation then: a lock in the directory takes effect here only at the next sign-in. Existing sessions end after the times in the settings.

## Other LDAP directories

Choose *LDAP directory*. The steps are the same. Defaults, all changeable under *Attributes*:

| | Active Directory | Other |
|---|---|---|
| Accounts | `sAMAccountName` or `userPrincipalName` | `(&(objectClass=person)(uid={user}))` |
| Unchanging ID | `objectGUID` | `entryUUID` |
| User name | `sAMAccountName` | `uid` |
| Display name | `displayName` | `cn` |
| Groups | calculated by the server (`tokenGroups`) | entries with `member`, `uniqueMember` or `memberUid`, up to ten levels |
| ID of a group | `objectSid` | `entryUUID` |

OpenLDAP and 389 Directory Server provide `entryUUID`. For a server without it, name an attribute that never changes and is never reused.

## Microsoft Entra ID

Entra ID needs addresses of Windfang that begin with `https://`. Enter those of the office and the plant side first under **Administration → Access**.

**In Windfang**

1. **Users → Sign-in services → New sign-in service → Microsoft Entra ID.** Choose the sides. The page shows one callback address for each, for example `https://transfer.company.example:9341/api/v1/session/external/entra/callback`. Copy them. It contains the short ID, so decide on that first.

**In the Entra admin center** (entra.microsoft.com, role *Application Administrator* or higher)

2. **App registrations → New registration.** Name, for example “Windfang”. *Accounts in this organizational directory only*. Redirect URI: platform **Web**, the copied callback address; add those of further sides under *Authentication*. *Register*.
3. From the overview copy *Application (client) ID* and *Directory (tenant) ID*.
4. **Certificates & secrets → New client secret.** Copy the **value** at once; it is shown only here. Note when it expires.
5. For groups choose one of two ways:
   - **App roles** (recommended, works with every licence for single users): *App roles → Create app role*, member type *Users/Groups*, value for example `windfang-approvers`. Then *Enterprise applications → Windfang → Users and groups* to assign people or, with Entra ID P1, groups. The value of the role is the ID to link in Windfang.
   - **Groups:** *Token configuration → Add groups claim → Security groups*, or *Groups assigned to the application*. The object ID of the group is the ID to link. Someone in more than 200 groups gets only a reference instead of the list, and the sign-in is refused with `security.tooManyGroups`; *Groups assigned to the application* avoids that.
6. Recommended: *Enterprise applications → Windfang → Properties → Assignment required = Yes*. Then only assigned people can sign in.
7. If *Also sign out at the provider* is to lead back to Windfang: *Authentication → Add URI*, the address of Windfang itself with a slash at the end, for example `https://transfer.company.example:9341/`.

**Back in Windfang**

8. Enter tenant ID, client ID and secret, press *Test*, then save.
9. **Try sign-in** on the tab *Test* leads to Entra and back and shows what Entra reports about you: name, ID and groups. Your session stays as it is, and nothing is created.
10. Link groups on the tab *Groups* with the IDs from step 5, then *Turn on*.

Windfang asks only for `openid profile email`; it does not use Microsoft Graph and needs no administrator consent beyond that. People are recognised by their object ID (`oid`).

When the secret expires, nobody can sign in through Entra any more. Create a new one in time and enter it under *Settings*; the old one can stay valid in the meantime.

## Other OpenID Connect providers

Choose *OpenID Connect* and register an application at the provider with the authorization code flow and the callback address shown. PKCE is always used; an application without a secret works if the provider allows it.

- **Address of the provider:** the part before `/.well-known/openid-configuration`, for Keycloak `https://login.company.example/realms/company`. HTTPS is required, except on the same computer.
- **Groups:** the claims `groups` and `roles` are read. Keycloak sends groups after adding a mapper *Group Membership* to the client; switch off *Full group path* or link the name with its slash.
- **Claims:** if name, e-mail or groups are missing in the ID token, switch on *Also query the UserInfo endpoint*. *Try sign-in* shows what arrives.
- Tokens have to be signed with a public key (RS, PS or ES). `none` and shared secrets are refused.

There is no synchronisation with OpenID Connect: groups and locks take effect at the next sign-in. If somebody leaves, lock the account here as well, or keep sessions short (**Settings → Sessions**).

## If it does not work

| Message | Cause |
|---|---|
| Certificate not trusted | The authority is missing under *Own certificate authority*, or the name under *Servers* is not the one in the certificate (an IP address usually is not). |
| Sign-in with the service account failed | Wrong password, expired or locked. For AD use `name@domain`. |
| Account not found | Search base or filter do not cover it. Two matches count as none. |
| Entra: *AADSTS50011* | The callback address there differs from the one shown, often `http` or another name. Enter the public address of the side. |
| Entra: *AADSTS7000215* | The ID of the secret was entered instead of its value, or it has expired. |
| `security.externalSignInFailed` | More than ten minutes passed at the provider, cookies are blocked, or the clock of the server is wrong. |
| Sign-in not possible, although the password is right | The account or the sign-in service is not valid on this side. The audit log says so. |
| `security.noAccount` | Accounts are not created automatically and there is none yet. |
| `security.accountConflict` | A local account or one from another service has the same user name. Rename or delete one of them. |

Details are in the server log; every sign-in and every change is in the audit log.
