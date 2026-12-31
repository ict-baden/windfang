// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Security;

/// <summary>Seite des Servers. Auf welcher jemand ist, entscheidet der Anschluss, an dem die Anfrage ankam, nie etwas aus der Anfrage.</summary>
public enum Side
{
    /// <summary>Büroseite.</summary>
    Office,

    /// <summary>Anlagenseite.</summary>
    Plant,

    /// <summary>Verwaltung. Hier gelten die allgemeinen Rechte; Sendungen gibt hier niemand ab, frei oder heraus.</summary>
    Management,
}

/// <summary>Mengen von Seiten, wie sie an Konten und Anmeldediensten stehen.</summary>
public static class Sides
{
    /// <summary>Alle Seiten in der Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<Side> All { get; } = [Side.Office, Side.Plant, Side.Management];

    /// <summary>Form in der Datenbank: JSON-Liste ohne Doppelte in fester Reihenfolge.</summary>
    internal static string Write(IEnumerable<Side> sides) => JsonList.Of(sides.Distinct().Order().Select(EnumText.Of));

    /// <summary>Liest eine Spalte; was es nicht gibt, entfällt.</summary>
    internal static IReadOnlyList<Side> Read(string? column) => column is null ? [] : [.. WindfangJson.ReadList(column).Select(t => EnumText.TryParse<Side>(t, out var side) ? side : (Side?)null).OfType<Side>()];

    /// <summary>SQL-Bedingung: Die Spalte nennt diese Seite.</summary>
    internal static string Contains(string column, Side side) => $"{column} LIKE '%\"{EnumText.Of(side)}\"%'";

    /// <summary>Prüft eine Eingabe: mindestens eine Seite, keine unbekannte.</summary>
    internal static IReadOnlyList<Side> Check(Validation validation, IReadOnlyList<Side>? sides, string field = "sides")
    {
        if (sides is null or { Count: 0 }) validation.Add(field, "security.sidesRequired");
        else if (sides.Any(s => !Enum.IsDefined(s))) validation.Add(field, "common.unknownValue");
        return [.. (sides ?? []).Distinct().Order()];
    }
}
