// SPDX-License-Identifier: MIT
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Windfang.Core;

/// <summary>
/// Kennungen: UUIDv7 als 32 Hex-Zeichen, dadurch zeitlich sortierbar. Hinter der Millisekunde steht ein Zähler des Prozesses, damit auch
/// Kennungen derselben Millisekunde in der Reihenfolge ihrer Vergabe sortieren; die letzten 48 Bit sind zufällig.
/// </summary>
public static class Ids
{
    private static int _sequence = RandomNumberGenerator.GetInt32(int.MaxValue);

    /// <summary>Neue Kennung.</summary>
    public static string New() => New(DateTimeOffset.UtcNow);

    /// <summary>Neue Kennung mit vorgegebener Zeit (Tests, nachgereichte Einträge).</summary>
    public static string New(DateTimeOffset time)
    {
        var milliseconds = time.ToUnixTimeMilliseconds();
        ArgumentOutOfRangeException.ThrowIfNegative(milliseconds, nameof(time));
        var sequence = Interlocked.Increment(ref _sequence); // 26 Bit davon: 12 hinter der Version, 14 hinter der Variante
        return $"{milliseconds:x12}7{(sequence >> 14) & 0xFFF:x3}{0x8000 | (sequence & 0x3FFF):x4}{RandomNumberGenerator.GetHexString(12, lowercase: true)}";
    }

    /// <summary>Hat die Form einer Kennung (32 Hex-Zeichen, klein).</summary>
    public static bool IsValid([NotNullWhen(true)] string? text) =>
        text is { Length: 32 } && text.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}

/// <summary>Vergleichsschlüssel für Namen: NFKC, klein, getrimmt, innere Leerräume zusammengefasst. Ersetzt jedes <c>COLLATE</c>.</summary>
public static class NameKey
{
    /// <summary>Schlüssel eines Namens.</summary>
    public static string Of(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        var text = Fold(name).Trim();
        var result = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c)) result.Append(c);
            else if (result.Length > 0 && result[^1] != ' ') result.Append(' ');
        }
        return result.ToString();
    }

    /// <summary>Nur Schreibweise angleichen (NFKC, klein) – für die Suche in ganzen Texten.</summary>
    public static string Fold(string text)
    {
        try
        {
            return text.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return text.ToLowerInvariant(); // ungültige Ersatzzeichenpaare lassen sich nicht normalisieren
        }
    }
}

/// <summary>Uhr des Servers über <see cref="TimeProvider"/>, auf Millisekunden gerundet wie in der Datenbank.</summary>
public sealed class Clock(TimeProvider time)
{
    /// <summary>Zugrunde liegende Zeitquelle, z. B. für <see cref="Task.Delay(TimeSpan, TimeProvider)"/>.</summary>
    public TimeProvider Time { get; } = time;

    /// <summary>Jetzt in UTC.</summary>
    public DateTimeOffset Now => DateTimeOffset.FromUnixTimeMilliseconds(UnixMs);

    /// <summary>Jetzt als Unix-Millisekunden, das Format aller Zeitspalten.</summary>
    public long UnixMs => Time.GetUtcNow().ToUnixTimeMilliseconds();

    /// <summary>
    /// Späteres kann niemand ehrlich eingetragen haben: Eine Uhr ging eine Zeit lang vor und ist wieder gestellt. Wer auf gespeicherte Zeiten wartet, glaubt solchen nicht,
    /// sonst wartet er, bis die falsche Zeit wirklich da ist. Der Abstand lässt Knoten Platz, deren Uhren nicht ganz gleich gehen.
    /// </summary>
    public DateTimeOffset Ahead => Now.AddMinutes(5);
}

/// <summary>Aufzählungen als Text (camelCase), in Datenbank und API gleich.</summary>
public static class EnumText
{
    /// <summary>Text eines Wertes, z. B. <c>InWork</c> → <c>inWork</c>.</summary>
    public static string Of<T>(T value) where T : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    /// <summary>Wert zum Text; unbekannter Text ist ein Fehler (Daten einer neueren Fassung).</summary>
    public static T Parse<T>(string text) where T : struct, Enum =>
        TryParse<T>(text, out var value) ? value : throw new FormatException($"Unbekannter Wert „{text}“ für {typeof(T).Name}.");

