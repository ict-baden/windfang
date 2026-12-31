// SPDX-License-Identifier: MIT
namespace Windfang.Core;

/// <summary>
/// Ein Fehler der API: Status, fester Code <c>WFG-nnnn</c> und Textschlüssel. Jedes Modul sammelt seine Fehler als
/// <c>public static readonly ErrorCode</c> in einer Klasse; ein Test prüft Eindeutigkeit und den Eintrag in docs/error-codes.md.
/// </summary>
public sealed record ErrorCode(int Status, string Code, string Key)
{
    /// <summary>Fehler mit Werten für den Text, z. B. <c>throw CatalogErrors.Unknown.With(("user", name))</c>.</summary>
    public ApiException With(params (string Name, object? Value)[] args) =>
        new(Status, Code, Key, args.Length == 0 ? null : args.ToDictionary(a => a.Name, a => a.Value));

    /// <summary>Fehler ohne Werte.</summary>
    public ApiException Error() => new(Status, Code, Key);

    /// <summary>Fehler mit Angaben je Feld.</summary>
    public ApiException ForField(string field, string? key = null, params (string Name, object? Value)[] args)
    {
        var values = args.ToDictionary(a => a.Name, a => a.Value);
        return new ApiException(Status, Code, Key, values)
        {
            Fields = new Dictionary<string, IReadOnlyList<FieldError>> { [field] = [new FieldError(key ?? Key, values)] },
        };
    }
}

/// <summary>Ein Fehler an einem Feld der Anfrage: Textschlüssel und Werte.</summary>
public sealed record FieldError(string Key, IReadOnlyDictionary<string, object?>? Args = null);

/// <summary>
/// Fehler mit fester Bedeutung für den Aufrufer. Der Host macht daraus die JSON-Antwort nach ARCHITEKTUR.md Abschnitt 4;
/// der Text entsteht erst in der Oberfläche aus <see cref="Key"/> und <see cref="Args"/>.
/// </summary>
public sealed class ApiException : Exception
{
    /// <summary>Fehler mit Status, Code, Textschlüssel und Werten.</summary>
    public ApiException(int status, string code, string key, IReadOnlyDictionary<string, object?>? args = null, Exception? inner = null)
        : base($"{code} {key}{Describe(args)}", inner)
    {
        Status = status;
        Code = code;
        Key = key;
        Args = args ?? new Dictionary<string, object?>();
    }

    /// <summary>HTTP-Status.</summary>
    public int Status { get; }

    /// <summary>Fester Code, z. B. <c>WFG-1005</c>.</summary>
    public string Code { get; }

    /// <summary>Textschlüssel der Sprachdateien.</summary>
    public string Key { get; }

    /// <summary>Werte für den Text.</summary>
    public IReadOnlyDictionary<string, object?> Args { get; }

    /// <summary>Fehler je Feld (nur bei 422 und vergebenen Namen).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FieldError>>? Fields { get; init; }

    /// <summary>Kurzform für Sammelergebnisse.</summary>
    public ErrorInfo ToInfo() => new(Code, Key, Args);

    private static string Describe(IReadOnlyDictionary<string, object?>? args) =>
        args is null || args.Count == 0 ? "" : " (" + string.Join(", ", args.Select(a => $"{a.Key}={a.Value}")) + ")";
}

/// <summary>Fehler in Antworten, die trotzdem 200 sind (Sammelaktionen, gespeicherte Fehler).</summary>
public sealed record ErrorInfo(string Code, string Key, IReadOnlyDictionary<string, object?>? Args = null);

/// <summary>Text als Wert für einen Platzhalter eines anderen Texts; Server und Oberfläche übersetzen ihn beim Einsetzen, auch in einer Liste.</summary>
/// <param name="Key">Schlüssel in den Sprachdateien.</param>
/// <param name="Args">Werte für die Platzhalter.</param>
public sealed record LocalizedText(string Key, IReadOnlyDictionary<string, object?>? Args = null);

/// <summary>Allgemeine Fehler (1000–1009, 1011, 1013, 1015–1019, 1022).</summary>
public static class CommonErrors
{
    /// <summary>Der Name in der Zeile <c>Host</c> gehört nicht zu diesem Server.</summary>
    public static readonly ErrorCode UnknownHost = new(400, "WFG-1019", "common.unknownHost");

    /// <summary>Unerwarteter Fehler; Einzelheiten stehen nur im Protokoll.</summary>
    public static readonly ErrorCode Internal = new(500, "WFG-1000", "common.internal");

    /// <summary>Anfrage nicht lesbar oder unbekanntes Filter-/Sortierfeld.</summary>
    public static readonly ErrorCode BadRequest = new(400, "WFG-1001", "common.badRequest");

    /// <summary>Datenbank oder Dienst gerade nicht verfügbar.</summary>
    public static readonly ErrorCode Unavailable = new(503, "WFG-1002", "common.unavailable");

    /// <summary>Auf dem Datenträger des Servers ist kein Platz mehr; geschrieben wurde nichts.</summary>
    public static readonly ErrorCode DiskFull = new(507, "WFG-1022", "common.diskFull");

    /// <summary>Eingaben ungültig, siehe Felder.</summary>
    public static readonly ErrorCode Invalid = new(422, "WFG-1003", "common.invalid");

    /// <summary>Gibt es nicht oder darf nicht gesehen werden.</summary>
    public static readonly ErrorCode NotFound = new(404, "WFG-1004", "common.notFound");

