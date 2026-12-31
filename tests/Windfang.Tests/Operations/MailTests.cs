// SPDX-License-Identifier: MIT
using System.Text.Json.Nodes;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Mailversand: einreihen, zustellen, wiederholen, aufgeben.</summary>
public sealed class MailTests
{
    /// <summary>Ändert einen Bereich der Einstellungen.</summary>
    internal static async Task SetAsync(WindfangFixture server, string key, Action<JsonObject> change)
    {
        var service = server.Get<SettingsService>();
        var state = await service.ReadAsync(server.System, key);
        var value = JsonNode.Parse(WindfangJson.Write(state.Value))!.AsObject();
        change(value);
        await service.WriteAsync(server.System, key, value, state.Version);
    }

    internal static Task ConfigureAsync(WindfangFixture server, FakeSmtp smtp, string? user = null, string? password = null) => SetAsync(server, "operations.mail", v =>
        (v["host"], v["port"], v["security"], v["senderAddress"], v["senderName"], v["userName"], v["password"]) = ("127.0.0.1", smtp.Port, "none", "server@werk.example", "Updateserver", user, password));

    internal static async Task UntilAsync(Func<Task<bool>> done, int seconds = 15)
    {
        for (var i = 0; i < seconds * 10; i++)
        {
            if (await done()) return;
            await Task.Delay(100);
        }
        throw new TimeoutException("Nicht rechtzeitig eingetreten.");
    }

    internal static Task UntilAsync(Func<bool> done) => UntilAsync(() => Task.FromResult(done()));

    private static Task<string> EnqueueAsync(WindfangFixture server, MailMessage message) => server.Db.WriteAsync(tx => server.Get<IMailQueue>().EnqueueAsync(tx, message));

    private static async Task<string> UserAsync(WindfangFixture server, string name, string? email, string language = "de")
    {
        var user = await server.Get<UserService>().CreateAsync(server.System, new UserCreate { Sides = [Side.Management], UserName = name, DisplayName = $"Name {name}", Email = email, Language = language, Password = WindfangFixture.Password, PasswordChangeRequired = false });
        return user.Id;
    }

    /// <summary>Ohne eingetragene Adresse gibt es keinen Verweis; unter Linux wurde daraus einmal <c>file:///</c>.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("/", null)]
    [InlineData("file:///etc", null)]
    [InlineData("https://schleuse.werk.example:9342/", "https://schleuse.werk.example:9342/#/abholen")]
    [InlineData("http://127.0.0.1:9342", "http://127.0.0.1:9342/#/abholen")]
    public void A_link_needs_an_address(string? address, string? expected) =>
        Assert.Equal(expected, Outbox.LinkOf(new GeneralSettings { PlantUrl = address }, "#/abholen", Side.Plant)?.ToString());

