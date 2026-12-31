// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Windfang.Commands;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Demo;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests.Hosting;

/// <summary>Befehle der Konsole, mit dem echten Programm in eigenen Prozessen.</summary>
public sealed class CommandLineTests
{
    [Fact]
    public async Task Help_version_and_wrong_calls()
    {
        Assert.Contains("reset-password", (await RunAsync(0, null, "--help")).Output);
        Assert.Contains(ProductInfo.Version, (await RunAsync(0, null, "--version")).Output);
        Assert.Contains("--gibtesnicht", (await RunAsync(2, null, "--gibtesnicht")).Error);
        Assert.Contains("fliegen", (await RunAsync(2, null, "fliegen")).Error);
        using var folder = new TempFolder();
        Assert.Contains("keine Datenbank", (await RunAsync(1, null, "audit", "verify", "--data", folder.Path)).Error);
        Assert.Contains("--days", (await RunAsync(2, null, "audit", "verify", "--data", folder.Path, "--days", "3")).Error);
        Assert.Contains("pg_dump", (await RunAsync(1, null, "backup", "--data", folder.Path, "--database", "postgresql")).Error);
        Assert.Contains("127.0.0.1", (await RunAsync(1, null, "--demo", "--urls", "http://*:0")).Error);
        Assert.Contains("127.0.0.1", (await RunAsync(1, null, "--demo", "--office-urls", "https://*:0")).Error);
        Assert.Contains("officeUrls", (await RunAsync(1, null, "--info", "--data", folder.Path, "--office-urls", "http://*:9341")).Error); // nie unverschlüsselt im Netz
        Assert.Contains("zh-Hans", (await RunAsync(2, null, "--demo", "--language", "tlh")).Error);
        Assert.Contains("--language", (await RunAsync(2, null, "--info", "--data", folder.Path, "--language", "en")).Error);
    }

    [Fact]
    public async Task Reset_verify_backup_and_restore()
    {
        await using var server = await WindfangFixture.StartAsync();
        await server.CreateUserAsync("lena");
        var data = server.Options.DataFolder;

        // im laufenden Betrieb
        Assert.Contains("In Ordnung", (await RunAsync(0, null, "audit", "verify", "--data", data)).Output);
        var output = (await RunAsync(0, null, "admin", "reset-password", "--data", data, "--generate")).Output;
        var password = output.Split('\n').Single(l => l.StartsWith("Kennwort: ", StringComparison.Ordinal))[10..].Trim();
        await server.SignInAsync("admin", password);
        await RunAsync(0, "Von-Der-Konsole-7\n", "admin", "reset-password", "lena", "--data", data);
        await server.SignInAsync("lena", "Von-Der-Konsole-7");
        var refused = (await RunAsync(1, "kurz\n", "admin", "reset-password", "lena", "--data", data)).Error;
        Assert.Contains("Mindestens", refused, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("security.password", refused);
        Assert.Contains("admin", (await RunAsync(1, "Von-Der-Konsole-7\n", "admin", "reset-password", "niemand", "--data", data)).Error);
        var file = Path.Combine(data, "sicherung.zip");
        await RunAsync(0, null, "backup", "--output", file, "--data", data);
        Assert.Contains("läuft noch", (await RunAsync(1, null, "restore", file, "--data", data)).Error);
        await server.CreateUserAsync("spaeter");

        await server.StopAsync();
        Assert.Contains("Zurückgespielt", (await RunAsync(0, null, "restore", file, "--data", data)).Output);
        await server.RestartAsync();
        var names = (await server.Get<UserService>().ListAsync(server.System, new ListQuery())).Items.Select(u => u.UserName);
        Assert.Equal(["admin", "lena"], names.Order());
        Assert.Equal(1, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM audit_log WHERE action = 'backup.restored'")));

        await server.Db.WriteAsync(tx => tx.ExecuteAsync("UPDATE audit_log SET action = 'x' WHERE number = 2"));
        Assert.Contains("Eintrag 2", (await RunAsync(1, null, "audit", "verify", "--data", data)).Error);
    }

    [Fact]
    public async Task The_state_is_reported_for_monitoring()
    {
        await using var server = await WindfangFixture.StartAsync();
        var data = server.Options.DataFolder;
        string[] addresses = ["--office-urls", "http://127.0.0.1:0", "--plant-urls", "http://127.0.0.1:0"]; // wie der Testserver; sonst warnt der Befehl vor dem fehlenden Zertifikat
        Assert.Contains("in Ordnung", (await RunAsync(0, null, ["status", "--data", data, .. addresses])).Output);
        // Das Laufwerk des Tresors fehlt: Der leere Ordner ist nicht der Tresor.
        var vault = Path.Combine(data, "tresor");
        Directory.Move(vault, vault + "-weg");
        Directory.CreateDirectory(vault);
        Assert.Contains("tresor-kennung", (await RunAsync(4, null, ["status", "--data", data, .. addresses])).Output);
        Directory.Delete(vault);
        Directory.Move(vault + "-weg", vault);
        await server.StopAsync();
        var status = JsonNode.Parse((await RunAsync(4, null, ["status", "--json", "--data", data, .. addresses])).Output)!;
        Assert.Equal(("critical", false), ((string)status["state"]!, (bool)status["server"]!["running"]!));
    }

    [Fact]
    public async Task Commands_for_other_computers_say_what_is_missing()
    {
        using var folder = new TempFolder();
        var file = folder.File("rezept.csv");
        File.WriteAllText(file, "1");
        string[] send = ["send", file, "--server", "https://127.0.0.1:1", "--route", "Rezepte", "--reason", "Umstellung"];
        Assert.Contains("--reason", (await RunAsync(2, null, "send", file, "--route", "Rezepte")).Error);
        Assert.Contains("--key-file", (await RunAsync(2, null, send)).Error);
        Assert.Contains("--key", (await RunAsync(2, null, [.. send, "--key", "wfg_geheim"])).Error); // Schlüssel nie als Argument
        Assert.Contains("--then", (await RunAsync(2, null, [.. send, "--then", "fliegen"])).Error);
        Assert.Contains("--timeout", (await RunAsync(2, null, [.. send, "--timeout", "5"])).Error); // nur mit --wait
        Assert.Contains("--sha256", (await RunAsync(2, null, [.. send, "--sha256", "abc"])).Error);
        Assert.Contains("--flat", (await RunAsync(2, null, "fetch", "--server", "https://127.0.0.1:1", "--route", "Rezepte", "--to", folder.Path, "--replace")).Error);
        Assert.Contains("Paket", (await RunAsync(2, null, "verify")).Error);
        Assert.Contains("gibt es nicht", (await RunAsync(1, null, "verify", folder.File("fehlt.zip"))).Error);
    }

    [Fact]
    public async Task Without_a_scanner_there_is_nothing_to_test()
    {
        await using var server = await WindfangFixture.StartAsync();
        Assert.Contains("kein Scanner", (await RunAsync(1, null, "scanner", "test", "--data", server.Options.DataFolder)).Error);
    }

    [Fact]
    public async Task A_certificate_is_created_once()
    {
        using var folder = new TempFolder();
        await RunAsync(0, null, "certificate", "create", "--data", folder.Path, "--name", "schleuse.example", "--name", "10.0.0.4", "--days", "10");
        Assert.True(File.Exists(folder.File(CertificateHolder.DefaultFile)));
        Assert.Contains("schon ein Zertifikat", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path)).Error);
        Assert.Contains("weder Rechnername", (await RunAsync(1, null, "certificate", "create", "--data", folder.Path, "--name", "a b")).Error);
    }

