// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Windfang.Core.Data;

namespace Windfang.Core.Security.Ldap;

/// <summary>Art des Verzeichnisses; bestimmt die Vorgaben für Filter und Attribute.</summary>
public enum LdapKind
{
    /// <summary>Active Directory.</summary>
    ActiveDirectory,

    /// <summary>Anderes, z. B. OpenLDAP.</summary>
    Generic,
}

/// <summary>Wie der Server im Verzeichnis sucht.</summary>
public enum LdapBind
{
    /// <summary>Mit einem Dienstkonto, das lesen darf. Nötig für den regelmäßigen Abgleich.</summary>
    Service,

    /// <summary>Mit dem Konto der Person, die sich anmeldet.</summary>
    Direct,
}

/// <summary>Einstellungen eines Verzeichnisses, ohne Kennwort. Leere Angaben gelten nach der Art des Verzeichnisses.</summary>
public sealed record LdapSettings
{
    /// <summary>Art.</summary>
    public LdapKind Directory { get; init; }

    /// <summary>Server in der Reihenfolge, in der sie versucht werden: <c>rechner</c> oder <c>rechner:port</c>.</summary>
    public IReadOnlyList<string> Servers { get; init; } = [];

    /// <summary>Schutz der Verbindung.</summary>
    public LdapSecurity Security { get; init; }

    /// <summary>Zertifikate der eigenen Zertifizierungsstelle (PEM); ohne sie gelten die des Betriebssystems.</summary>
    public string? Certificates { get; init; }

    /// <summary>Dienstkonto oder direkte Anmeldung.</summary>
    public LdapBind Bind { get; init; }

    /// <summary>Dienstkonto: DN oder <c>name@firma.example</c>.</summary>
    public string? ServiceUser { get; init; }

    /// <summary>Name für die direkte Anmeldung; <c>{user}</c> steht für die Eingabe, z. B. <c>{user}@firma.example</c>.</summary>
    public string? DirectName { get; init; }

    /// <summary>Ab hier wird gesucht, z. B. <c>DC=firma,DC=example</c>.</summary>
    public string BaseDn { get; init; } = "";

    /// <summary>Filter für Personen; <c>{user}</c> steht für die Eingabe.</summary>
    public string? UserFilter { get; init; }

    /// <summary>Ab hier werden Gruppen gesucht; leer = wie Personen.</summary>
    public string? GroupBaseDn { get; init; }

    /// <summary>Attribut mit der unveränderlichen Kennung einer Person.</summary>
    public string? SubjectAttribute { get; init; }

    /// <summary>Attribut mit dem Anmeldenamen.</summary>
    public string? UserNameAttribute { get; init; }

    /// <summary>Attribut mit dem Anzeigenamen.</summary>
    public string? DisplayNameAttribute { get; init; }

    /// <summary>Attribut mit der E-Mail.</summary>
    public string? EmailAttribute { get; init; }

    /// <summary>Attribut mit der unveränderlichen Kennung einer Gruppe.</summary>
    public string? GroupSubjectAttribute { get; init; }

    /// <summary>Zeitlimit je Anfrage in Sekunden.</summary>
    public int TimeoutSeconds { get; init; } = 10;

    /// <summary>Abgleich alle so viele Minuten; 0 = nur beim Anmelden. Braucht ein Dienstkonto.</summary>
    public int SyncMinutes { get; init; } = 60;
}

/// <summary>Person im Verzeichnis.</summary>
internal sealed record LdapPerson(string Dn, string Subject, string UserName, string? DisplayName, string? Email, bool Disabled);

/// <summary>Gruppe im Verzeichnis.</summary>
/// <param name="Id">Unveränderliche Kennung (SID, entryUUID).</param>
/// <param name="Name">Name.</param>
/// <param name="Path">Ort im Verzeichnis (DN).</param>
/// <param name="Description">Beschreibung.</param>
public sealed record DirectoryGroup(string Id, string Name, string? Path, string? Description);

/// <summary>Verzeichnis ist nicht erreichbar, nicht vertrauenswürdig oder lehnt den Server ab; nicht die Schuld der Person, die sich anmeldet.</summary>
/// <param name="step"><c>connect</c>, <c>service</c> oder <c>search</c>.</param>
/// <param name="message">Einzelheit für Protokoll und Probe.</param>
/// <param name="inner">Ursache.</param>
internal sealed class DirectoryException(string step, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Step => step;
}

/// <summary>Fragt ein Verzeichnis: Anmeldung prüfen, Personen und Gruppen nachschlagen.</summary>
internal sealed class LdapDirectory(LdapSettings settings, string? servicePassword, WindfangOptions? options = null)
{
    private const int MaxGroups = 2000;
    private const int MaxNesting = 10;
    private const int Disabled = 2; // userAccountControl: ACCOUNTDISABLE

