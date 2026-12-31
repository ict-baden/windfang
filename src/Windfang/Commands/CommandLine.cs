// SPDX-License-Identifier: MIT
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Hosting.WindowsServices;
using Windfang.Core;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Demo;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Commands;

/// <summary>Befehle der Konsole (ARCHITEKTUR.md Abschnitt 11). Rückgabe 0 = in Ordnung, 1 = gescheitert, 2 = falscher Aufruf, 3 und 4 siehe <see cref="StatusAsync"/>.</summary>
internal static class CommandLine
{
    private const string Help = """
        Windfang – file transfer lock between office and plant networks

        Usage
          windfang [options]                             start the server
          windfang --demo                                server with made-up data in a temporary folder of its own
                     [--language <code>]                 language of the data: en, de, es, fr or zh-Hans; the system's by default

          windfang send <file|folder>                    hand in files from this computer
                     --server <url> --route <name>       office or plant side of the server, and the route
                     --reason <text> [--subject <text>]  what the files are for
                     [--then move|delete]                afterwards move them to the folder "sent", or delete them
                     [--wait] [--timeout <minutes>]      wait for check and approval, 60 minutes by default
                     [--sha256 <checksum>]               checksum published by the vendor, for a single file
                     [--settle <seconds>]                a file counts when it has not changed for so long, 5 by default
          windfang fetch --to <folder>                   pick up what is ready
                     --server <url> --route <name>
                     [--shipment <number>]               only this one, also once more
                     [--flat] [--replace]                files directly in the folder; overwrite existing ones
                     [--package]                         the signed package instead of single files
                     [--no-mark]                         Windows: without the mark "from the internet"
          windfang verify <package>                      check a signed package, without a server
                     [--fingerprint <fingerprint>]       and that it comes from this server

          windfang status [--json]                       state of the server and its scanners, for monitoring
          windfang scanner test [name]                   self-test and limit test of one scanner or all

          windfang admin reset-password [name]           set a new password and lift a lock
                     [--generate]                        create a password and show it instead of asking
                     [--make-administrator]              give the account the administrator role
          windfang audit verify                          recalculate the chain of the audit log
          windfang backup [--output <file>]              back up SQLite while the server runs
                     [--include-key]                     put the master key into the backup
          windfang restore <file>                        restore a backup (stop the server first)
          windfang restore --after-pg-restore            PostgreSQL: required after pg_restore, before the server starts
          windfang certificate create [--name <host>]…   self-signed HTTPS certificate for the management [--days 825]
          windfang certificate access --name <host>…     certificate authority and certificate for the office and the plant side
          windfang service install|uninstall             Windows service or systemd unit [--user <account>, Linux only]
          windfang --info                                version, data folder and addresses
          windfang --version

        Options for send and fetch
          --key-file <file>          file with the key of an API client; otherwise WINDFANG_API_KEY. Never as an argument
          --ca <file>                certificate authority of the server (windfang-ca.crt), if this computer does not know it

        Options for the server
          --data <folder>            data folder
          --urls <a;b>               addresses of the management, e.g. http://127.0.0.1:9340 or https://*:9443
          --office-urls <a;b>        addresses of the office side, https://*:9341 by default; none = closed
          --plant-urls <a;b>         addresses of the plant side, https://*:9342 by default; none = closed
          --database <kind>          sqlite or postgresql (connection in WINDFANG_DATABASE_CONNECTION_STRING)
          --certificate <file>       HTTPS certificate of the management (PFX or PEM), with --certificate-key <file>
          --trusted-proxies <a;b>    addresses of the reverse proxies, e.g. 10.0.0.5
          --log-level <level>        trace, debug, information, warning, error

        Exit codes
          0  done; status: everything is fine
          1  failed, the reason is on the error output
          2  wrong call
          3  status only: something needs attention
          4  status only: serious problem, or the server is not running
          5  send --wait only: held, because something could not be checked
          6  send --wait only: blocked, declined, withdrawn or expired

        The same settings go into windfang.json in the data folder and into WINDFANG_… variables; the command line wins.
        Details: docs/command-line.md, docs/automation.md
        """;

    /// <summary>So lange darf das letzte Lebenszeichen eines Servers her sein; gemeldet wird alle acht Sekunden.</summary>
    private static readonly TimeSpan Alive = TimeSpan.FromSeconds(30);

    private const int Attention = 3, Critical = 4;

    private static readonly string[] Switches = ["demo", "info", "version", "help", "include-key", "make-administrator", "generate", "after-pg-restore", "json", "wait", "flat", "replace", "package", "no-mark"];

    /// <summary>Optionen mit Wert und ihre Entsprechung in <c>windfang.json</c> (leer = nur für den Befehl).</summary>
    private static readonly Dictionary<string, string> Valued = new(StringComparer.Ordinal)
    {
        ["data"] = "", ["urls"] = "urls", ["office-urls"] = "officeUrls", ["plant-urls"] = "plantUrls", ["database"] = "database.kind", ["certificate"] = "https.certificate", ["certificate-key"] = "https.key",
        ["trusted-proxies"] = "trustedProxies", ["log-level"] = "log.level", ["output"] = "", ["name"] = "", ["days"] = "", ["user"] = "",
        ["language"] = "", ["server"] = "", ["route"] = "", ["reason"] = "", ["subject"] = "", ["then"] = "", ["timeout"] = "", ["sha256"] = "", ["settle"] = "", ["to"] = "", ["shipment"] = "", ["fingerprint"] = "",
        ["key-file"] = "", ["ca"] = "",
    };