    [Fact]
    public async Task The_certificate_for_both_sides_comes_from_the_console_too()
    {
        using var folder = new TempFolder();
        var info = (await RunAsync(0, null, "--info", "--data", folder.Path, "--office-urls", "none")).Output;
        Assert.Matches("Büro: +geschlossen", info);
        Assert.Contains("https://*:9342", info);
        Assert.Contains("--name", (await RunAsync(2, null, "certificate", "access", "--data", folder.Path)).Error);
        Assert.Contains("ca.crt", (await RunAsync(0, null, "certificate", "access", "--data", folder.Path, "--name", "schleuse.example")).Output);
        Assert.True(File.Exists(Path.Combine(folder.Path, DataFolder.CertificatesName, ClientAuthority.ServerFile)));
        var refused = (await RunAsync(1, null, "certificate", "access", "--data", folder.Path, "--name", "anders.example")).Error; // ein Satz, kein Textschlüssel
        Assert.Contains("WFG-1043", refused);
        Assert.Contains("schleuse.example", refused);
        Assert.DoesNotContain("security.certificate", refused);
    }

    [Fact]
    public async Task The_demo_starts_with_the_accounts_it_prints()
    {
        using var folder = new TempFolder();
        using var process = Start("--demo", "--language", "en", "--urls", "http://127.0.0.1:0", "--office-urls", "http://127.0.0.1:0", "--plant-urls", "http://127.0.0.1:0", "--data", folder.Path);
        try
        {
            var addresses = new Dictionary<Side, string>();
            var text = new StringBuilder();
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            while (await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                text.AppendLine(line);
                foreach (var (side, name) in new[] { (Side.Office, "Office side"), (Side.Plant, "Plant side"), (Side.Management, "Administration") })
                {
                    if (line.StartsWith("  http://", StringComparison.Ordinal) && line.EndsWith("   " + name, StringComparison.Ordinal)) addresses[side] = line.Trim().Split(' ')[0];
                }
                if (line.TrimStart().StartsWith(DemoAccounts.Viewer, StringComparison.Ordinal)) break;
            }
            Assert.Equal(Sides.All.Count, addresses.Values.Distinct().Count());
            Assert.Contains("Password for all accounts: " + DemoAccounts.Password, text.ToString());
            Assert.Contains(folder.Path, text.ToString()); // ein eigener Ordner bleibt nach dem Ende liegen
            Assert.DoesNotContain("the data is gone", text.ToString());
            foreach (var account in DemoAccounts.All)
            {
                foreach (var side in Sides.All)
                {
                    using var client = new HttpClient { BaseAddress = new Uri(addresses[side]) };
                    client.DefaultRequestHeaders.Add("X-Windfang", "1");
                    using var response = await client.PostAsJsonAsync("/api/v1/session", new { userName = account.UserName, password = DemoAccounts.Password }, limit.Token);
                    Assert.Equal(account.Sides.Contains(side) ? System.Net.HttpStatusCode.OK : System.Net.HttpStatusCode.Unauthorized, response.StatusCode);
                    var info = (await client.GetFromJsonAsync<JsonObject>("/api/v1/info", limit.Token))!;
                    Assert.Equal((EnumText.Of(side), "Plant South", true), ((string)info["side"]!, (string)info["instanceName"]!, (bool)info["demo"]!));
                }
            }

            // Nach außen geht nichts, auch nicht auf Verlangen.
            Assert.Throws<IOException>(() => new WindfangOptions { Demo = true, DataFolder = folder.Path }.RequireReachable("mail.example.com"));
            new WindfangOptions { Demo = true, DataFolder = folder.Path }.RequireReachable("127.0.0.1");
        }
        finally
        {
            process.Kill();
            await process.WaitForExitAsync();
        }
    }