    /// <summary>Wert zum Text, ohne Ausnahme. Zahlen gelten nicht.</summary>
    public static bool TryParse<T>(string? text, out T value) where T : struct, Enum
    {
        value = default;
        return !string.IsNullOrEmpty(text) && char.IsAsciiLetter(text[0]) && !text.Contains(',')
            && Enum.TryParse(text, ignoreCase: true, out value) && Enum.IsDefined(value);
    }
}

/// <summary>
/// Feld einer Änderungsanfrage, das fehlen darf: <see cref="HasValue"/> unterscheidet „nicht angegeben“ von „auf null gesetzt“.
/// </summary>
public readonly record struct Optional<T>(T Value, bool HasValue)
{
    /// <summary>Angegebener Wert.</summary>
    public static implicit operator Optional<T>(T value) => new(value, true);

    /// <summary>Angegebener Wert, sonst der bisherige.</summary>
    public T Or(T current) => HasValue ? Value : current;
}

/// <summary>Wer etwas tut.</summary>
public enum ActorKind
{
    /// <summary>Angemeldete Person.</summary>
    User,

    /// <summary>API-Zugang eines Fremdprogramms.</summary>
    ApiClient,

    /// <summary>Der Server selbst (Aufgaben, Befehlszeile).</summary>
    System,

    /// <summary>Nicht angemeldet.</summary>
    Anonymous,
}

/// <summary>Handelnder einer Änderung, so wie er im Verlauf steht.</summary>
public sealed record Actor(string? UserId, string DisplayName, ActorKind Kind, string? Address, string? ApiClientId)
{
    /// <summary>Der Server selbst.</summary>
    public static Actor System(string name = "Windfang") => new(null, name, ActorKind.System, null, null);

    /// <summary>Noch nicht angemeldet.</summary>
    public static Actor Anonymous(string? address) => new(null, "", ActorKind.Anonymous, address, null);

    /// <summary>Kennung des Kontos oder des API-Zugangs.</summary>
    public string? Id => UserId ?? ApiClientId;

    /// <summary>Verweis für Antworten und die Spalten <c>created_by</c>/<c>updated_by</c>.</summary>
    public PrincipalRef ToRef() => new(Id, DisplayName, Kind);
}

/// <summary>Verweis auf eine Person, Gruppe oder einen Zugang mit dem Namen zum Zeitpunkt des Eintrags.</summary>
public sealed record PrincipalRef(string? Id, string Name, ActorKind Kind)
{
    /// <summary>Textform für Datenbankspalten <c>created_by</c>/<c>updated_by</c>.</summary>
    public string ToColumn() => $"{EnumText.Of(Kind)}|{Id}|{Name}";

    /// <summary>Liest die Textform; <c>null</c> bleibt <c>null</c>.</summary>
    public static PrincipalRef? FromColumn(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var parts = text.Split('|', 3);
        return parts.Length == 3 && EnumText.TryParse<ActorKind>(parts[0], out var kind)
            ? new PrincipalRef(parts[1].Length == 0 ? null : parts[1], parts[2], kind)
            : new PrincipalRef(null, text, ActorKind.System);
    }
}

/// <summary>Verweis auf ein Ding mit Namen.</summary>
public sealed record NamedRef(string Id, string Name);

/// <summary>Eine Seite einer Liste.</summary>
/// <param name="Items">Einträge.</param>
/// <param name="Next">Zeiger für die nächste Seite oder <c>null</c>.</param>
/// <param name="Total">Gesamtzahl, nur auf der ersten Seite.</param>
public sealed record Page<T>(IReadOnlyList<T> Items, string? Next, long? Total)
{
    /// <summary>Dieselbe Seite mit umgewandelten Einträgen.</summary>
    public Page<TOut> Select<TOut>(Func<T, TOut> map) => new([.. Items.Select(map)], Next, Total);
}

/// <summary>Ergebnis einer Sammelaktion.</summary>
public sealed record BulkResult(IReadOnlyList<BulkItem> Results)
{
    /// <summary>Führt eine Aktion je Kennung aus; ein Fehler betrifft nur seinen Eintrag.</summary>
    public static async Task<BulkResult> RunAsync(IEnumerable<string> ids, Func<string, Task> action)
    {
        var results = new List<BulkItem>();
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            try
            {
                await action(id);
                results.Add(new BulkItem(id, true));
            }
            catch (ApiException ex)
            {
                results.Add(new BulkItem(id, false, ex.ToInfo()));
            }
        }
        return new BulkResult(results);
    }
}

/// <summary>Ergebnis für einen Eintrag einer Sammelaktion.</summary>
public sealed record BulkItem(string Id, bool Ok, ErrorInfo? Error = null);