    /// <summary>Befehle für Rechner der Büro- und Anlagenseite. Sie brauchen keinen Server auf diesem Rechner und fassen seinen Datenordner nicht an.</summary>
    private static readonly HashSet<string> Remote = ["send", "fetch", "verify"];

    /// <summary>Der Server als Dienst.</summary>
    internal static ServiceSetup Service { get; } = new()
    {
        Name = ServerHost.ServiceName, Unit = ServerHost.ServiceName, DisplayName = ProductInfo.Name, Description = "Windfang – Dateischleuse zwischen Büro- und Anlagennetz", State = "ictbaden/windfang", DefaultFolder = DataFolder.DefaultPath(),
        Hint = folder => $"Einrichtungscode beim ersten Start: {Path.Combine(folder, SetupService.CodeFile)}",
    };

    public static async Task<int> RunAsync(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            var arguments = Arguments.Parse(args, Switches, Valued);
            if (arguments.Has("help"))
            {
                Console.WriteLine(Help);
                return 0;
            }
            if (arguments.Has("version"))
            {
                Console.WriteLine($"{ProductInfo.Name} {ProductInfo.Version}{(ProductInfo.Commit is null ? "" : $" ({ProductInfo.Commit})")}");
                return 0;
            }
            if (arguments.Has("info")) return Info(arguments);
            try
            {
                return await RunAsync(arguments);
            }
            finally
            {
                if (arguments.Words is [not "service" and var command, ..] && !Remote.Contains(command)) GiveBack(arguments);
            }
        }
        catch (Exception ex) when (ReportToWindows(ex))
        {
            throw; // kommt nie vor: ReportToWindows vermerkt nur und lässt die Behandlung unten entscheiden
        }
        catch (UsageException ex)
        {
            Console.Error.WriteLine($"{ex.Message} Aufruf und Optionen: windfang --help");
            return 2;
        }
        catch (ConfigurationException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
        catch (ApiException ex)
        {
            Console.Error.WriteLine(Explain(ex));
            return 1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    /// <summary>Ein Fehler der Module als Satz statt als Textschlüssel, mit seinem Code; darunter je Feld, was nicht passt.</summary>
    private static string Explain(ApiException problem)
    {
        var texts = ConsoleTexts();
        var fields = (problem.Fields ?? new Dictionary<string, IReadOnlyList<FieldError>>()).SelectMany(f => f.Value.Select(e => $"  {f.Key}: {TextArgs.Get(texts, "de", e.Key, e.Args)}")).ToList();
        // „Bitte die markierten Eingaben prüfen“ hilft an einer Konsole nicht: Dort steht nichts markiert.
        var first = problem.Code == CommonErrors.Invalid.Code && fields.Count > 0 ? $"Eine Angabe passt nicht ({problem.Code}):" : $"{TextArgs.Get(texts, "de", problem.Key, problem.Args)} ({problem.Code})";
        return string.Join(Environment.NewLine, [first, .. fields]);
    }

    /// <summary>
    /// Ein Windows-Dienst hat keine Konsole. Woran sein Start gescheitert ist, steht deshalb auch in der Ereignisanzeige (Windows-Protokolle › Anwendung).
    /// </summary>
    /// <returns>Immer <c>false</c>: Die Ausnahme geht unverändert weiter.</returns>
    private static bool ReportToWindows(Exception exception)
    {
        if (!OperatingSystem.IsWindows() || !WindowsServiceHelpers.IsWindowsService()) return false;
        try
        {
            System.Diagnostics.EventLog.WriteEntry(ServerHost.ServiceName, exception is ApiException problem ? Explain(problem) : exception is ConfigurationException ? exception.Message : exception.ToString(), System.Diagnostics.EventLogEntryType.Error);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or InvalidOperationException or System.ComponentModel.Win32Exception or ArgumentException)
        {
            // ohne eingerichtete Quelle geht es nicht; der Dienst scheitert dann wie bisher
        }
        return false;
    }

    private static Task<int> RunAsync(Arguments args) => args.Words switch
    {
        [] => ServeAsync(args),
        ["send", var source] => SendAsync(args, source),
        ["send"] => throw new UsageException("Zu send fehlt die Datei oder der Ordner."),
        ["fetch"] => FetchAsync(args),
        ["verify", var package] => VerifyPackageAsync(args, package),
        ["verify"] => throw new UsageException("Zu verify fehlt das Paket."),
        ["status"] => StatusAsync(args),
        ["scanner", "test"] => TestScannersAsync(args, null),
        ["scanner", "test", var name] => TestScannersAsync(args, name),
        ["admin", "reset-password"] => ResetPasswordAsync(args, null),
        ["admin", "reset-password", var name] => ResetPasswordAsync(args, name),
        ["audit", "verify"] => VerifyAsync(args),
        ["backup"] => BackupAsync(args),
        ["restore", var file] => RestoreAsync(args, file),
        ["certificate", "create"] => Task.FromResult(CreateCertificate(args)),
        ["certificate", "access"] => Task.FromResult(CreateAccessCertificate(args)),
        ["service", "install"] => Task.FromResult(Service.Install(Options(args).DataFolder, args.Value("user"), args.CheckAllUsed)),
        ["service", "uninstall"] => Task.FromResult(Service.Uninstall(args.CheckAllUsed)),
        ["restore"] when args.Has("after-pg-restore") => AfterPgRestoreAsync(args),
        ["restore"] => throw new UsageException("Zu restore fehlt die Datei der Sicherung."),
        _ => throw new UsageException($"Den Befehl „{string.Join(' ', args.Words)}“ gibt es nicht."),
    };

    /// <summary>Nach einem Befehl mit sudo: Was dabei im Datenordner entstanden ist, gehört wieder dem Dienst.</summary>
    private static void GiveBack(Arguments args)
    {
        try
        {
            UnixOwner.GiveBack(Options(args).DataFolder);
        }
        catch (ConfigurationException)
        {
            // daran ist schon der Befehl gescheitert
        }
    }

    private static WindfangOptions Options(Arguments args) => Configuration.Load(args.Value("data"), args.Overrides);

    private static async Task<int> ServeAsync(Arguments args)
    {
        string? temporary = null;
        WindfangOptions options;
        if (args.Has("demo"))
        {
            // Die Demo liest weder die eingerichtete Konfiguration noch die Umgebung: Sie darf nie echte Daten berühren.
            var folder = args.Value("data") ?? (temporary = Path.Combine(Path.GetTempPath(), $"windfang-demo-{Environment.ProcessId}"));
            if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any()) throw new ConfigurationException($"Die Demo braucht einen leeren Ordner: {folder}");
            var overrides = new Dictionary<string, string>(args.Overrides);
            overrides.TryAdd("officeUrls", "http://127.0.0.1:9341");
            overrides.TryAdd("plantUrls", "http://127.0.0.1:9342");
            options = Configuration.Load(folder, overrides, _ => null) with { Demo = true, DemoLanguage = DemoLanguage(args.Value("language")) };
            if (!Sides.All.SelectMany(options.UrlsOf).All(WindfangOptions.IsLoopback)) throw new ConfigurationException("Die Demo hat bekannte Kennwörter und hört deshalb nur auf dem eigenen Rechner (127.0.0.1).");
            if (options.Database.Kind != DatabaseKind.Sqlite) throw new ConfigurationException("Die Demo läuft nur mit SQLite.");
        }
        else
        {
            options = Options(args);
        }
        args.CheckAllUsed();
        try
        {
            await using var app = ServerHost.Build(options);
            try
            {
                await app.StartAsync();
            }
            catch (IOException ex) when (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
                throw new ConfigurationException($"Die Adresse ist schon belegt ({string.Join(", ", Sides.All.SelectMany(options.UrlsOf))}). Läuft der Server bereits? Andere Adressen mit --urls, --office-urls und --plant-urls.");
            }
            Announce(app, options, temporary is null);
            await app.WaitForShutdownAsync();
            return 0;
        }
        finally
        {
            if (temporary is not null) DeleteQuietly(temporary);
        }
    }

    /// <summary>Sprache der Beispieldaten: die verlangte, sonst die des Systems, sonst Englisch.</summary>
    private static string DemoLanguage(string? wanted) => wanted is null
        ? ProductInfo.MatchLanguage(System.Globalization.CultureInfo.CurrentUICulture.Name) ?? "en"
        : ProductInfo.MatchLanguage(wanted) ?? throw new UsageException($"Die Sprache „{wanted}“ gibt es nicht. Möglich sind {string.Join(", ", ProductInfo.Languages)}.");

    /// <param name="app">Laufender Server.</param>
    /// <param name="options">Einstellungen.</param>
    /// <param name="stays">Der Datenordner bleibt nach dem Ende liegen; nur einen selbst angelegten löscht die Demo.</param>
    private static void Announce(WebApplication app, WindfangOptions options, bool stays)
    {
        var listeners = app.Services.GetRequiredService<Listeners>();
        var addresses = listeners.Addresses(Side.Management);
        app.Logger.LogInformation("Windfang {Version} läuft. Büro: {Office}. Anlage: {Plant}. Verwaltung: {Addresses}", ProductInfo.Version, Join(listeners.Addresses(Side.Office)), Join(listeners.Addresses(Side.Plant)), Join(addresses));
        if (options.Demo)
        {
            // Wer die Demo ausprobiert, liest zuerst diese Zeilen: Sie stehen in ihrer Sprache, anders als die übrigen Meldungen der Konsole.
            var texts = app.Services.GetRequiredService<ITexts>();
            var demo = new DemoTexts(texts, options.DemoLanguage);
            string Name(Side side) => texts.Get(options.DemoLanguage, "ui.side." + EnumText.Of(side));
            Console.WriteLine($"""

                Demo   {(stays ? demo.Get("console.keep", ("folder", options.DataFolder)) : demo["console.stop"])}
                {string.Join(Environment.NewLine, Sides.All.Where(s => listeners.Addresses(s).Count > 0).Select(s => $"  {listeners.Addresses(s)[0]}   {Name(s)}"))}
                {demo.Get("console.accounts", ("password", DemoAccounts.Password))}
                {string.Join(Environment.NewLine, DemoAccounts.All.Select(a => $"  {a.UserName,-8} {texts.Get(options.DemoLanguage, "security.role." + a.Role)} ({string.Join(", ", a.Sides.Select(Name))})"))}

                """);
        }
        else if (app.Services.GetRequiredService<ServerStart>().SetupCode is { } code)
        {
            Console.WriteLine($"""

                Der Server ist noch nicht eingerichtet. Im Browser öffnen: {addresses.First()}
                Einrichtungscode: {code}

                """);
        }
    }

    private static string Join(IReadOnlyList<string> addresses) => addresses.Count == 0 ? "geschlossen" : string.Join(", ", addresses);

    /// <summary>
    /// Zustand für die Überwachung: Der Server läuft, und es gibt keine Hinweise. Module melden über Hinweise (<see cref="INoticeSource"/>) und erscheinen hier von selbst.
    /// </summary>
    private static async Task<int> StatusAsync(Arguments args)
    {
        var options = Options(args);
        var json = args.Has("json");
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var running = await IsServerRunningAsync(services);
            var texts = services.GetRequiredService<ITexts>();
            var language = json ? "en" : "de";
            var notices = (await services.GetRequiredService<NoticeService>().GetAsync(new NoticeContext(services.GetRequiredService<IAccessFactory>().System("Konsole"), false))).Where(n => n.Severity > NoticeSeverity.Info)
                .Select(n => (n.Id, n.Severity, Text: n.Text ?? TextArgs.Get(texts, language, n.Key!, n.Args))).ToList();
            var scanners = await ScannersAsync(services);
            // Fällt ein Pflicht-Scanner aus, kommt nichts mehr durch die Schleuse.
            var code = !running || notices.Any(n => n.Severity == NoticeSeverity.Critical) || scanners.Any(s => s is { Enabled: true, Required: true, Ready: false }) ? Critical : notices.Count > 0 || scanners.Any(s => s is { Enabled: true, Ready: false }) ? Attention : 0;
            if (json)
            {
                Console.WriteLine(WindfangJson.Write(new
                {
                    state = code switch { 0 => "ok", Attention => "attention", _ => "critical" }, server = new { running, version = ProductInfo.Version },
                    scanners = scanners.Select(s => new { s.Name, s.Kind, s.Required, s.Enabled, s.Ready, reason = s.Reason is null ? null : texts.Get(language, s.Reason), engine = s.EngineVersion, s.SignaturesAt, s.CheckedAt }),
                    notices = notices.Select(n => new { n.Id, severity = n.Severity, text = n.Text }),
                }));
                return code;
            }
            Console.WriteLine($"""
                Zustand:   {code switch { 0 => "in Ordnung", Attention => "etwas braucht Aufmerksamkeit", _ => "ernstes Problem" }}
                Server:    {(running ? "läuft" : "läuft nicht")}
                """);
            foreach (var scanner in scanners) Console.WriteLine($"Scanner:   {ScannerLine(texts, scanner)}");
            foreach (var (_, severity, text) in notices) Console.WriteLine($"  {(severity == NoticeSeverity.Critical ? "Kritisch" : "Warnung")}: {text}");
            return code;
        });
    }

    private static async Task<IReadOnlyList<Core.Inspection.ScannerInfo>> ScannersAsync(IServiceProvider services) =>
        services.GetService<Core.Inspection.IInspections>() is { } inspections ? [.. (await services.GetRequiredService<Db>().ReadAsync(inspections.ScannersAsync)).OrderBy(s => s.Name, StringComparer.Ordinal)] : [];

    private static string ScannerLine(ITexts texts, Core.Inspection.ScannerInfo scanner)
    {
        var state = !scanner.Enabled ? "abgeschaltet" : scanner.Ready ? "bereit" : "NICHT bereit";
        var age = scanner.SignaturesAt is { } at ? $", Signaturen {Age(DateTimeOffset.UtcNow - at)}" : scanner.Enabled ? ", Alter der Signaturen unbekannt" : "";
        return $"{scanner.Name}: {state}{(scanner.Required ? "" : ", freiwillig")}{age}{(scanner is { Enabled: true, Ready: false, Reason: { } reason } ? $". {texts.Get("de", reason)}" : "")}";
    }

    private static string Age(TimeSpan age) => age.TotalHours < 24 ? "von heute" : $"{Math.Floor(age.TotalDays):0} {(age.TotalDays < 2 ? "Tag" : "Tage")} alt";

    /// <summary>Selbsttest und Grenzproben, wie „Jetzt testen“ in der Verwaltung. Geht neben dem laufenden Server.</summary>
    private static async Task<int> TestScannersAsync(Arguments args, string? name)
    {
        var options = Options(args);
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var all = await ScannersAsync(services);
            var wanted = name is null ? all.Where(s => s.Enabled).ToList() : all.Where(s => s.Id == name || s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
            if (wanted.Count == 0) throw new ConfigurationException(all.Count == 0 ? "Es ist kein Scanner eingerichtet." : name is null ? "Alle Scanner sind abgeschaltet." : $"Einen Scanner „{name}“ gibt es nicht. Vorhanden: {string.Join(", ", all.Select(s => s.Name))}");
            var (texts, probes, ready) = (services.GetRequiredService<ITexts>(), Bridges.Scanners(services), true);
            foreach (var scanner in wanted)
            {
                Console.WriteLine($"{scanner.Name} wird geprobt; mit großen Dateien dauert das eine Minute oder länger.");
                var result = await probes.RunAsync(scanner.Id, CancellationToken.None);
                foreach (var step in result.Steps) Console.WriteLine($"  {step.Name}: {(step.Passed ? "bestanden" : "NICHT bestanden")} ({step.Duration.TotalSeconds:0.0} s){(step.Passed || step.Reason is null ? "" : $". {texts.Get("de", step.Reason)}")}");
                Console.WriteLine($"  {ScannerLine(texts, result.Scanner with { Enabled = true })}");
                ready &= result.Scanner.Ready;
            }
            return ready ? 0 : 1;
        });
    }

    private static async Task<int> SendAsync(Arguments args, string source)
    {
        var options = new SendOptions
        {
            Source = source, Route = Needed(args, "route"), Reason = Needed(args, "reason"), Subject = args.Value("subject"), VendorSha256 = args.Value("sha256") is { } sum ? Checksum(sum) : null,
            Then = args.Value("then") switch { null => AfterSending.Keep, "move" => AfterSending.Move, "delete" => AfterSending.Delete, var other => throw new UsageException($"--then: „{other}“ gibt es nicht. Möglich sind move und delete.") },
            Settle = TimeSpan.FromSeconds(args.Number("settle", 0, 3600) ?? 5),
            Wait = args.Has("wait") ? TimeSpan.FromMinutes(args.Number("timeout", 1, 60 * 24 * 31) ?? 60) : null,
        };
        return await RemoteAsync(args, server => new SendCommand(server, ConsoleTexts(), Console.Out, Console.Error).RunAsync(options));
    }

    private static async Task<int> FetchAsync(Arguments args)
    {
        var options = new FetchOptions { Route = Needed(args, "route"), To = Needed(args, "to"), Shipment = args.Value("shipment"), Package = args.Has("package"), Flat = args.Has("flat"), Replace = args.Has("replace"), Mark = !args.Has("no-mark") };
        if (options is { Replace: true, Flat: false }) throw new UsageException("--replace gibt es nur zusammen mit --flat; sonst bekommt jede Sendung ihren eigenen Ordner.");
        if (options is { Package: true, Flat: true }) throw new UsageException("--package und --flat passen nicht zusammen: Ein Paket ist eine einzige Datei.");
        return await RemoteAsync(args, server => new FetchCommand(server, options.Package ? Bridges.Packages() : null, ConsoleTexts(), Console.Out, Console.Error).RunAsync(options));
    }

    /// <summary>Öffnet die Verbindung für <c>send</c> und <c>fetch</c>. Zuerst alle Angaben prüfen, dann erst sprechen.</summary>
    private static async Task<int> RemoteAsync(Arguments args, Func<RemoteServer, Task<int>> work)
    {
        var (address, keyFile, authority) = (Needed(args, "server"), args.Value("key-file"), args.Value("ca"));
        args.CheckAllUsed();
        using var server = RemoteServer.Open(address, keyFile, authority);
        try
        {
            return await work(server);
        }
        catch (Exception ex) when (ex is RemoteException or HttpRequestException or TimeoutException)
        {
            throw new ConfigurationException(server.Explain(ex));
        }
    }

    private static async Task<int> VerifyPackageAsync(Arguments args, string path)
    {
        var fingerprint = args.Value("fingerprint");
        args.CheckAllUsed();
        if (!File.Exists(path)) throw new ConfigurationException($"Die Datei {path} gibt es nicht.");
        CheckedPackage package;
        try
        {
            package = await Bridges.Packages().CheckAsync(path, fingerprint, CancellationToken.None);
        }
        catch (ApiException ex)
        {
            throw new ConfigurationException(PackageSummary.Explain(ConsoleTexts(), ex));
        }
        PackageSummary.Write(package, ConsoleTexts(), fingerprint is not null, Console.Out);
        return 0;
    }

    private static string Needed(Arguments args, string name) => args.Value(name) ?? throw new UsageException($"Es fehlt --{name}.");

    /// <summary>Texte der Oberfläche ohne Server, für Befehle auf anderen Rechnern.</summary>
    private static Texts ConsoleTexts() => new(new WebFiles(), Microsoft.Extensions.Logging.Abstractions.NullLogger<Texts>.Instance);

    /// <summary>Prüfsumme, wie Hersteller sie angeben: mit Leerzeichen, Doppelpunkten oder in Großbuchstaben.</summary>
    private static string Checksum(string text)
    {
        var plain = string.Concat(text.Where(c => !char.IsWhiteSpace(c) && c is not (':' or '-'))).ToLowerInvariant();
        return plain.Length == 64 && plain.All(char.IsAsciiHexDigitLower) ? plain : throw new UsageException("--sha256 braucht eine SHA-256-Prüfsumme mit 64 Zeichen (0 bis 9, a bis f).");
    }

    /// <summary>SQLite: Der Server hält die Sperre des Ordners. PostgreSQL: Mindestens ein Knoten hat sich gerade gemeldet.</summary>
    private static async Task<bool> IsServerRunningAsync(IServiceProvider services)
    {
        var db = services.GetRequiredService<Db>();
        if (db.Kind == DatabaseKind.Sqlite)
        {
            using var gate = FolderLock.TryTake(services.GetRequiredService<DataFolder>());
            return gate is null;
        }
        var clock = services.GetRequiredService<Clock>();
        return await db.ReadAsync(async r => await r.ScalarAsync<long>("SELECT COUNT(*) FROM nodes WHERE seen_at > @since", new { since = await r.Dialect.NowAsync(r, clock) - (long)Alive.TotalMilliseconds })) > 0;
    }

    private static async Task<int> ResetPasswordAsync(Arguments args, string? name)
    {
        var options = Options(args);
        var (generate, makeAdministrator) = (args.Has("generate"), args.Has("make-administrator"));
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var users = services.GetRequiredService<UserService>();
            if (name is null)
            {
                var names = await users.AdministratorNamesAsync();
                if (names.Count != 1) throw new ConfigurationException($"Bitte den Anmeldenamen angeben. Administratoren: {(names.Count == 0 ? "keine" : string.Join(", ", names))}");
                name = names[0];
            }
            var password = generate ? GeneratePassword() : ReadPassword(name);
            try
            {
                await users.ResetFromConsoleAsync(name, password, makeAdministrator);
            }
            catch (ApiException ex) when (ex.Code == CommonErrors.NotFound.Code)
            {
                throw new ConfigurationException($"Ein Konto „{name}“ gibt es nicht. Administratoren: {string.Join(", ", await users.AdministratorNamesAsync())}");
            }
            Console.WriteLine($"Kennwort für „{name}“ gesetzt. Es muss bei der nächsten Anmeldung geändert werden; offene Sitzungen sind beendet.");
            if (generate) Console.WriteLine($"Kennwort: {password}");
            return 0;
        });
    }

    private static async Task<int> VerifyAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        return await WithDatabaseAsync(options, async services =>
        {
            var result = await services.GetRequiredService<AuditChain>().VerifyAsync();
            if (result.Ok)
            {
                Console.WriteLine($"In Ordnung: {result.Checked} Einträge geprüft{(result.Checked == 0 ? "" : $" ({result.FirstNumber} bis {result.LastNumber})")}.");
                if (result.LastNumber is not null) Console.WriteLine($"Prüfsumme des letzten Eintrags: {result.LastHash}");
                return 0;
            }
            Console.Error.WriteLine($"NICHT in Ordnung: Eintrag {result.Problem!.Number} {result.Problem.Kind switch
            {
                "missing" => "fehlt",
                "truncated" => "und folgende fehlen am Ende",
                "unsealed" => "am Ende ist nicht mit dem Hauptschlüssel dieses Servers versiegelt; das Ende wurde außerhalb von Windfang geändert, oder der Schlüssel ist ein anderer",
                _ => "oder sein Vorgänger wurde nachträglich verändert",
            }}. Geprüft: {result.Checked}.");
            return 1;
        });
    }

    private static async Task<int> BackupAsync(Arguments args)
    {
        var options = Options(args);
        var (output, includeKey) = (args.Value("output"), args.Has("include-key"));
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL sichert Windfang nicht selbst. Mit den Werkzeugen von PostgreSQL:\n"
                + "  pg_dump --format=custom --file=windfang.dump <Datenbank>\n"
                + $"Dazu den Hauptschlüssel sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}\nAusführlich: docs/backup.md");
        }
        return await WithDatabaseAsync(options, async services =>
        {
            var path = await services.GetRequiredService<BackupService>().CreateAsync(Actor.System("Konsole"), output, includeKey);
            Console.WriteLine($"Gesichert: {path} ({new FileInfo(path).Length / 1024.0 / 1024.0:0.0} MiB)");
            Console.WriteLine(includeKey
                ? "Die Sicherung enthält den Hauptschlüssel und damit alle gespeicherten Geheimnisse. Entsprechend verwahren."
                : $"Nicht enthalten ist der Hauptschlüssel. Ohne ihn sind gespeicherte Geheimnisse verloren; einmal getrennt sichern: {Path.Combine(options.DataFolder, MasterKey.FileName)}");
            return 0;
        });
    }

    private static async Task<int> RestoreAsync(Arguments args, string file)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.Sqlite)
        {
            throw new ConfigurationException("PostgreSQL mit seinen eigenen Werkzeugen zurückspielen (alle Windfang-Server vorher beenden):\n"
                + "  pg_restore --clean --if-exists --no-owner --single-transaction --dbname=<Datenbank> windfang.dump\n"
                + "Danach und vor dem ersten Start: windfang restore --after-pg-restore\nAusführlich: docs/backup.md");
        }
        var folder = new DataFolder(options.DataFolder);
        using var gate = FolderLock.TryTake(folder) ?? throw new ConfigurationException("Der Server läuft noch. Bitte zuerst beenden.");
        string? vault;
        var result = await BackupService.RestoreAsync(Path.GetFullPath(file), folder, ServerHost.Modules, options, new Clock(TimeProvider.System));
        await using (var services = ServerHost.BuildServices(options))
        {
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunPendingAsync(Actor.System("Konsole"));
            vault = await VaultProblemAsync(services);
        }
        Console.WriteLine($"Zurückgespielt: Stand vom {result.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} (Version {result.Version}). Der Server kann wieder starten.");
        foreach (var note in result.Notes) Console.WriteLine(note);
        if (vault is not null) Console.WriteLine($"Achtung: {vault}");
        return 0;
    }

    /// <summary>
    /// PostgreSQL wird mit seinen eigenen Werkzeugen zurückgespielt. Was der alte Stand noch vorhatte, darf danach nicht von selbst weiterlaufen.
    /// </summary>
    private static async Task<int> AfterPgRestoreAsync(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        if (options.Database.Kind != DatabaseKind.PostgreSql) throw new ConfigurationException("Diesen Schritt gibt es nur mit PostgreSQL. SQLite: windfang restore <datei>");
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        string? vault;
        try
        {
            if (!await db.ReadAsync(r => r.Dialect.TableExistsAsync(r, "schema_migrations"))) throw new ConfigurationException("In dieser Datenbank gibt es keine Tabellen von Windfang. Zuerst pg_restore ausführen.");
            await services.GetRequiredService<Migrator>().RunAsync();
            await services.GetRequiredService<RestoreCleanupService>().RunAfterForeignRestoreAsync(Actor.System("Konsole"));
            vault = await VaultProblemAsync(services);
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException(db.IsFull(ex) ? "Der Datenträger der Datenbank ist voll. Erst Platz schaffen, dann den Befehl wiederholen." : $"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
        Console.WriteLine("Aufgeräumt: Sitzungen beendet, Alleinrechte gelöst, offene Arbeiten des alten Standes angehalten. Die Server können wieder starten.");
        if (vault is not null) Console.WriteLine($"Achtung: {vault}");
        return 0;
    }

    /// <summary>Fehlt nach dem Zurückspielen der richtige Tresor, steht hier, was zu tun ist; sonst <c>null</c>.</summary>
    private static async Task<string?> VaultProblemAsync(IServiceProvider services)
    {
        var notices = await services.GetRequiredService<NoticeService>().GetAsync(new NoticeContext(services.GetRequiredService<IAccessFactory>().System("Konsole"), false));
        return notices.FirstOrDefault(n => n.Id == "vault.folder") is { } notice ? TextArgs.Get(services.GetRequiredService<ITexts>(), "de", notice.Key!, notice.Args) : null;
    }

    private static int CreateCertificate(Arguments args)
    {
        var options = Options(args);
        var names = args.Values("name");
        var days = args.Number("days", 1, 3650) ?? 825;
        args.CheckAllUsed();
        if (names.Count == 0) names = [.. new[] { Dns.GetHostName(), "localhost", "127.0.0.1", "::1" }.Distinct(StringComparer.OrdinalIgnoreCase)];
        foreach (var name in names)
        {
            if (Uri.CheckHostName(name) == UriHostNameType.Unknown) throw new ConfigurationException($"„{name}“ ist weder Rechnername noch IP-Adresse.");
        }
        var folder = new DataFolder(options.DataFolder);
        var path = folder.Path(CertificateHolder.DefaultFile);
        if (File.Exists(path)) throw new ConfigurationException($"Es gibt schon ein Zertifikat: {path}. Zum Ersetzen vorher löschen.");
        DataFolder.WritePrivateFile(path, CertificateHolder.CreateSelfSigned(names, DateTimeOffset.UtcNow, days));
        Console.WriteLine($"""
            Zertifikat angelegt: {path}
            Gilt {days} Tage für: {string.Join(", ", names)}
            Der Server benutzt es, sobald eine https-Adresse eingetragen ist, z. B. in {Configuration.FileName}: "urls": ["https://*:9443"]
            Browser warnen, bis das Zertifikat auf den Rechnern als vertrauenswürdig eingetragen ist. Für den Betrieb besser eines der eigenen Zertifizierungsstelle verwenden.
            """);
        return 0;
    }

    private static int CreateAccessCertificate(Arguments args)
    {
        var options = Options(args);
        var names = args.Values("name");
        args.CheckAllUsed();
        if (names.Count == 0) throw new UsageException("Mit --name die Namen angeben, unter denen Büro und Anlage den Server erreichen; mehrere sind möglich.");
        if (names.FirstOrDefault(n => !ClientAuthority.IsName(n)) is { } wrong) throw new ConfigurationException($"„{wrong}“ ist weder Rechnername noch IP-Adresse.");
        if (options.AccessNames.Count > 0 || !options.IssuesCertificate) throw new ConfigurationException("Das Zertifikat für Büro und Anlage steht in der Konfiguration (accessNames, officeHttps, plantHttps); dort ändern.");
        using var services = ServerHost.BuildServices(options);
        var issued = services.GetRequiredService<ClientAuthority>().Create(names);
        Console.WriteLine($"""
            Zertifikat für Büro und Anlage angelegt, gültig bis {issued.NotAfter.ToLocalTime():yyyy-MM-dd} für: {string.Join(", ", issued.Names)}
            Es erneuert sich von selbst. Auf die Rechner beider Seiten gehört das Zertifikat der Stelle: {Path.Combine(options.DataFolder, DataFolder.CertificatesName, ClientAuthority.AuthorityFile)}
            Ein laufender Server benutzt es ab seinem nächsten Start.
            """);
        return 0;
    }

    private static int Info(Arguments args)
    {
        var options = Options(args);
        args.CheckAllUsed();
        Console.WriteLine($"""
            {ProductInfo.Name} {ProductInfo.Version}{(ProductInfo.Commit is null ? "" : $" ({ProductInfo.Commit})")}
            Datenordner:  {options.DataFolder}
            Datenbank:    {(options.Database.Kind == DatabaseKind.Sqlite ? "SQLite" : "PostgreSQL")}
            Büro:         {Join(options.OfficeUrls)}
            Anlage:       {Join(options.PlantUrls)}
            Verwaltung:   {Join(options.Urls)}
            """);
        return 0;
    }

    /// <summary>
    /// Öffnet eine vorhandene Datenbank. Läuft kein Server, wird sie vorher auf den Stand dieses Programms gebracht; läuft einer, hat er
    /// das schon getan. Die Alleinnutzung des Ordners gilt nur für diese Vorbereitung: Der Server soll starten können, auch während eine
    /// lange Sicherung oder Prüfung läuft.
    /// </summary>
    private static async Task<int> WithDatabaseAsync(WindfangOptions options, Func<IServiceProvider, Task<int>> work)
    {
        if (options.Database.Kind == DatabaseKind.Sqlite && !File.Exists(Path.Combine(options.DataFolder, DatabaseOptions.SqliteFileName)))
        {
            throw new ConfigurationException($"In diesem Ordner gibt es keine Datenbank von Windfang: {options.DataFolder}. Anderer Ordner mit --data.");
        }
        await using var services = ServerHost.BuildServices(options);
        var db = services.GetRequiredService<Db>();
        try
        {
            if (options.Database.Kind == DatabaseKind.Sqlite)
            {
                using var gate = FolderLock.TryTake(services.GetRequiredService<DataFolder>());
                if (gate is not null) await services.GetRequiredService<Migrator>().RunAsync(() => services.GetRequiredService<BackupService>().BeforeUpgradeAsync());
            }
            return await work(services);
        }
        catch (ApiException ex) when (ex.Fields is null)
        {
            throw new ConfigurationException($"{Explain(services, ex.ToInfo())}");
        }
        catch (Exception ex) when (db.IsUnavailable(ex))
        {
            throw new ConfigurationException(db.IsFull(ex) ? "Der Datenträger der Datenbank ist voll. Erst Platz schaffen, dann den Befehl wiederholen." : $"Die Datenbank ist nicht erreichbar: {ex.Message}");
        }
    }

    /// <summary>Text eines Fehlers wie in der Oberfläche; die Konsole spricht Deutsch.</summary>
    private static string Explain(IServiceProvider services, ErrorInfo error) => $"{TextArgs.Get(services.GetRequiredService<ITexts>(), "de", error.Key, error.Args)} ({error.Code})";

    private static string ReadPassword(string name)
    {
        if (Console.IsInputRedirected) return Console.In.ReadLine() ?? "";
        var password = ReadHidden($"Neues Kennwort für „{name}“: ");
        return ReadHidden("Noch einmal: ") == password ? password : throw new ConfigurationException("Die Eingaben stimmen nicht überein.");
    }

    private static string ReadHidden(string prompt)
    {
        Console.Write(prompt);
        var text = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter) break;
            if (key.Key == ConsoleKey.Backspace && text.Length > 0) text.Length--;
            else if (!char.IsControl(key.KeyChar)) text.Append(key.KeyChar);
        }
        Console.WriteLine();
        return text.ToString();
    }

    /// <summary>Kennwort, das jede einstellbare Regel erfüllt und sich ohne Verwechslungen abtippen lässt.</summary>
    internal static string GeneratePassword()
    {
        const string letters = "abcdefghijkmnpqrstuvwxyz";
        const string capitals = "ABCDEFGHJKLMNPQRSTUVWXYZ";
        const string digits = "23456789";
        while (true)
        {
            var password = string.Join('-', Enumerable.Range(0, 6).Select(_ => RandomNumberGenerator.GetString(letters + capitals + digits, 4)));
            if (password.Any(char.IsAsciiLetterLower) && password.Any(char.IsAsciiLetterUpper) && password.Any(char.IsAsciiDigit)) return password;
        }
    }

    private static void DeleteQuietly(string folder)
    {
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"Der Ordner der Demo ließ sich nicht löschen: {folder}");
        }
    }
}