    [Fact]
    public void Generated_passwords_satisfy_every_rule()
    {
        var strict = new PasswordSettings { MinLength = 20, RequireDigit = true, RequireMixedCase = true, RequireSymbol = true };
        for (var i = 0; i < 50; i++)
        {
            var validation = new Validation();
            PasswordRules.Check(validation, "password", CommandLine.GeneratePassword(), "admin", strict);
            Assert.True(validation.Ok);
        }
    }

    [Fact]
    public void Service_definitions_quote_paths()
    {
        var create = CommandLine.Service.WindowsCommands(@"C:\Program Files\Windfang\windfang.exe", @"D:\Meine Daten")[0];
        Assert.Contains(@"""C:\Program Files\Windfang\windfang.exe"" --data ""D:\Meine Daten""", create);
        Assert.Contains(@"NT SERVICE\ictbaden-windfang", create);
        var unit = CommandLine.Service.UnitText("/opt/windfang/windfang", "/srv/meine daten", "schleuse");
        Assert.Contains("ExecStart=/opt/windfang/windfang --data \"/srv/meine daten\"\n", unit);
        Assert.Contains("User=schleuse", unit);
        Assert.Contains("\nTimeoutStartSec=infinity\n", unit); // sonst bricht systemd eine lange Aktualisierung der Datenbank ab
        Assert.Throws<ConfigurationException>(() => CommandLine.Service.UnitText("/opt/windfang/windfang", "/srv/daten", null));
        Assert.Contains("DynamicUser=yes", CommandLine.Service.UnitText("/opt/windfang/windfang", DataFolder.DefaultPath(), null));
    }

    [Fact]
    public void The_packaged_unit_matches_the_one_of_the_command()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Windfang.slnx"))) folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!;
        static string[] Lines(IEnumerable<string> unit) => [.. unit.Where(l => l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("ExecStart=", StringComparison.Ordinal))];
        var packaged = File.ReadAllLines(Path.Combine(folder, "packaging", "ictbaden-windfang.service"));
        Assert.Equal(Lines(CommandLine.Service.UnitText("/opt/ictbaden/windfang/windfang", DataFolder.DefaultPath(), null).Split('\n')), Lines(packaged));
        Assert.Contains("ExecStart=/opt/ictbaden/windfang/windfang --data /var/lib/ictbaden/windfang", packaged);
    }

    private static async Task<(string Output, string Error)> RunAsync(int exitCode, string? input, params string[] arguments)
    {
        using var process = Start(arguments);
        if (input is not null) await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill();
            throw;
        }
        var result = (await output, await error);
        Assert.True(process.ExitCode == exitCode, $"{string.Join(' ', arguments)}: Rückgabe {process.ExitCode} statt {exitCode}\n{result.Item1}\n{result.Item2}");
        return result;
    }

    private static Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo("dotnet") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, StandardInputEncoding = new UTF8Encoding(false), UseShellExecute = false };
        start.ArgumentList.Add(typeof(CommandLine).Assembly.Location);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        foreach (var name in Configuration.EnvironmentNames) start.Environment.Remove(name);
        return Process.Start(start)!;
    }
}