    [DbTheory]
    public async Task Everyone_gets_one_mail_in_their_language(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp();
        await using var server = await WindfangFixture.StartAsync(kind);
        await ConfigureAsync(server, smtp);
        await SetAsync(server, "operations.general", v => (v["publicUrl"], v["plantUrl"]) = ("https://verwaltung.werk.example/", "https://schleuse.werk.example:9342/"));
        var (lena, john, mute) = (await UserAsync(server, "lena", "lena@werk.example"), await UserAsync(server, "john", "john@werk.example", "en"), await UserAsync(server, "stumm", null));
        var group = await server.Get<GroupService>().CreateAsync(server.System, new GroupInput { Name = "Schicht", MemberIds = new Optional<IReadOnlyList<string>>([lena, john, mute], true) });
        await EnqueueAsync(server, new MailMessage
        {
            Kind = "test", To = [new MailRecipient { GroupId = group.Id }, new MailRecipient { UserId = lena }, new MailRecipient { Address = "leitung@werk.example" }], SubjectKey = "mail.test.subject", BodyKey = "mail.test.body", Link = "#/sendungen/1", LinkSide = Side.Plant,
        });
        await UntilAsync(() => smtp.Received.Count == 3);
        var mails = smtp.Received.ToDictionary(m => m.To, m => m.Message);
        Assert.NotEqual(mails["lena@werk.example"].Subject, mails["john@werk.example"].Subject);
        Assert.Equal(mails["lena@werk.example"].Subject, mails["leitung@werk.example"].Subject);
        var mail = mails["lena@werk.example"];
        Assert.Equal("Updateserver", mail.From[0].Name);
        Assert.Contains("https://schleuse.werk.example:9342/#/sendungen/1", mail.TextBody);
        Assert.Contains("<html lang=\"de\">", mail.HtmlBody);
        var admin = await server.SignInAsync();
        await UntilAsync(async () => (await admin.GetAsync("/mails").Ok())["items"]!.AsArray().Count(m => (string)m!["status"]! == "sent") == 3);
        var list = (await admin.GetAsync("/mails").Ok())["items"]!.AsArray();
        Assert.Equal(("notDelivered", MailErrors.NoAddress.Code), ((string)list.Single(m => (string)m!["recipient"]! == "Name stumm")!["status"]!, (string)list.Single(m => (string)m!["recipient"]! == "Name stumm")!["error"]!["code"]!));
    }