    /// <summary>Inzwischen geändert (veraltete Fassung).</summary>
    public static readonly ErrorCode Changed = new(409, "WFG-1005", "common.changed");

    /// <summary>Name schon vergeben.</summary>
    public static readonly ErrorCode NameTaken = new(409, "WFG-1006", "common.nameTaken");

    /// <summary>Schreiben ohne Angabe der Fassung.</summary>
    public static readonly ErrorCode VersionRequired = new(428, "WFG-1007", "common.versionRequired");

    /// <summary>Zu viele Anfragen.</summary>
    public static readonly ErrorCode TooManyRequests = new(429, "WFG-1008", "common.tooManyRequests");

    /// <summary>Server ist noch nicht eingerichtet.</summary>
    public static readonly ErrorCode SetupRequired = new(503, "WFG-1009", "common.setupRequired");

    /// <summary>Recht fehlt.</summary>
    public static readonly ErrorCode Forbidden = new(403, "WFG-1011", "common.forbidden");

    /// <summary>Schreibende Browseranfrage ohne Kennzeichen oder von einer fremden Seite.</summary>
    public static readonly ErrorCode CrossSite = new(403, "WFG-1013", "common.crossSite");

    /// <summary>Anfrage zu groß.</summary>
    public static readonly ErrorCode TooLarge = new(413, "WFG-1015", "common.tooLarge");

    /// <summary>Verfahren (GET, POST …) oder Inhaltstyp passt nicht.</summary>
    public static readonly ErrorCode NotAllowed = new(405, "WFG-1016", "common.notAllowed");

    /// <summary>Inhaltstyp wird nicht angenommen.</summary>
    public static readonly ErrorCode UnsupportedMedia = new(415, "WFG-1017", "common.unsupportedMedia");

    /// <summary>Wird noch verwendet und kann nicht gelöscht werden.</summary>
    public static readonly ErrorCode InUse = new(409, "WFG-1018", "common.inUse");
}

/// <summary>Sammelt Eingabefehler je Feld und wirft sie gemeinsam als 422.</summary>
public sealed class Validation
{
    private readonly Dictionary<string, List<FieldError>> _fields = new(StringComparer.Ordinal);

    /// <summary>Kein Fehler gefunden.</summary>
    public bool Ok => _fields.Count == 0;

    /// <summary>Gefundene Fehler je Feld.</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<FieldError>> Fields => _fields.ToDictionary(f => f.Key, f => (IReadOnlyList<FieldError>)f.Value);

    /// <summary>Fügt einen Fehler hinzu.</summary>
    public Validation Add(string field, string key, params (string Name, object? Value)[] args)
    {
        if (!_fields.TryGetValue(field, out var list)) _fields[field] = list = [];
        list.Add(new FieldError(key, args.ToDictionary(a => a.Name, a => a.Value)));
        return this;
    }

    /// <summary>Pflichttext: getrimmt, nicht leer, höchstens <paramref name="max"/> Zeichen, ohne Steuerzeichen.</summary>
    public string Required(string field, string? value, int max = 200)
    {
        var text = value?.Trim() ?? "";
        if (text.Length == 0) Add(field, "common.required");
        else Check(field, text, max, multiline: false);
        return text;
    }

    /// <summary>Freiwilliger Text: getrimmt, leer wird <c>null</c>.</summary>
    public string? Text(string field, string? value, int max = 200, bool multiline = false)
    {
        var text = value?.Trim();
        if (string.IsNullOrEmpty(text)) return null;
        Check(field, text, max, multiline);
        return text;
    }

    /// <summary>E-Mail-Adresse oder leer. Geprüft wird die Form, nicht die Erreichbarkeit.</summary>
    public string? Email(string field, string? value)
    {
        var text = Text(field, value, 254);
        if (text is not null && !MailAddressText.IsValid(text)) Add(field, "common.emailInvalid");
        return text;
    }

    /// <summary>Zahl in Grenzen.</summary>
    public long Range(string field, long value, long min, long max)
    {
        if (value < min || value > max) Add(field, "common.outOfRange", ("min", min), ("max", max));
        return value;
    }

    /// <summary>Wirft 422, wenn etwas nicht stimmt.</summary>
    public void ThrowIfInvalid()
    {
        if (!Ok) throw ToException();
    }

    /// <summary>422 mit den gefundenen Fehlern.</summary>
    public ApiException ToException() => new(CommonErrors.Invalid.Status, CommonErrors.Invalid.Code, CommonErrors.Invalid.Key) { Fields = Fields };

    private void Check(string field, string text, int max, bool multiline)
    {
        if (text.Length > max) Add(field, "common.tooLong", ("max", max));
        else if (text.Any(c => char.IsControl(c) && !(multiline && c is '\n' or '\r' or '\t'))) Add(field, "common.controlCharacters");
    }
}

/// <summary>Formprüfung für E-Mail-Adressen (eine Adresse, ohne Anzeigename, keine Zeilenumbrüche).</summary>
public static class MailAddressText
{
    /// <summary>Sieht wie eine einzelne Adresse <c>name@bereich</c> aus.</summary>
    public static bool IsValid(string text)
    {
        if (text.Length > 254 || text.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or ',' or ';' or '"')) return false;
        var at = text.LastIndexOf('@');
        if (at < 1 || at > 64 || at == text.Length - 1 || text.IndexOf('@') != at) return false;
        var domain = text[(at + 1)..];
        return Uri.CheckHostName(domain) is UriHostNameType.Dns && !domain.StartsWith('-') && !domain.EndsWith('.');
    }
}
