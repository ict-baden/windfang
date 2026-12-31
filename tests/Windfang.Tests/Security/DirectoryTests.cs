// SPDX-License-Identifier: MIT
using System.Formats.Asn1;
using System.Net;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Core.Security.Ldap;

namespace Windfang.Tests.Security;

/// <summary>Anmeldung über LDAP und Active Directory, Zuordnung von Gruppen, Abgleich.</summary>
public sealed class DirectoryTests
{
    private const string Base = "DC=firma,DC=example";
    private const string Service = "CN=Windfang,OU=Dienste,DC=firma,DC=example";
    private const string ServicePassword = "dienst-geheim";

    [DbTheory]
    public async Task Users_of_an_active_directory_sign_in_with_nested_groups(DatabaseKind kind)
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var role = await server.BuiltInRoleAsync(BuiltInRoles.Inspector);
        var approver = await server.BuiltInRoleAsync(BuiltInRoles.Approver);
        var created = await admin.PostAsync("/providers", Active(directory, new { id = "firma", roleIds = new[] { role } })).Ok(HttpStatusCode.Created);
        Assert.DoesNotContain(ServicePassword, created.Text);
        Assert.True((bool)created["hasSecret"]!);

        var groups = (await admin.GetAsync("/providers/firma/directory-groups?q=lager").Ok())["items"]!.AsArray();
        Assert.Equal(["Lager", "Lager Süd"], groups.Select(g => (string)g!["name"]!));
        var link = await admin.PostAsync("/providers/firma/groups", new { externalId = (string)groups[0]!["id"]!, name = "Lager", roleIds = new[] { approver } }).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/providers/firma/groups", new { externalId = (string)groups[0]!["id"]!, name = "Lager 2" }).Fails(CommonErrors.NameTaken);

        // über die verschachtelte Gruppe „Lager Süd“, in jeder üblichen Schreibweise
        var anna = server.Anonymous();
        Assert.Equal("firma", (string)(await anna.GetAsync("/info").Ok())["login"]!["providers"]![0]!["id"]!);
        foreach (var name in new[] { "anna", "FIRMA\\anna", "anna@firma.example" })
        {
            var me = await anna.PostAsync("/session", new { userName = name, password = "annas-kennwort", provider = "firma" }).Ok();
            Assert.Equal(("anna", "Anna Berger", "firma"), ((string)me["userName"]!, (string)me["displayName"]!, (string)me["source"]!));
            Assert.Equal((string)link["id"]!, (string)me["groups"]![0]!["id"]!);
            Assert.Equal(2, me["roles"]!.AsArray().Count);
        }

