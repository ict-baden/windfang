# Development

The rules of the project are in [`CLAUDE.md`](../CLAUDE.md), the design in [`ARCHITEKTUR.md`](../ARCHITEKTUR.md) (both German). This page explains how to build, test and extend the server.

## Build and run

```bash
dotnet build Windfang.slnx -c Release
dotnet run --project src/Windfang -- --demo
```

The foundation (data, sign-in, rights, audit log, operation, building blocks of the interface) comes from [Vorrat](https://github.com/ict-baden/vorrat) and [Setzerei](https://github.com/ict-baden/setzerei), two other projects of ICT Baden under the same licence, and keeps their rules. How a module is built is described under [Building a module](#building-a-module).

The demo opens all three sides on `http://127.0.0.1:9340` (administration), `:9341` (office) and `:9342` (plant), keeps its data in a folder of its own under the temp directory and deletes it at the end. It ignores `windfang.json` and all `WINDFANG_…` variables, so it never touches a real installation. Accounts and password are printed on the console. Its data speak the language of the system; `--language en|de|es|fr|zh-Hans` chooses another one.

To work on a normal server with a separate folder, without encryption on this computer only:

```bash
dotnet run --project src/Windfang -- --data ./data --office-urls http://127.0.0.1:9341 --plant-urls http://127.0.0.1:9342
```

Debug builds read `src/Windfang/wwwroot` directly from the source folder: reload the browser to see a change. Release builds carry the files inside the program.

A package for one platform (`win-x64`, `linux-x64`, `linux-arm64`), built on any system:

```bash
dotnet publish src/Windfang -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish/win-x64
packaging/smoke.sh publish/win-x64/windfang.exe
```

`smoke.sh` starts the program with a temporary data folder and checks that it becomes ready and delivers the interface in all languages. Debug symbols are inside the libraries, the licence texts next to the program.

## Tests

```bash
dotnet test Windfang.slnx
node --test tests/ui/*.test.mjs
```

`[DbTheory]` tests run on SQLite. If `WINDFANG_TEST_POSTGRES` contains a connection string they run a second time on PostgreSQL; every fixture creates a schema of its own and drops it afterwards. Creating the tables takes a lock for the whole database; on a computer with many cores limit the parallel tests (`dotnet test … -- xUnit.MaxParallelThreads=6`), otherwise some fixtures time out while they wait. On Windows a throwaway instance can be started from the binaries ZIP (`-Binaries` or `WINDFANG_PG_BIN`):

```powershell
$env:WINDFANG_TEST_POSTGRES = tools/dev/postgres.ps1 start -Binaries C:\pgsql\bin
dotnet test Windfang.slnx
tools/dev/postgres.ps1 stop -Binaries C:\pgsql\bin
```

It listens on `127.0.0.1` only and does not touch an installed PostgreSQL. The script needs PowerShell 7.

As soon as a version is released, its migrations never change again, and a test with a database of that state belongs to every later one.

### Browser tests

```bash
npm ci --prefix tests/e2e
cd tests/e2e && node --test "*.test.mjs"
```

They start the latest build from `src/Windfang/bin` on a free port with a data folder of its own and use an installed Chrome, Edge or Chromium without a window. Nothing is downloaded except `playwright-core`. Without a browser or without `npm ci` they skip themselves.

| Variable | Effect |
|---|---|
| `WINDFANG_BROWSER` | path of the browser |
| `WINDFANG_DLL` | path of another `windfang.dll` |
| `WINDFANG_E2E=required` | fail instead of skipping (used in CI) |
| `WINDFANG_E2E_PARALLEL=<n>` | test files that run at the same time; one per four processors by default, at least two |
| `WINDFANG_E2E_CLAMD=tcp://127.0.0.1:3310` | `transfer.test.mjs` uses this real ClamAV on a freshly set up server instead of the simulated scanner |
| `WINDFANG_E2E_SHOTS=<folder>` | save a picture of every page object at the end |

One of the tests opens all pages in all languages and reports missing texts, horizontal overflow and script errors. A new page belongs in its list (`users.test.mjs` for the administration, `sides.test.mjs` for office and plant); `browser.page({ at: server.officeUrl })` opens another side.

`saving.test.mjs` types into the pages while the answer to saving is held back; a new page that stays open after saving belongs in its list. Helpers in `support.mjs`: `startServer()` with `url` (administration), `officeUrl`, `plantUrl` and `restart()`, which ends the process without warning and starts it again on the same data and address.

`node tools/screenshots/screenshots.mjs <folder>` takes pictures of every page of the demo for a visual check, with `--languages`, `--schemes light,dark`, `--width`, `--people sender,collector`, `--pages` and `--full` for whole pages. `product-shots.mjs`, `shrink.py` and `banner.mjs` next to it make the pictures in `docs/assets`; the head of `product-shots.mjs` shows the commands. Every language gets a demo of its own, started with `--language`, so the made-up names fit the interface. In the browser tests the demo is German; `startServer({ demo: true, language: 'en' })` changes that.

### Continuous integration

[`build.yml`](../.github/workflows/build.yml) runs two Linux jobs side by side for pushes to `main` and pull requests: interface tests and server tests on both databases in one, browser tests in the other. For tags `v*`, and when the workflow is started by hand, the tests on Windows, the packages and the container for amd64 and arm64 run at the same time.

For a release, move the entries in `CHANGELOG.md` to a section with the version, set the version in `Directory.Build.props`, and push a tag `v1.2.3`. If every job succeeds, the last one publishes the image under `1.2.3`, `1.2` and `latest`, and the release with the packages, `SHA256SUMS.txt`, a software bill of materials and build provenance. The text comes from the section in the changelog (`python3 .github/scripts/release-notes.py v1.2.3` shows it). A tag such as `v1.2.3-rc1` becomes a pre-release and does not move `latest`.

### What the test project offers

| Class | Purpose |
|---|---|
| `WindfangFixture` | A complete server on a real database in a temp folder: `StartAsync(kind)` is set up already, `StartEmptyAsync` is not, `StartNodeAsync` adds a second node, `RestartAsync` restarts on the same data. `Time.Advance(…)` moves the clock. `CreatePersonAsync(name, sides, roleIds)`, `CreateRouteAsync(name, from)` and `GrantAsync(route, role, rights)` prepare people and routes. |
| `TestClient` | HTTP client with cookies. `SignInAsync(user, password, side: Side.Plant)`, `SignInWithAsync(permissions)`, `Anonymous(address, side)`, `At(side)`: every client speaks to one side; answers are checked with `.Ok()` and `.Fails(error)`. |
| `EventReader` | Reads the event stream: `NextAsync("users")`. |
| `Fakes/FakeModules.cs` | Replicas in memory of every module, see [below](#replicas) |
| `FakeTarget`, `ShiftedTime` | A web server on `127.0.0.1` that records webhooks; a clock that can be moved. |

`EndpointTests` walks over **all** registered endpoints and checks sign-in, permission, origin and the pending password change; `SideTests` calls every endpoint on every side, with the cookies and keys of the others. A new endpoint is covered without a new line there; success, visibility and outdated version need tests of their own.

Never contact any other computer, not even for a quick try: replicas on `127.0.0.1` only. Neither malware nor the EICAR test file may be in the repository, not even in parts a scanner recognises; tests create it while they run.

## The user interface

Static ES modules without a build step. The building blocks and an example page are described in [`ui/KIT.md`](../src/Windfang/wwwroot/ui/KIT.md) (German).

## The three sides

People never meet across sides. Kestrel marks every connection with the side its listener belongs to; nothing in a request can change that.

| | Office | Plant | Administration |
|---|---|---|---|
| `Side` | `Office` | `Plant` | `Management` |
| Port | 9341, HTTPS | 9342, HTTPS | 9340, on this computer only |
| Cookie | `windfang_office` | `windfang_plant` | `windfang_management` |
| What counts | rights on routes | rights on routes | general permissions |

- Every side has a routing of its own that contains only its endpoints. A path of another side is an unknown path: 404.
- Sessions and API clients belong to exactly one side, sign-in services to the sides chosen for them, local accounts to one or more. All of this is checked again at every request.
- `IAccess.Side` tells a service where it acts. A service that exists only on some sides starts with `access.RequireSide(Side.Office, Side.Plant)`; that is the second gate behind the endpoint.
- `GET /info` tells the interface its side (`store.info.side`).

## Building a module

A module has a folder in `Windfang.Core` and one in `Windfang/Api`. Everything is found by reflection; no central list has to be edited.

**In the folder `Windfang.Core/<Module>` you find**

| File | Contents |
|---|---|
| `Contracts.cs` | interfaces, records, topics, error codes, with the rules in the comments. Other modules rely on it |
| `Schema.cs` | migration 1 with all tables, every column explained where it is not obvious. Released migrations never change; append new ones |
| `<Module>Module.cs` | `IModule`: registers services, event topics, tasks and notices |

### Steps

1. **Service** in `Windfang.Core/<Module>`: a class implementing the interface from `Contracts.cs`, registered in `<Module>Module.AddServices`. It checks side and rights through `IAccess`, writes in `Db.WriteAsync`, appends to the audit log in the same transaction and publishes with `IEventHub.PublishAfter(tx, …)`.
2. **Endpoints** in `Windfang/Api/<Module>/<Module>Api.cs`: a class implementing `IApiModule`.

   ```csharp
   public sealed class PickupApi : IApiModule
   {
       public void Map(IEndpointRouteBuilder api) =>
           api.MapGet("/pickup", async (IAccess access, …) => …).On(Side.Office, Side.Plant).Require(RouteRight.Collect).WithSummary("…");
   }
   ```

   Every endpoint names its side **and** its access, otherwise the server does not start: `.On(…)` or `.OnAllSides()`, and one of `.Require(Permissions.X)`, `.Require(RouteRight.X)`, `.SignedIn()`, `.Anonymous()`. `.Require(RouteRight.X)` only means: has this right on *some* route here. On which one, the service checks.
3. **Page**: a file in `wwwroot/ui/pages`, registered in `ui/pages.js`. Building blocks: [`ui/KIT.md`](../src/Windfang/wwwroot/ui/KIT.md) (German).
4. **Texts** in all five languages, in the files of the module (table below). The file name is the first part of every key in it.
5. **Tests** in `tests/Windfang.Tests/<Module>`, with replicas for the modules that are not part of the test.

### What there is to use

| Piece | How |
|---|---|
| Tables | classes implementing `IMigration`, numbered from 1 without gaps per module. Append only; never change a released one. |
| Error codes | `public static readonly ErrorCode` in a static class, plus a row in [error-codes.md](error-codes.md) and a text |
| Settings | `services.AddSettings(new SettingsSection<T>("module.name", permission)…)`, read with `ISettings.GetAsync<T>()`. `Restrict(field, permission)` asks for a further permission to change a single field |
| Scheduled tasks | `services.AddScheduledTask<T>()`; runs on exactly one node at a time; text `tasks.<name>` |
| Event topics | `services.AddEventTopic("name", permission)`, then `IEventHub.Publish`; inside a transaction `PublishAfter(tx, …)`, which waits for the commit. An `EventScope` limits who receives it; `EventScope.RouteId` sends it to everybody who has a right on that route |
| Events of the server | `IEventLog.WriteAsync(new OperationalEvent(…))`; texts `event.<type>` and `events.type.<type>`. Alert rules pick them up by themselves; `services.AddEventTypes("name")` lets people choose them before they happen for the first time |
| Notices | `services.AddNoticeSource<T>()`; critical and warning ones also set the exit code of `windfang status` |
| Mail | `IMailQueue.EnqueueAsync(tx, new MailMessage { …, LinkSide = Side.Plant })`; the link leads to the public address of that side (`GeneralSettings.UrlOf`) |
| Metrics | `services.AddMetricSource<T>()`, names start with `windfang_` |
| Encrypted columns | `services.AddSecretColumn(table, column)`, values through `ISecretProtector`, so that the server notices a wrong master key |
| First steps | `services.AddSetupStep<T>()` with `ISetupStep`: id, order, link, state (`open`, `done`, `waiting`). Texts `setup.step.<id>`, `.text`, optionally `.waiting` |
| Demo data | class implementing `IDemoSeeder`. While the data is created, the clock starts 90 days ago (`context.Time.TravelTo`), so that shipments and history arise through the real services at their own time. Names are in `demo.<language>.json`. The accounts are in `DemoAccounts.All`, one person per role |
| Connections to the outside | `WindfangOptions.RequireReachable` right before connecting; the demo must never leave the computer |
| Folders | below the data folder only with `DataFolder.CreateFolder`; files for the service account created by a command with sudo: `UnixOwner.GiveBack` |
| Configuration | `WindfangOptions.VaultFolder` (`vaultFolder`, else `tresor` in the data folder), `WindfangOptions.InspectionFolder` (`inspectionFolder`, else `tmp/pruefung`), `WindfangOptions.ScannerCommands` (`scannerCommands`, only in `windfang.json`) |
| Large bodies | the limit is 1 MiB; an endpoint that receives chunks says `.LargeBody()` and reads the body as a stream; the limit is then `maxRequestMegabytes` |

### Rights on routes

General permissions (`Permissions`) count only in the administration. On the office and the plant side `access.Has(…)` is always false, for administrators too; there only rights on routes count, given to roles per route (`route_rights`).

| `RouteRight` | Counts |
|---|---|
| `Send` | on the side where the route begins |
| `Collect` | on the side where it ends |
| `Approve`, `Inspect`, `Emergency` | on the plant side; in the office only if the route says so (`office_decides`). Never for API clients |
| `View` | on every side, also in the administration |

- `access.HasOnRoute(routeId, right)` answers for the present side, `access.RoutesWith(right)` lists the routes for a query. No endpoint and no service compares sides itself.
- **Deputies** are part of that: while an entry in `approval_deputies` runs, `HasOnRoute(…, Approve)` is true for the deputy too. `access.DeputyFor(routeId)` names the persons represented; record them with the decision. It counts only on sides the represented person may still use.
- **Changing somebody else's account** always goes through `RightsGuard.RequireCoversAsync`: whoever does it needs every right the account has or will have through its roles and through running or future deputies, and every side it is valid on, also while it is locked or its sign-in service is switched off. The own account is exempt; check what is added to it. Whoever gives somebody a role, a membership or a right on a route also calls `RightsGuard.RequireCoversSidesOfAsync` for those who receive it.
- **Rights are kept in memory.** Whoever changes `routes` (side, state, `office_decides`) or `approval_deputies` calls `IRouteRights.ChangedAsync(tx)` in the same transaction.
- `GET|PUT /routes/{id}/roles` exists, and so does the card for it: `routeRightsCard({ routeId, editable, emergency, ctx })` in `ui/pages/security-route-rights.js`.
- An administrator has no rights on routes until somebody grants them, and that is in the audit log.
- What somebody must not see is `common.notFound`, never 403.

### The shipment and its gate

- Only `IShipmentFlow.MoveAsync` changes the state of a shipment, with the state the caller expects. `ShipmentTransitions` holds every allowed transition.
- `inspection` moves a shipment from `checking` to `awaitingApproval`, `held` or `rejected` and then calls `IApprovals.InspectedAsync(tx, id)`. Everything after that, also the direct way to `available` with `whenNotice`, belongs to `approval`. It calls the same method when something that lies ready has been checked again: if no person approved it and the check now has a notice, it goes back to `awaitingApproval`. If a file cannot be checked any more and `IApprovals.IsExceptedAsync` finds no exception that covers this finding, `inspection` moves the shipment to `held`.
- `IShipmentFlow.SetResultAsync` raises the version of the shipment with every result, so a decision based on an older one is refused.
- Mails about shipments come from `ShipmentNotifier` only (module `shipments`). It hangs on `MoveAsync` and sends at most one mail per person and event. Do not enqueue one of your own for a change of state; `approval` calls `WaitingAsync` when a person has to decide.
- Only `IReleaseGate.CheckAsync` creates a `ReleaseTicket` (its constructor is internal), and `IVault.OpenForPickupAsync` accepts nothing else.
- Whoever sends contents calls `IPickups.RequireOngoingAsync` before every file and at least every 64 MB (`PickupSegment.Bytes`) and lets the exception end the connection.
- `ShipmentManifest.Sha256` is what inspection and approval refer to.
- **Confirming once more who one is:** `IReauthentication.ConfirmAsync(access, proof)`, outside of transactions. In the interface `confirmationInput()` from the kit asks for the password or opens the provider; its `proof()` goes into the request as it is.

### Replicas

`tests/Windfang.Tests/Fakes/FakeModules.cs` has a usable replica of each module. They keep everything in memory, follow the contracts (states, sides, four eyes, tickets) and throw the documented errors:

```csharp
await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddFakeVault().AddFakeShipments().AddFakeApprovals());
```

`AddFakeModules()` adds all of them, `AddFakeRoutes`, `AddFakeVault`, `AddFakeShipments`, `AddFakeInspections`, `AddFakeApprovals`, `AddFakePackages` and `AddFakeEvidence` single ones. Leave out the module under test. `WholeFlowTests` runs with all real modules. `FakeInspector` and `FakeScanner` stand in for the inspection engine. `ContractTests` shows a shipment travelling through all of them.

A replica stands in for a service, not for tables: queries that join tables of another module need rows, for example from `CreateRouteAsync`.

### Where things are

| Module | Text files `i18n/<name>.<language>.json` | Pages and styles |
|---|---|---|
| Foundation: `Data`, `Security`, `Audit`, `Operations` | `ui`, `common`, `security`, `settings`, `operations`, `audit`, `alerts`, `event`, `events`, `tasks`, `mail`, `setup` | `pages/{security,operations,audit,setup,about}*.js`, `style.css` |
| `IctBaden.Inspection` | `findings` | |
| `Vault`, `Shipments` | `vault`, `shipments`, `overview`, `send`, `shipmentlist`, `pickup`, `scene` | `pages/{overview,send,shipments,pickup,windfang-scene}*.js`, `windfang.css` |
| `Routes`, `Inspection` | `routes`, `inspection`, `scanners`, `filetypes` | `pages/{routes,scanners,filetypes}*.js`, `routes.css` |
| `Approval`, `Package`, `Reports` | `approval`, `package`, `reports`, `slip` | `pages/{approval,reports,slip}*.js`, `approval.css` |
| `Demo` | `demo` | |

A module also adds keys to files of the foundation where a common page looks for them: `audit.action.*`, `audit.target.*`, `audit.field.*`, `event.*`, `events.type.*`, `tasks.*`, `setup.step.*`, `settings.*`. Keep the files sorted by key.

### Database

The same SQL runs on SQLite and PostgreSQL. The conventions:

- ids are `TEXT` (`Ids.New()`), times `BIGINT` milliseconds, booleans `INTEGER` 0/1, enumerations text
- placeholders in statements: `{BLOB}` for the column type, `{IN parameter}` for lists (`JsonList.Of(…)`), `{FOLD expression}` for comparisons without case
- names that have to be unique get a `name_key` column filled with `NameKey.Of`, with a unique index
- `Db.WriteAsync` may run the function again after a conflict on PostgreSQL. It must not have side effects outside the database: no sending, loading or publishing.
- lists go through `ListDefinition`, which holds the allowed filter and sort fields and pages by key

SQLite sorts names by code point, PostgreSQL by the collation of the database. Paging is stable on both; do not rely on a particular order of names in code.

### Rights

Services in `Windfang.Core` check rights through `IAccess`; the declaration at the endpoint is only the first gate. What somebody must not see is reported as `common.notFound`.

For routes see [Rights on routes](#rights-on-routes). A new general permission goes into `Permissions`. The administrator role gets it automatically. **Other built-in roles do not get it in existing installations**, because an update must not extend rights silently; mention it in the changelog.

### Audit log

Every change calls `IAuditLog.AppendAsync(tx, actor, entry)` in its own transaction. The entries form a chain, so writers wait for each other at this point: append as late as possible. Passwords and keys are recorded with `AuditChanges.Secret`, never with values.

### Texts

Texts are only in `src/Windfang/wwwroot/i18n/<module>.<language>.json`, for the browser and the server alike (`ITexts`). Texts for the console and the log are German and stay in the code; only the help of the command line is English, and the demo announces itself in its own language.
