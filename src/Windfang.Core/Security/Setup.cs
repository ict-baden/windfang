// SPDX-License-Identifier: MIT
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Stand der Einrichtung für den Assistenten.</summary>
public sealed record SetupInfo
{
    /// <summary>Einrichtung steht noch aus.</summary>
    public required bool Required { get; init; }

    /// <summary>Datenbank.</summary>
    public SetupDatabase? Database { get; init; }

    /// <summary>Vorschläge.</summary>
    public SetupSuggestion? Suggested { get; init; }

    /// <summary>Zeitzonen zur Auswahl.</summary>
    public IReadOnlyList<string>? TimeZones { get; init; }

    /// <summary>Kennwortregeln.</summary>
    public PasswordPolicyView? PasswordPolicy { get; init; }
}

/// <summary>Art der Datenbank.</summary>
public sealed record SetupDatabase(string Kind);

/// <summary>Vorschläge für den Assistenten.</summary>
public sealed record SetupSuggestion(string InstanceName, string? PublicUrl, string Language, string TimeZone);

/// <summary>Eingaben des Assistenten.</summary>
public sealed record SetupInput
{
    /// <summary>Einrichtungscode.</summary>
    public string? Code { get; init; }

    /// <summary>Name der Installation.</summary>
    public string? InstanceName { get; init; }

    /// <summary>Öffentliche Adresse.</summary>
    public string? PublicUrl { get; init; }

    /// <summary>Vorgabesprache; auch die des ersten Kontos.</summary>
    public string? Language { get; init; }

    /// <summary>Zeitzone.</summary>
    public string? TimeZone { get; init; }

    /// <summary>Umgebung.</summary>
    public SetupEnvironment? Environment { get; init; }

    /// <summary>Erstes Konto.</summary>
    public SetupAdmin? Admin { get; init; }
}

/// <summary>Umgebung.</summary>
public sealed record SetupEnvironment(EnvironmentKind Kind = EnvironmentKind.Production, string? Name = null, string? Color = null);

/// <summary>Erstes Administratorkonto.</summary>
public sealed record SetupAdmin
{
    /// <summary>Anmeldename.</summary>
    public string? UserName { get; init; }

    /// <summary>Anzeigename.</summary>
    public string? DisplayName { get; init; }

    /// <summary>E-Mail.</summary>
    public string? Email { get; init; }

    /// <summary>Kennwort.</summary>
    public string? Password { get; init; }
}