    private readonly bool _windows = settings.Directory == LdapKind.ActiveDirectory;

    private string SubjectAttribute => settings.SubjectAttribute ?? (_windows ? "objectGUID" : "entryUUID");

    private string GroupSubjectAttribute => settings.GroupSubjectAttribute ?? (_windows ? "objectSid" : "entryUUID");

    private string UserNameAttribute => settings.UserNameAttribute ?? (_windows ? "sAMAccountName" : "uid");

    private string DisplayNameAttribute => settings.DisplayNameAttribute ?? (_windows ? "displayName" : "cn");

    private string EmailAttribute => settings.EmailAttribute ?? "mail";

    private string GroupBaseDn => settings.GroupBaseDn ?? settings.BaseDn;

    /// <summary>Sucht mit einem Dienstkonto.</summary>
    public bool UsesService => settings.Bind == LdapBind.Service;

    /// <summary>Filter für Personen, wenn keiner eingetragen ist.</summary>
    public static string DefaultUserFilter(LdapKind kind) => kind == LdapKind.ActiveDirectory
        ? "(&(objectCategory=person)(objectClass=user)(|(sAMAccountName={user})(userPrincipalName={user})))"
        : "(&(objectClass=person)(uid={user}))";

    /// <summary>Verbindet mit dem ersten Server, der antwortet, und meldet dort das Dienstkonto an, falls es eins gibt.</summary>
    public async Task<LdapConnection> OpenAsync(CancellationToken ct)
    {
        var problems = new List<string>();
        Exception? last = null;
        foreach (var server in settings.Servers)
        {
            LdapConnection? connection = null;
            try
            {
                if (!LdapEndpoint.TryParse(server, settings.Security, ReadCertificates(settings.Certificates), TimeSpan.FromSeconds(settings.TimeoutSeconds), out var endpoint)) throw new IOException($"„{server}“ ist keine Adresse.");
                options?.RequireReachable(endpoint.Host);
                connection = await LdapConnection.ConnectAsync(endpoint, ct);
                if (settings.Bind == LdapBind.Service) await BindServiceAsync(connection, ct);
                return connection;
            }
            catch (Exception ex) when (IsConnectionProblem(ex) || ex is LdapException)
            {
                if (connection is not null) await connection.DisposeAsync();
                problems.Add($"{server}: {Reason(ex)}");
                last = ex;
            }
            catch (DirectoryException)
            {
                await connection!.DisposeAsync();
                throw;
            }
        }
        throw new DirectoryException("connect", string.Join("; ", problems), last);
    }

    /// <summary>Prüft Name und Kennwort; <c>null</c>, wenn es die Person nicht gibt, sie gesperrt ist oder das Kennwort nicht stimmt.</summary>
    /// <param name="input">Eingegebener Name, auch <c>FIRMA\name</c> oder <c>name@firma.example</c>.</param>
    /// <param name="password">Kennwort.</param>
    /// <param name="ct">Abbruch.</param>
    public async Task<(LdapPerson Person, IReadOnlyList<string> Groups)?> AuthenticateAsync(string input, string password, CancellationToken ct)
    {
        var name = input.Trim();
        if (_windows && name.IndexOf('\\') is >= 0 and var slash) name = name[(slash + 1)..];
        if (name.Length == 0 || password.Length == 0) return null;
        await using var connection = await OpenAsync(ct);
        try
        {
            if (settings.Bind == LdapBind.Direct && !await TryBindAsync(connection, DirectName(name), password, ct)) return null;
            var found = await FindAsync(connection, name, ct);
            if (found is null) return null;
            // Entscheidend ist immer die Anmeldung mit genau dem gefundenen Eintrag: Bei der direkten Anmeldung könnten Eingabe und
            // Treffer sonst zwei verschiedene Personen sein.
            if (!await TryBindAsync(connection, found.Dn, password, ct) || found.Disabled) return null;
            if (settings.Bind == LdapBind.Service) await BindServiceAsync(connection, ct);
            return (found, await GroupsAsync(connection, found, ct));
        }
        catch (Exception ex) when (IsConnectionProblem(ex) || ex is LdapException)
        {
            throw new DirectoryException("search", Reason(ex), ex);
        }
    }

    /// <summary>Sucht eine Person nach ihrem Anmeldenamen; <c>null</c>, wenn es keine oder mehrere gibt.</summary>
    public async Task<LdapPerson?> FindAsync(LdapConnection connection, string name, CancellationToken ct)
    {
        var filter = (settings.UserFilter ?? DefaultUserFilter(settings.Directory)).Replace("{user}", LdapFilter.Escape(name), StringComparison.Ordinal);
        var entries = await connection.SearchAsync(settings.BaseDn, true, filter, UserAttributes(), 2, ct);
        return entries.Count == 1 ? Person(entries[0]) : null;
    }