        await anna.PostAsync("/session", new { userName = "anna", password = "falsch", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials);
        await anna.PostAsync("/session", new { userName = "anna", password = "", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials); // gälte dem Verzeichnis als Gast
        await anna.PostAsync("/session", new { userName = "gibtesnicht", password = "x", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials);
        await anna.PostAsync("/session", new { userName = "*", password = "annas-kennwort", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials);
        await anna.PostAsync("/session", new { userName = "gesperrt", password = "gesperrt-kennwort", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials);
        await anna.PostAsync("/session", new { userName = "anna", password = "annas-kennwort" }).Fails(SecurityErrors.InvalidCredentials);
        Assert.DoesNotContain(directory.Binds, b => b.Name.Contains("Anna", StringComparison.Ordinal) && !b.Ok && b.Name.Length == 0);
    }

    [Fact]
    public async Task A_generic_directory_resolves_groups_by_membership_and_reads_pages()
    {
        await using var directory = Generic();
        for (var i = 0; i < 8; i++) directory.Add($"cn=gruppe{i},ou=groups,dc=example", null, ("objectClass", "groupOfNames"), ("cn", $"gruppe{i}"), ("entryUUID", $"g-{i}"), ("member", i == 0 ? "uid=otto,ou=people,dc=example" : $"cn=gruppe{i - 1},ou=groups,dc=example"));
        directory.Add("cn=posix,ou=groups,dc=example", null, ("objectClass", "posixGroup"), ("cn", "posix"), ("entryUUID", "g-posix"), ("memberUid", "otto"));
        directory.Add("cn=kreis,ou=groups,dc=example", null, ("objectClass", "groupOfNames"), ("cn", "kreis"), ("entryUUID", "g-kreis"), ("member", "cn=gruppe3,ou=groups,dc=example"), ("member", "cn=kreis,ou=groups,dc=example"));
        var ldap = new LdapDirectory(new LdapSettings { Directory = LdapKind.Generic, Servers = [directory.Address], Security = LdapSecurity.None, Bind = LdapBind.Direct, DirectName = "uid={user},ou=people,dc=example", BaseDn = "dc=example" }, null);
        var (person, groups) = (await ldap.AuthenticateAsync("otto", "ottos-kennwort", default))!.Value;
        Assert.Equal(("u-otto", "otto", "Otto Klein", "otto@example.com", false), (person.Subject, person.UserName, person.DisplayName, person.Email, person.Disabled));
        Assert.Equal(["g-0", "g-1", "g-2", "g-3", "g-4", "g-5", "g-6", "g-7", "g-kreis", "g-posix"], groups.Order(StringComparer.Ordinal));
        Assert.Null(await ldap.AuthenticateAsync("otto,ou=people,dc=example+uid=otto", "ottos-kennwort", default)); // bleibt ein Name, wird kein DN
    }

    [Fact]
    public async Task Encryption_needs_a_trusted_certificate_for_the_right_server()
    {
        var (authority, certificate) = LdapTestServer.CreateCertificate();
        var (otherAuthority, wrongName) = LdapTestServer.CreateCertificate("anderer.example");
        using (certificate)
        using (wrongName)
        {
            foreach (var ldaps in new[] { true, false })
            {
                await using var directory = Fill(new LdapTestServer(certificate, ldaps));
                var security = ldaps ? LdapSecurity.Ldaps : LdapSecurity.StartTls;
                var good = Settings(directory.Address) with { Security = security, Certificates = authority };
                Assert.NotNull(await new LdapDirectory(good, ServicePassword).AuthenticateAsync("anna", "annas-kennwort", default));
                Assert.All(directory.Binds, b => Assert.True(b.Encrypted, b.Name));
                var binds = directory.Binds.Count;
                foreach (var bad in new[] { good with { Certificates = null }, good with { Certificates = otherAuthority }, good with { Servers = [$"127.0.0.1:{directory.Port}"] } })
                    Assert.Equal("connect", (await Assert.ThrowsAsync<DirectoryException>(() => new LdapDirectory(bad, ServicePassword).AuthenticateAsync("anna", "annas-kennwort", default))).Step);
                Assert.Equal(binds, directory.Binds.Count); // kein Kennwort an einen Unbekannten
            }

            // Ein Server ohne StartTLS darf nicht dazu verleiten, unverschlüsselt weiterzumachen.
            await using var plain = ActiveDirectory();
            await Assert.ThrowsAsync<DirectoryException>(() => new LdapDirectory(Settings(plain.Address) with { Security = LdapSecurity.StartTls }, ServicePassword).OpenAsync(default));
            Assert.Empty(plain.Binds);
            await using var other = Fill(new LdapTestServer(wrongName, ldaps: true));
            await Assert.ThrowsAsync<DirectoryException>(() => new LdapDirectory(Settings(other.Address) with { Security = LdapSecurity.Ldaps, Certificates = otherAuthority }, ServicePassword).OpenAsync(default));
        }
    }

    [Fact]
    public async Task The_next_server_takes_over_and_an_unreachable_directory_never_blocks_local_accounts()
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var draft = Active(directory, new { id = "firma" }, "127.0.0.1:1", directory.Address);
        await admin.PostAsync("/providers", draft).Ok(HttpStatusCode.Created);
        var user = server.Anonymous();
        await user.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        await directory.DisposeAsync();
        await user.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Fails(SecurityErrors.ProviderUnavailable);
        await server.SignInAsync();
    }

    [DbTheory]
    public async Task The_sync_locks_and_unlocks_and_stops_when_it_looks_wrong(DatabaseKind kind)
    {
        await using var directory = ActiveDirectory();
        for (var i = 0; i < 12; i++) User(directory, $"kollege{i}", $"Kollege {i}", (byte)(20 + i));
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        var lager = await admin.PostAsync("/providers/firma/groups", new { externalId = "S-1-5-21-1-2-3-1001", name = "Lager" }).Ok(HttpStatusCode.Created);
        var clients = new Dictionary<string, TestClient>();
        foreach (var name in Enumerable.Range(0, 12).Select(i => $"kollege{i}").Append("anna"))
        {
            clients[name] = server.Anonymous($"10.1.0.{clients.Count + 1}");
            await clients[name].PostAsync("/session", new { userName = name, password = name == "anna" ? "annas-kennwort" : $"{name}-kennwort", provider = "firma" }).Ok();
        }

        // gesperrt, gelöscht, umbenannt, aus der Gruppe genommen
        directory.Entries["CN=Kollege 0,OU=Personen," + Base].Set("userAccountControl", "514");
        directory.Entries.TryRemove("CN=Kollege 1,OU=Personen," + Base, out _);
        directory.Entries["CN=Kollege 2,OU=Personen," + Base].Set("displayName", "Neuer Name");
        directory.Entries["CN=Lager Süd,OU=Gruppen," + Base]["member"] = [];
        var result = await admin.PostAsync("/providers/firma/sync").Ok();
        Assert.Equal((true, 13, 2, 2, 0), ((bool)result["ok"]!, (int)result["checked"]!, (int)result["updated"]!, (int)result["locked"]!, (int)result["unlocked"]!));
        await clients["kollege0"].GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await clients["kollege1"].GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        Assert.Equal("Neuer Name", (string)(await clients["kollege2"].GetAsync("/me").Ok())["displayName"]!);
        Assert.Empty((await clients["anna"].GetAsync("/me").Ok())["groups"]!.AsArray());
        var locked = (await admin.GetAsync("/users?q=kollege0").Ok())["items"]![0]!;
        Assert.Equal(("locked", "directory"), ((string)locked["status"]!, (string)locked["lockReason"]!));

        // wieder zugelassen: der Abgleich entsperrt; eine Sperre von Hand hebt er nicht auf
        directory.Entries["CN=Kollege 0,OU=Personen," + Base].Set("userAccountControl", "512");
        var third = (string)(await admin.GetAsync("/users?q=kollege3").Ok())["items"]![0]!["id"]!;
        await admin.PostAsync("/users/bulk", new { action = "lock", ids = new[] { third } }).Ok();
        result = await admin.PostAsync("/providers/firma/sync").Ok();
        Assert.Equal((0, 1), ((int)result["locked"]!, (int)result["unlocked"]!));
        Assert.Equal("locked", (string)(await admin.GetAsync($"/users/{third}").Ok())["status"]!);

        // Die Suche findet plötzlich fast niemanden: nichts sperren, sondern melden.
        var version = (int)(await admin.GetAsync("/providers/firma").Ok())["version"]!;
        await admin.PatchAsync("/providers/firma", new { version, ldap = new { directory = "activeDirectory", servers = new[] { directory.Address }, security = "none", bind = "service", serviceUser = Service, baseDn = "OU=Falsch," + Base } }).Ok();
        result = await admin.PostAsync("/providers/firma/sync").Ok();
        Assert.False((bool)result["ok"]!);
        Assert.Equal(SecurityErrors.SyncImplausible.Code, (string)result["error"]!["code"]!);
        await clients["kollege4"].GetAsync("/me").Ok();
        Assert.Contains("security.notice.syncImplausible", (await admin.GetAsync("/notices").Ok()).Text);

        // Ein Fehler beim Suchen sperrt niemanden.
        directory.SearchError = 51;
        Assert.False((bool)(await admin.PostAsync("/providers/firma/sync").Ok())["ok"]!);
        await clients["kollege4"].GetAsync("/me").Ok();
        await admin.DeleteAsync($"/groups/{(string)lager["id"]!}", ("If-Match", "\"1\"")).Ok();
    }

    [Fact]
    public async Task The_task_keeps_the_interval_of_each_directory()
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        await admin.PostAsync("/providers", Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        await server.Anonymous().PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        var task = server.Services.GetServices<IScheduledTask>().Single(t => t.Name == "security.directory.sync");
        await task.RunAsync(default);
        var first = (string)(await admin.GetAsync("/providers/firma").Ok())["lastSync"]!["at"]!;
        await task.RunAsync(default);
        Assert.Equal(first, (string)(await admin.GetAsync("/providers/firma").Ok())["lastSync"]!["at"]!);
        server.Time.Advance(TimeSpan.FromMinutes(61));
        await task.RunAsync(default);
        Assert.NotEqual(first, (string)(await server.Get<ProviderService>().GetAsync(server.System, "firma")).LastSync!.At.ToString("O"));
    }

    [Fact]
    public async Task The_test_shows_every_step_and_what_a_sign_in_would_do()
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        // vor dem Speichern, nur mit den Angaben aus dem Formular
        var draft = Active(directory, new { id = "firma" });
        var test = await admin.PostAsync("/providers/test", new { provider = draft }).Ok();
        Assert.Equal(["connect", "service"], Steps(test));
        test = await admin.PostAsync("/providers/test", new { provider = draft, userName = "anna", password = "annas-kennwort" }).Ok();
        Assert.Equal(["connect", "service", "user", "password", "groups"], Steps(test));
        Assert.Equal(("create", "Anna Berger", 2), ((string)test["person"]!["outcome"]!, (string)test["person"]!["displayName"]!, test["person"]!["groups"]!.AsArray().Count));
        Assert.DoesNotContain("annas-kennwort", test.Text);

        await admin.PostAsync("/providers", draft).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/providers/firma/groups", new { externalId = "S-1-5-21-1-2-3-1001", name = "Lager" }).Ok(HttpStatusCode.Created);
        test = await admin.PostAsync("/providers/test", new { id = "firma", userName = "anna" }).Ok();
        Assert.Equal(["connect", "service", "user", "groups"], Steps(test));
        Assert.Equal("Lager", (string)test["person"]!["groups"]![0]!["name"]!);
        test = await admin.PostAsync("/providers/test", new { id = "firma", userName = "gesperrt" }).Ok();
        Assert.Equal("disabled", (string)test["person"]!["outcome"]!);
        test = await admin.PostAsync("/providers/test", new { id = "firma", userName = "anna", password = "falsch" }).Ok();
        Assert.Equal((false, "password"), ((bool)test["ok"]!, Steps(test)[^1]));
        test = await admin.PostAsync("/providers/test", new { id = "firma", provider = Active(directory, new { secret = "falsch" }) }).Ok();
        Assert.Equal((false, "service"), ((bool)test["ok"]!, Steps(test)[^1]));
        test = await admin.PostAsync("/providers/test", new { provider = Active(directory, new { id = "x" }, "127.0.0.1:1") }).Ok();
        Assert.Equal((false, "connect"), ((bool)test["ok"]!, Steps(test)[^1]));
        Assert.Contains("127.0.0.1:1", (string)test["steps"]![0]!["detail"]!);
        Assert.Empty((await admin.GetAsync("/users?filter.source=firma").Ok())["items"]!.AsArray()); // eine Probe legt niemanden an
    }

    [Fact]
    public async Task Settings_are_checked_and_the_secret_stays_with_its_server()
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        foreach (var id in new[] { "local", "Firma", "1a", "a", "a_b" }) Assert.NotEmpty((await admin.PostAsync("/providers", Active(directory, new { id })).Fails(CommonErrors.Invalid)).FieldErrors("id"));
        var remote = await admin.PostAsync("/providers", Active(directory, new { id = "firma" }, "dc1.firma.example")).Fails(CommonErrors.Invalid);
        Assert.Equal(["security.encryptionRequired"], remote.FieldErrors("ldap.security"));
        await admin.PostAsync("/providers", Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        await admin.PostAsync("/providers", Active(directory, new { id = "firma" })).Fails(CommonErrors.NameTaken);

        object Change(string server, string filter = "(sAMAccountName={user})") => new { version = 1, ldap = new { directory = "activeDirectory", servers = new[] { server }, security = "none", bind = "service", serviceUser = Service, baseDn = Base, userFilter = filter } };
        Assert.Equal(["security.secretAgain"], (await admin.PatchAsync("/providers/firma", Change("127.0.0.1:2")).Fails(CommonErrors.Invalid)).FieldErrors("secret"));
        Assert.Equal(["security.filterInvalid"], (await admin.PatchAsync("/providers/firma", Change(directory.Address, "(uid={user}")).Fails(CommonErrors.Invalid)).FieldErrors("ldap.userFilter"));
        Assert.Equal(["security.userPlaceholder"], (await admin.PatchAsync("/providers/firma", Change(directory.Address, "(uid=x)")).Fails(CommonErrors.Invalid)).FieldErrors("ldap.userFilter"));
        await admin.PatchAsync("/providers/firma", Change(directory.Address)).Ok();
        await server.Anonymous().PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok(); // das Kennwort des Dienstkontos ist noch da

        var log = await server.Db.ReadAsync(r => r.QueryAsync<string>("SELECT COALESCE(changes, '') || COALESCE(details, '') FROM audit_log"));
        Assert.DoesNotContain(log, l => l.Contains(ServicePassword, StringComparison.Ordinal));
        await admin.DeleteAsync("/providers/firma", ("If-Match", "\"2\"")).Fails(SecurityErrors.ProviderInUse);

        // Ausschalten meldet ab, was darüber angemeldet ist.
        var anna = server.Anonymous();
        await anna.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        await admin.PatchAsync("/providers/firma", new { version = 2, enabled = false }).Ok();
        await anna.GetAsync("/me").Fails(SecurityErrors.SignInRequired);
        await anna.PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Fails(SecurityErrors.InvalidCredentials);
        Assert.Empty((await anna.GetAsync("/info").Ok())["login"]!["providers"]!.AsArray());
    }

    [Fact]
    public async Task Only_who_covers_all_rights_of_a_directory_changes_it()
    {
        await using var directory = ActiveDirectory();
        await using var server = await WindfangFixture.StartAsync();
        var admin = await server.SignInAsync();
        var administrator = await server.BuiltInRoleAsync(BuiltInRoles.Administrator);
        var helper = await server.SignInWithAsync(Permissions.UsersAuthentication, Permissions.UsersView);
        await helper.PostAsync("/providers", Active(directory, new { id = "firma", roleIds = new[] { administrator } })).Fails(SecurityErrors.CannotGrant);
        await admin.PostAsync("/providers", Active(directory, new { id = "firma" })).Ok(HttpStatusCode.Created);
        await helper.PostAsync("/providers/firma/groups", new { externalId = "S-1-5-21-1-2-3-1001", name = "Lager", roleIds = new[] { administrator } }).Fails(SecurityErrors.CannotGrant);
        await admin.PostAsync("/providers/firma/groups", new { externalId = "S-1-5-21-1-2-3-1001", name = "Lager", roleIds = new[] { administrator } }).Ok(HttpStatusCode.Created);
        // Sonst zeigte der Helfer auf ein eigenes Verzeichnis und meldete sich dort als Verwalter an.
        await helper.PatchAsync("/providers/firma", new { version = 1, name = "Meins" }).Fails(SecurityErrors.CannotGrant);

        // Verwalter aus dem Verzeichnis ersetzen den eigenen nicht.
        await server.Anonymous().PostAsync("/session", new { userName = "anna", password = "annas-kennwort", provider = "firma" }).Ok();
        var own = await server.Get<UserService>().GetAsync(server.System, server.AdminId);
        Assert.True(own.LastAdministrator);
        await server.Get<UserService>().UpdateAsync(server.System, server.AdminId, new UserUpdate { Status = "locked" }, own.Version).Throws(SecurityErrors.LastAdministrator);
    }

    [Theory]
    [InlineData("(&(objectClass=user)(|(a=1)(b=2))(!(c=3)))")]
    [InlineData("(cn=Mül\\2a*ler*)")]
    [InlineData("(memberOf:1.2.840.113556.1.4.1941:=CN=x,DC=y)")]
    [InlineData("(uSNChanged>=5)")]
    [InlineData(" ( & (a=1) (b=2) ) ")]
    public void Valid_filters_are_encoded(string filter) => Assert.True(LdapFilter.IsValid(filter));

    [Theory]
    [InlineData("")]
    [InlineData("(a=1")]
    [InlineData("a=1")]
    [InlineData("(a=1)(b=2)")]
    [InlineData("(=1)")]
    [InlineData("(a=\\zz)")]
    [InlineData("(a b=1)")]
    public void Invalid_filters_are_refused(string filter) => Assert.False(LdapFilter.IsValid(filter));

    [Fact]
    public void Values_cannot_leave_their_place()
    {
        Assert.Equal("a\\29\\28b=\\2a\\5c\\c3\\bc", LdapFilter.Escape("a)(b=*\\ü"));
        Assert.Equal("\\ Klein\\, Otto\\=x\\+y\\ ", LdapDirectory.EscapeDn(" Klein, Otto=x+y "));
        Assert.Equal("\\#a#", LdapDirectory.EscapeDn("#a#"));
        Assert.Equal("S-1-5-21-1-2-3-1001", LdapDirectory.Sid(Sid(1001)));
        Assert.Null(LdapDirectory.Sid([1, 5, 0]));
        var writer = new AsnWriter(AsnEncodingRules.BER);
        LdapFilter.Write(writer, "(cn=" + LdapFilter.Escape("x)(uid=*") + ")");
        var item = new AsnReader(writer.Encode(), AsnEncodingRules.BER).ReadSequence(new Asn1Tag(TagClass.ContextSpecific, 3, true));
        Assert.Equal(("cn", "x)(uid=*"), (Encoding.UTF8.GetString(item.ReadOctetString()), Encoding.UTF8.GetString(item.ReadOctetString())));
    }

    [Theory]
    [InlineData("dc1.example.com", "dc1.example.com", 636)]
    [InlineData("dc1:3269", "dc1", 3269)]
    [InlineData("[::1]:10636", "::1", 10636)]
    [InlineData("::1", "::1", 636)]
    public void Server_addresses(string text, string host, int port)
    {
        Assert.True(LdapEndpoint.TryParse(text, LdapSecurity.Ldaps, null, TimeSpan.FromSeconds(1), out var endpoint));
        Assert.Equal((host, port), (endpoint.Host, endpoint.Port));
        foreach (var bad in new[] { "", "a b", "dc1:0", "dc1:x", "ldap://dc1" }) Assert.False(LdapEndpoint.TryParse(bad, LdapSecurity.Ldaps, null, TimeSpan.FromSeconds(1), out _), bad);
    }

    private static string[] Steps(Answer test) => [.. test["steps"]!.AsArray().Select(s => (string)s!["step"]!)];

    private static LdapSettings Settings(string address) => new() { Servers = [address], Security = LdapSecurity.None, ServiceUser = Service, BaseDn = Base, TimeoutSeconds = 5 };

    internal static Dictionary<string, object?> Active(LdapTestServer directory, object more, params string[] servers)
    {
        var input = new Dictionary<string, object?>
        {
            ["name"] = "Firmenkonto", ["kind"] = "ldap", ["enabled"] = true, ["sides"] = new[] { "management" }, ["secret"] = ServicePassword,
            ["ldap"] = new { directory = "activeDirectory", servers = servers.Length > 0 ? servers : [directory.Address], security = "none", bind = "service", serviceUser = Service, baseDn = Base, timeoutSeconds = 5 },
        };
        foreach (var property in more.GetType().GetProperties()) input[property.Name] = property.GetValue(more);
        return input;
    }

    internal static LdapTestServer ActiveDirectory() => Fill(new LdapTestServer());

    private static LdapTestServer Fill(LdapTestServer directory)
    {
        directory.Add(Service, ServicePassword, ("objectClass", "user"), ("sAMAccountName", "windfang"));
        User(directory, "anna", "Anna Berger", 1, "annas-kennwort");
        User(directory, "gesperrt", "Gesine Perrt", 2).Set("userAccountControl", "514");
        directory.Add("CN=Lager Süd,OU=Gruppen," + Base, null, ("objectCategory", "group"), ("cn", "Lager Süd"), ("sAMAccountName", "Lager Süd"), ("objectSid", Sid(1002)), ("member", "CN=Anna Berger,OU=Personen," + Base));
        directory.Add("CN=Lager,OU=Gruppen," + Base, null, ("objectCategory", "group"), ("cn", "Lager"), ("sAMAccountName", "Lager"), ("objectSid", Sid(1001)), ("member", "CN=Lager Süd,OU=Gruppen," + Base));
        return directory;
    }

    private static LdapTestEntry User(LdapTestServer directory, string name, string displayName, byte number, string? password = null) => directory.Add($"CN={displayName},OU=Personen,{Base}", password ?? $"{name}-kennwort",
        ("objectClass", "user"), ("objectCategory", "person"), ("sAMAccountName", name), ("userPrincipalName", $"{name}@firma.example"), ("displayName", displayName), ("mail", $"{name}@firma.example"),
        ("userAccountControl", "512"), ("accountExpires", "9223372036854775807"), ("objectGUID", Enumerable.Repeat(number, 16).ToArray()));

    private static LdapTestServer Generic()
    {
        var directory = new LdapTestServer();
        directory.Add("uid=otto,ou=people,dc=example", "ottos-kennwort", ("objectClass", "person"), ("uid", "otto"), ("cn", "Otto Klein"), ("mail", "otto@example.com"), ("entryUUID", "u-otto"));
        return directory;
    }

    private static byte[] Sid(uint number) => [1, 5, 0, 0, 0, 0, 0, 5, .. new uint[] { 21, 1, 2, 3, number }.SelectMany(BitConverter.GetBytes)];
}