    [DbTheory]
    public async Task Temporary_failures_are_repeated_and_permanent_ones_end(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp { Recipient = to => to.StartsWith("weg", StringComparison.Ordinal) ? "550 5.1.1 unknown" : "451 4.3.0 try later" };
        await using var server = await WindfangFixture.StartAsync(kind);
        await ConfigureAsync(server, smtp);
        await EnqueueAsync(server, new MailMessage { Kind = "test", To = [new MailRecipient { Address = "weg@werk.example" }, new MailRecipient { Address = "da@werk.example" }], Subject = "Zeile\r\nBcc: boese@example", Body = "<b>1</b>" });
        var admin = await server.SignInAsync();
        await UntilAsync(async () => (await RowAsync("weg@werk.example")).Status == "failed" && (await RowAsync("da@werk.example")).Attempts == 1);
        Assert.Equal("pending", (await RowAsync("da@werk.example")).Status);
        smtp.Recipient = _ => null;
        await server.Get<Outbox>().MailsAsync(default);
        Assert.Empty(smtp.Received); // erst nach der Wartezeit
        server.Time.Advance(TimeSpan.FromMinutes(2));
        await UntilAsync(async () =>
        {
            await server.Get<Outbox>().MailsAsync(default);
            return !smtp.Received.IsEmpty;
        });
        var mail = Assert.Single(smtp.Received).Message;
        Assert.Equal("Zeile Bcc: boese@example", mail.Subject);
        Assert.Empty(mail.Bcc);
        Assert.Contains("&lt;b&gt;1&lt;/b&gt;", mail.HtmlBody);

        // Gescheitertes lässt sich von Hand noch einmal anstoßen, Zugestelltes nicht.
        admin = await server.SignInAsync();
        await UntilAsync(async () => (await RowAsync("da@werk.example")).Status == "sent");
        await admin.PostAsync($"/mails/{(await RowAsync("da@werk.example")).Id}/retry").Fails(MailErrors.NothingToRetry);
        await admin.PostAsync($"/mails/{(await RowAsync("weg@werk.example")).Id}/retry").Ok();
        await UntilAsync(() => smtp.Received.Count == 2);
        // Zugestellt, also Inhalt gelöscht; verbucht wird erst, nachdem das Postfach die Mail hat
        await UntilAsync(async () => await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT body FROM mails")) is null);

        async Task<DeliveryRow> RowAsync(string address) => await server.Db.ReadAsync(r => r.FirstAsync<DeliveryRow>("SELECT * FROM mail_deliveries WHERE address = @address", new { address })) ?? new DeliveryRow();
    }

    [Fact]
    public void Waiting_times_grow_and_end()
    {
        var delays = Enumerable.Range(1, 9).Select(Outbox.DelayAfter).ToList();
        Assert.Equal(TimeSpan.FromMinutes(1), delays[0]);
        Assert.Equal(delays.Take(8).Order(), delays.Take(8));
        Assert.Null(delays[8]);
    }

    [DbTheory]
    public async Task Without_a_server_nothing_waits_and_duplicates_collapse(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        Assert.False(await server.Get<IMailQueue>().IsConfiguredAsync());
        var message = new MailMessage { Kind = "backup.failed", To = [new MailRecipient { UserId = server.AdminId }, new MailRecipient { Address = "a@b.example" }], Subject = "x", DeduplicationKey = "backup" };
        Assert.Equal(await EnqueueAsync(server, message), await EnqueueAsync(server, message));
        var admin = await server.SignInAsync();
        await UntilAsync(async () => (await admin.GetAsync("/mails").Ok())["items"]!.AsArray().Count == 2);
        Assert.All((await admin.GetAsync("/mails").Ok())["items"]!.AsArray(), m => Assert.Equal("notDelivered", (string)m!["status"]!));
        // Eine zurückgenommene Änderung verschickt nichts.
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.Db.WriteAsync(async tx =>
        {
            await server.Get<IMailQueue>().EnqueueAsync(tx, message with { DeduplicationKey = null });
            throw new InvalidOperationException("Absicht");
        }));
        Assert.Equal(1L, await server.Db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM mails")));
    }

    [DbTheory]
    public async Task Test_mail_names_the_exact_stage(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp { Password = "richtig" };
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        object Test(object? password = null, string host = "127.0.0.1", int? port = null, string security = "none", string? user = "updates") =>
            new { to = "ich@werk.example", host, port = port ?? smtp.Port, security, userName = user, password, senderAddress = "server@werk.example" };
        await admin.PostAsync("/mails/test", Test("falsch")).Fails(MailErrors.SignInFailed);
        await admin.PostAsync("/mails/test", Test("richtig")).Ok();
        Assert.Equal("ich@werk.example", Assert.Single(smtp.Received).To);
        await admin.PostAsync("/mails/test", Test("richtig", security: "startTls")).Fails(MailErrors.TlsFailed);
        await admin.PostAsync("/mails/test", Test("richtig", host: "mail.gibt-es-nicht.invalid", security: "startTls")).Fails(MailErrors.HostUnknown);
        await admin.PostAsync("/mails/test", Test("richtig", port: 1)).Fails(MailErrors.ConnectFailed);
        smtp.Password = null;
        smtp.Sender = "550 5.7.1 not you";
        await admin.PostAsync("/mails/test", Test(user: null)).Fails(MailErrors.SenderRefused);
        smtp.Sender = null;
        smtp.Recipient = _ => "550 5.1.1 unknown";
        await admin.PostAsync("/mails/test", Test(user: null)).Fails(MailErrors.RecipientRefused);

        // Kennwörter nie unverschlüsselt übers Netz, das gespeicherte nie an einen anderen Server.
        Assert.Contains("mail.passwordNeedsEncryption", (await admin.PostAsync("/mails/test", Test("x", host: "mail.werk.example"))).FieldErrors("security"));
        smtp.Password = "richtig";
        smtp.Recipient = _ => null;
        await ConfigureAsync(server, smtp, "updates", "richtig");
        Assert.Contains("mail.passwordAgain", (await admin.PostAsync("/mails/test", Test(host: "boese.example", security: "tls"))).FieldErrors("password"));
        Assert.DoesNotContain("richtig", (await admin.GetAsync("/settings/operations.mail").Ok()).Text);
        Assert.DoesNotContain("richtig", (await admin.GetAsync("/audit").Ok()).Text);
        Assert.Contains("mail.hostInvalid", (await admin.PostAsync("/mails/test", Test("x", host: "kein host"))).FieldErrors("host"));
    }

    [DbTheory]
    public async Task The_stored_password_stays_with_its_server(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var version = 0;
        async Task<Answer> Save(object change)
        {
            var answer = await admin.PutAsync("/settings/operations.mail", new { version, value = change });
            if ((int)answer.Status == 200) version++;
            return answer;
        }
        async Task<string?> Stored() => (await server.Get<ISettings>().GetAsync<MailSettings>()).Password;
        (await Save(new { host = "mail.werk.example", port = 587, security = "startTls", userName = "updates", password = "richtig", senderAddress = "updates@werk.example" })).IsOk();

        // Jede Änderung, mit der das Kennwort woanders oder offen ankäme, braucht es noch einmal; beim Testen gilt dasselbe.
        foreach (var change in new object[] { new { host = "boese.example" }, new { port = 2525 }, new { userName = "andere" }, new { host = "127.0.0.1", security = "none" }, new { host = "boese.example", password = new { set = true } }, new { port = 25, password = (string?)null } })
            Assert.Equal(["mail.passwordAgain"], (await Save(change)).FieldErrors("value.password"));
        Assert.Equal(["mail.passwordAgain"], (await admin.PostAsync("/mails/test", new { to = "a@werk.example", host = "mail.werk.example", port = 2525, security = "startTls", userName = "updates", senderAddress = "updates@werk.example" })).FieldErrors("password"));
        Assert.Equal("richtig", await Stored());

        // Auch nicht auf dem Umweg über einen leeren Server oder Anmeldenamen.
        (await Save(new { host = "", userName = "updates" })).IsOk();
        Assert.Equal(["mail.passwordAgain"], (await Save(new { host = "boese.example" })).FieldErrors("value.password"));
        (await Save(new { host = "boese.example", userName = "" })).IsOk();
        Assert.Equal(["mail.passwordAgain"], (await Save(new { userName = "updates" })).FieldErrors("value.password"));

        (await Save(new { host = "mail2.werk.example", userName = "updates", password = "neu" })).IsOk();
        (await Save(new { host = "MAIL2.werk.example", security = "tls", senderName = "Windfang" })).IsOk();
        Assert.Equal("neu", await Stored());
    }

    [DbTheory]
    public async Task A_restored_backup_sends_nothing_old(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        await server.Db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO mails (id, at, kind, recipients, args, link_side, once, expanded) VALUES ('m1', 1, 'x', '[]', '{}', 'office', 0, 1)");
            await tx.ExecuteAsync("INSERT INTO mail_deliveries (id, mail_id, recipient, language, subject, status, attempts, next_at) VALUES ('d1', 'm1', 'x', 'de', 'x', 'pending', 0, 9999999999999)");
        });
        await server.Db.WriteAsync(tx => server.Get<IEnumerable<IRestoreCleanup>>().OfType<MessageRestoreCleanup>().Single().RunAsync(tx, default));
        Assert.Equal("notDelivered", await server.Db.ReadAsync(r => r.ScalarAsync<string>("SELECT status FROM mail_deliveries")));
    }

    [DbTheory]
    public async Task Mails_of_a_test_server_say_so_in_the_subject(DatabaseKind kind)
    {
        await using var smtp = new FakeSmtp();
        await using var server = await WindfangFixture.StartAsync(kind);
        await ConfigureAsync(server, smtp);
        await SetAsync(server, "operations.general", v => (v["environmentKind"], v["environmentName"]) = ("test", "Probe"));
        await EnqueueAsync(server, new MailMessage { Kind = "test", To = [new MailRecipient { Address = "da@werk.example" }], Subject = "Abgleich steht", Body = "Leitung unterbrochen" });
        await UntilAsync(() => smtp.Received.Count == 1);
        Assert.Equal("[Probe] Abgleich steht", smtp.Received.Single().Message.Subject);
    }
}