    /// <summary>Schlägt bekannte Personen nach; wer fehlt, steht nicht mehr im Verzeichnis (oder passt nicht mehr zum Filter).</summary>
    public async Task<IReadOnlyDictionary<string, LdapPerson>> LoadAsync(LdapConnection connection, IReadOnlyCollection<string> subjects, CancellationToken ct)
    {
        var result = new Dictionary<string, LdapPerson>(StringComparer.Ordinal);
        var all = (settings.UserFilter ?? DefaultUserFilter(settings.Directory)).Replace("{user}", "*", StringComparison.Ordinal);
        foreach (var part in subjects.Chunk(40))
        {
            var filter = $"(&{all}(|{string.Concat(part.Select(s => $"({SubjectAttribute}={SubjectFilter(s)})"))}))";
            foreach (var entry in await connection.SearchAsync(settings.BaseDn, true, filter, UserAttributes(), part.Length * 2, ct))
            {
                var person = Person(entry);
                result[person.Subject] = person;
            }
        }
        return result;
    }

    /// <summary>Kennungen aller Gruppen einer Person, auch über andere Gruppen.</summary>
    public async Task<IReadOnlyList<string>> GroupsAsync(LdapConnection connection, LdapPerson person, CancellationToken ct)
    {
        if (_windows && settings.GroupSubjectAttribute is null)
        {
            // Rechnet der Server selbst aus, einschließlich der Hauptgruppe und aller Verschachtelungen.
            var entries = await connection.SearchAsync(person.Dn, false, "(objectClass=*)", ["tokenGroups"], 1, ct);
            return entries.Count == 0 ? [] : [.. entries[0].Bytes("tokenGroups").Select(Sid).OfType<string>().Distinct(StringComparer.Ordinal)];
        }
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { person.Dn };
        IReadOnlyList<string> level = [person.Dn];
        for (var depth = 0; depth < MaxNesting && level.Count > 0 && ids.Count < MaxGroups; depth++)
        {
            var next = new List<string>();
            foreach (var part in level.Chunk(20))
            {
                var members = string.Concat(part.Select(dn => LdapFilter.Escape(dn)).Select(dn => $"(member={dn})(uniqueMember={dn})"));
                if (depth == 0) members += $"(memberUid={LdapFilter.Escape(person.UserName)})";
                foreach (var entry in await connection.SearchAsync(GroupBaseDn, true, $"(|{members})", [GroupSubjectAttribute], MaxGroups, ct))
                {
                    if (!seen.Add(entry.Dn)) continue;
                    if (Id(entry, GroupSubjectAttribute) is { } id) ids.Add(id);
                    next.Add(entry.Dn);
                }
            }
            level = next;
        }
        return [.. ids];
    }