/// <summary>Erste Einrichtung: Bis es ein Konto gibt, lässt der Server nur den Assistenten zu, und der verlangt den Einrichtungscode.</summary>
internal sealed class SetupService(
    Db db, DataFolder folder, WindfangOptions options, AccountStore accounts, SessionService sessions, RightsGuard guard, LoginThrottle throttle, IAuditLog audit, ISettings settings, Clock clock, ILogger<SetupService> log)
{
    public const string CodeFile = "einrichtungscode.txt";
    private const int CodeLength = 12;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // ohne I, O, 0, 1: 32 Zeichen, 60 Bit in 12 Stellen
    private volatile bool _done;
    private string? _code;

    /// <summary>Es gibt noch kein Konto.</summary>
    public async Task<bool> IsRequiredAsync(CancellationToken ct = default)
    {
        if (_done) return false;
        if (await db.ReadAsync(r => r.ScalarAsync<long>("SELECT COUNT(*) FROM (SELECT 1 AS one FROM security_users LIMIT 1) users"), ct) == 0) return true;
        _done = true; // das letzte Konto lässt sich nicht löschen
        RemoveCodeFile();
        return false;
    }

    /// <summary>
    /// Beim Start: Ohne Konto wird entweder unbeaufsichtigt eingerichtet oder ein Code erzeugt und in der Datei hinterlegt. Liefert den Code
    /// für die Konsole, sonst <c>null</c>.
    /// </summary>
    public async Task<string?> PrepareAsync(CancellationToken ct = default)
    {
        if (!await IsRequiredAsync(ct)) return null;
        var setup = options.Setup;
        var password = setup.AdminPassword;
        if (string.IsNullOrEmpty(password) && !string.IsNullOrWhiteSpace(setup.AdminPasswordFile))
        {
            var file = folder.Path(setup.AdminPasswordFile);
            if (!File.Exists(file)) throw new ConfigurationException($"Die Kennwortdatei für die Einrichtung gibt es nicht: {file}");
            password = (await File.ReadAllTextAsync(file, ct)).TrimEnd('\r', '\n');
        }
        if (!string.IsNullOrWhiteSpace(setup.AdminUser) && !string.IsNullOrEmpty(password))
        {
            try
            {
                await CompleteAsync(new SetupInput
                {
                    InstanceName = setup.InstanceName ?? Environment.MachineName,
                    Language = ProductInfo.MatchLanguage(System.Globalization.CultureInfo.CurrentUICulture.Name) ?? "en",
                    TimeZone = TimeZones.Local,
                    Admin = new SetupAdmin { UserName = setup.AdminUser, Password = password },
                }, unattended: true, ct);
            }
            catch (ApiException ex) when (ex.Code == SecurityErrors.SetupDone.Code)
            {
                return null; // ein anderer Knoten war schneller
            }
            catch (ApiException ex)
            {
                var fields = string.Join("; ", (ex.Fields ?? new Dictionary<string, IReadOnlyList<FieldError>>()).Select(f => $"{f.Key}: {string.Join(", ", f.Value.Select(v => v.Key))}"));
                throw new ConfigurationException($"Unbeaufsichtigte Einrichtung ist nicht möglich: {ex.Key} {fields}");
            }
            log.LogInformation("Server unbeaufsichtigt eingerichtet, Administrator „{User}“. Das Kennwort muss bei der ersten Anmeldung geändert werden.", setup.AdminUser);
            return null;
        }
        _code = LoadCode();
        return _code;
    }

    public async Task<SetupInfo> GetAsync(string? publicUrl, string? language, CancellationToken ct = default)
    {
        if (!await IsRequiredAsync(ct)) return new SetupInfo { Required = false };
        return new SetupInfo
        {
            Required = true,
            Database = new SetupDatabase(db.Kind == DatabaseKind.Sqlite ? "sqlite" : "postgresql"),
            Suggested = new SetupSuggestion(options.Setup.InstanceName ?? Environment.MachineName, publicUrl, ProductInfo.MatchLanguage(language) ?? "en", TimeZones.Local),
            TimeZones = TimeZones.All,
            PasswordPolicy = (await settings.GetAsync<PasswordSettings>(ct)).ToPolicy(),
        };
    }

    /// <summary>Prüft den Code; 403 bei falschem Code, 429 nach zu vielen Versuchen.</summary>
    public async Task VerifyAsync(string? code, string? address, CancellationToken ct = default)
    {
        if (!await IsRequiredAsync(ct)) throw SecurityErrors.SetupDone.Error();
        var attempt = throttle.EnterSetup(address);
        var expected = _code ??= LoadCode();
        if (Clean(code).Length == 0 || !CryptographicOperations.FixedTimeEquals(Digest(expected), Digest(code))) throw SecurityErrors.SetupCodeWrong.Error();
        attempt.Succeeded();
    }

    /// <summary>Richtet den Server ein und meldet den ersten Administrator an.</summary>
    public async Task<StartedSession> CompleteAsync(SetupInput input, ClientInfo client, CancellationToken ct = default)
    {
        await VerifyAsync(input.Code, client.Address, ct);
        var userId = await CompleteAsync(input, unattended: false, ct);
        var limits = await settings.GetAsync<SessionSettings>(ct);
        var (id, key) = await db.WriteAsync(tx => sessions.CreateAsync(tx, userId, null, client), ct);
        return new StartedSession(key, id, userId, clock.Now.AddHours(limits.MaxHours));
    }

    private async Task<string> CompleteAsync(SetupInput input, bool unattended, CancellationToken ct)
    {
        var rules = await settings.GetAsync<PasswordSettings>(ct);
        var validation = new Validation();
        var instanceName = validation.Required("instanceName", input.InstanceName, 80);
        var language = input.Language ?? "";
        if (!ProductInfo.Languages.Contains(language)) validation.Add("language", "common.languageUnknown");
        if (!TimeZones.IsKnown(input.TimeZone)) validation.Add("timeZone", "common.timeZoneUnknown");
        var account = new Validation();
        var userName = UserService.CheckUserName(account, input.Admin?.UserName);
        var displayName = account.Text("displayName", input.Admin?.DisplayName) ?? userName;
        var email = account.Email("email", input.Admin?.Email);
        PasswordRules.Check(account, "password", input.Admin?.Password, userName, rules);
        foreach (var (field, errors) in account.Fields)
        {
            foreach (var error in errors) validation.Add($"admin.{field}", error.Key, [.. (error.Args ?? new Dictionary<string, object?>()).Select(a => (a.Key, a.Value))]);
        }
        validation.ThrowIfInvalid();

        var user = new UserRow { Id = Ids.New(), Sides = Sides.Write([Side.Management]), UserName = userName, DisplayName = displayName, Email = email, PasswordChangedAt = clock.Now, PasswordChangeRequired = unattended, Language = language };
        user.PasswordHash = await accounts.PrepareAsync(null, user, input.Admin!.Password, rules, "admin.password", ct);
        var actor = unattended ? Actor.System() : new Actor(user.Id, user.DisplayName, ActorKind.User, null, null);
        user.CreatedBy = actor.ToRef().ToColumn();
        await db.WriteAsync(async tx =>
        {
            await guard.BeginAsync(tx); // reiht gleichzeitige Einrichtungen hintereinander
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM security_users") > 0) throw SecurityErrors.SetupDone.Error();
            await accounts.InsertAsync(tx, user);
            var role = await tx.ScalarAsync<string>("SELECT id FROM security_roles WHERE built_in = 'administrator'") ?? throw new InvalidOperationException("Die Administratorrolle fehlt.");
            await AccountStore.SetRolesAsync(tx, PrincipalKind.User, user.Id, [role]);
            await RightsGuard.EnsureAdministratorAsync(tx);
            await settings.UpdateAsync<GeneralSettings>(tx, actor, s => s with
            {
                InstanceName = instanceName,
                PublicUrl = string.IsNullOrWhiteSpace(input.PublicUrl) ? null : input.PublicUrl.Trim(),
                DefaultLanguage = language,
                TimeZone = input.TimeZone!,
                EnvironmentKind = input.Environment?.Kind ?? EnvironmentKind.Production,
                EnvironmentName = string.IsNullOrWhiteSpace(input.Environment?.Name) ? null : input.Environment.Name.Trim(),
                EnvironmentColor = string.IsNullOrWhiteSpace(input.Environment?.Color) ? null : input.Environment.Color,
            });
            await audit.AppendAsync(tx, actor, new AuditEntry("security", "setup.completed") { Target = new AuditTarget("user", user.Id, user.UserName), Details = new { instanceName, unattended } });
        }, ct);
        _done = true;
        RemoveCodeFile();
        return user.Id;
    }

    /// <summary>
    /// Der Code gilt nicht mehr, sobald es ein Konto gibt; die Datei ist nur noch Ballast. Löschen zwei Anfragen gleichzeitig, meldet Windows
    /// der zweiten „Zugriff verweigert“ – daran darf die Einrichtung nicht scheitern.
    /// </summary>
    private void RemoveCodeFile()
    {
        var path = folder.Path(CodeFile);
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug("Datei mit dem Einrichtungscode ließ sich nicht löschen: {Message}", ex.Message);
        }
    }

    private string LoadCode()
    {
        var path = folder.Path(CodeFile);
        if (!string.IsNullOrWhiteSpace(options.Setup.Code))
        {
            // Der Code schützt den ersten Administrator; ein kurzer ließe sich erraten, einer nur aus Trennzeichen wäre gar keiner.
            return Clean(options.Setup.Code).Length >= CodeLength
                ? options.Setup.Code
                : throw new ConfigurationException($"Der vorgegebene Einrichtungscode (WINDFANG_SETUP_CODE, setup.code) braucht mindestens {CodeLength} Buchstaben oder Ziffern.");
        }
        if (File.Exists(path) && File.ReadAllText(path).Trim() is var stored && Clean(stored).Length >= CodeLength) return stored; // Neustart: derselbe Code
        var letters = RandomNumberGenerator.GetString(Alphabet, CodeLength);
        var code = $"{letters[..4]}-{letters[4..8]}-{letters[8..]}";
        DataFolder.WritePrivateFile(path, Encoding.ASCII.GetBytes(code + Environment.NewLine));
        return code;
    }

    /// <summary>Nur was zählt: Groß- und Kleinschreibung, Striche und Leerzeichen sind beim Abtippen gleichgültig.</summary>
    private static string Clean(string? code) => new([.. (code ?? "").Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    private static byte[] Digest(string? code) => SHA256.HashData(Encoding.UTF8.GetBytes(Clean(code)));
}