    /// <summary>Sucht Gruppen zum Zuordnen.</summary>
    public async Task<IReadOnlyList<DirectoryGroup>> SearchGroupsAsync(LdapConnection connection, string text, CancellationToken ct)
    {
        var part = LdapFilter.Escape(text.Trim());
        var name = part.Length == 0 ? "*" : $"*{part}*";
        var filter = _windows
            ? $"(&(objectCategory=group)(|(cn={name})(sAMAccountName={name})))"
            : $"(&(|(objectClass=groupOfNames)(objectClass=groupOfUniqueNames)(objectClass=posixGroup)(objectClass=group))(cn={name}))";
        try
        {
            return
            [
                .. (await connection.SearchAsync(GroupBaseDn, true, filter, ["cn", "description", GroupSubjectAttribute], 100, ct))
                    .Select(e => Id(e, GroupSubjectAttribute) is { } id ? new DirectoryGroup(id, e.Text("cn") ?? e.Dn, e.Dn, e.Text("description")) : null).OfType<DirectoryGroup>()
                    .OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase),
            ];
        }
        catch (Exception ex) when (IsConnectionProblem(ex) || ex is LdapException)
        {
            throw new DirectoryException("search", Reason(ex), ex);
        }
    }

    /// <summary>Liest PEM-Zertifikate; wirft <see cref="CryptographicException"/>, wenn nichts Lesbares darin steht.</summary>
    public static X509Certificate2Collection? ReadCertificates(string? pem)
    {
        if (string.IsNullOrWhiteSpace(pem)) return null;
        var result = new X509Certificate2Collection();
        result.ImportFromPem(pem);
        return result.Count > 0 ? result : throw new CryptographicException("Kein Zertifikat gefunden.");
    }

    /// <summary>Macht aus einer Eingabe einen Wert, der in einem DN nur Wert sein kann (RFC 4514).</summary>
    public static string EscapeDn(string value)
    {
        var text = new StringBuilder(value.Length + 8);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c < ' ') text.Append('\\').Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
            else if (c is ',' or '+' or '"' or '\\' or '<' or '>' or ';' or '=' || (c == '#' && i == 0) || (c == ' ' && (i == 0 || i == value.Length - 1))) text.Append('\\').Append(c);
            else text.Append(c);
        }
        return text.ToString();
    }

    /// <summary>SID in der üblichen Schreibweise.</summary>
    public static string? Sid(byte[] bytes)
    {
        if (bytes.Length < 8 || bytes.Length != 8 + 4 * bytes[1]) return null;
        long authority = 0;
        for (var i = 2; i < 8; i++) authority = (authority << 8) | bytes[i];
        var text = new StringBuilder($"S-{bytes[0]}-{authority}");
        for (var i = 8; i < bytes.Length; i += 4) text.Append('-').Append(BitConverter.ToUInt32(bytes, i).ToString(CultureInfo.InvariantCulture));
        return text.ToString();
    }

    /// <summary>Kurzer Grund einer gescheiterten Verbindung.</summary>
    public static string Reason(Exception ex) => ex is AuthenticationException { InnerException: { } inner } ? inner.Message : ex.Message;

    private static bool IsConnectionProblem(Exception ex) => ex is IOException or SocketException or TimeoutException or AuthenticationException or CryptographicException;

    private async Task BindServiceAsync(LdapConnection connection, CancellationToken ct)
    {
        try
        {
            await connection.BindAsync(settings.ServiceUser ?? "", servicePassword ?? "", ct);
        }
        catch (LdapException ex)
        {
            throw new DirectoryException("service", ex.Message, ex);
        }
    }

    private static async Task<bool> TryBindAsync(LdapConnection connection, string name, string password, CancellationToken ct)
    {
        try
        {
            await connection.BindAsync(name, password, ct);
            return true;
        }
        catch (LdapException ex) when (ex.Code is LdapException.InvalidCredentials or LdapException.NoSuchObject or 34 or 53 or 19 or 50)
        {
            // falsches Kennwort, unbekannter Name, ungültiger DN; 53, 19 und 50 melden Server für gesperrte und abgelaufene Konten
            return false;
        }
    }

    private string DirectName(string name)
    {
        var template = settings.DirectName ?? "{user}";
        if (template.Contains('=')) return template.Replace("{user}", EscapeDn(name), StringComparison.Ordinal);
        return name.Contains('@') ? name : template.Replace("{user}", name, StringComparison.Ordinal);
    }

    private string[] UserAttributes() => [SubjectAttribute, UserNameAttribute, DisplayNameAttribute, EmailAttribute, "userAccountControl", "accountExpires", "pwdAccountLockedTime", "nsAccountLock"];

    private LdapPerson Person(LdapEntry entry)
    {
        var subject = Id(entry, SubjectAttribute) ?? throw new LdapException(-1, $"„{entry.Dn}“ hat kein lesbares Attribut {SubjectAttribute}.");
        var name = entry.Text(UserNameAttribute) ?? throw new LdapException(-1, $"„{entry.Dn}“ hat kein lesbares Attribut {UserNameAttribute}.");
        return new LdapPerson(entry.Dn, subject, Cut(name)!, Cut(entry.Text(DisplayNameAttribute)), Cut(entry.Text(EmailAttribute)), IsDisabled(entry));

        static string? Cut(string? text) => text?.Length > 200 ? text[..200] : text;
    }

    private static bool IsDisabled(LdapEntry entry)
    {
        if (int.TryParse(entry.Text("userAccountControl"), CultureInfo.InvariantCulture, out var flags) && (flags & Disabled) != 0) return true;
        // 0 und der größte Wert heißen „nie“
        if (long.TryParse(entry.Text("accountExpires"), CultureInfo.InvariantCulture, out var expires) && expires is > 0 and < 2650467743990000000 && DateTimeOffset.FromFileTime(expires) <= DateTimeOffset.UtcNow) return true;
        return entry.Text("pwdAccountLockedTime") is not null || string.Equals(entry.Text("nsAccountLock"), "true", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Id(LdapEntry entry, string attribute)
    {
        if (entry.Bytes(attribute) is not [{ Length: > 0 } value, ..]) return null;
        if (attribute.Equals("objectGUID", StringComparison.OrdinalIgnoreCase)) return value.Length == 16 ? new Guid(value).ToString() : null;
        return attribute.Equals("objectSid", StringComparison.OrdinalIgnoreCase) ? Sid(value) : Encoding.UTF8.GetString(value);
    }

    private string SubjectFilter(string subject)
    {
        if (SubjectAttribute.Equals("objectGUID", StringComparison.OrdinalIgnoreCase) && Guid.TryParse(subject, out var guid)) return LdapFilter.Escape(guid.ToByteArray());
        return LdapFilter.Escape(subject); // eine SID nimmt Active Directory auch als Text
    }
}
