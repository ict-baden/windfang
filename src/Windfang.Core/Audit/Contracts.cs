// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Core.Audit;

/// <summary>Systemverlauf: nur anfügen, verkettet, in derselben Transaktion wie die Änderung.</summary>
public interface IAuditLog
{
    /// <summary>Hängt einen Eintrag an. Nummer und Prüfsumme entstehen unmittelbar vor dem Commit.</summary>
    Task AppendAsync(DbTx tx, Actor actor, AuditEntry entry);

    /// <summary>Eintrag ohne zugehörige Änderung (Anmeldung, Export, abgewiesener Zugriff), in eigener Transaktion.</summary>
    Task WriteAsync(Actor actor, AuditEntry entry, CancellationToken ct = default);
}

/// <summary>Ein Eintrag. Texte: <c>audit.area.&lt;Bereich&gt;</c>, <c>audit.action.&lt;Vorgang&gt;</c>, <c>audit.target.&lt;Art&gt;</c>.</summary>
/// <param name="Area">Modul, z. B. <c>security</c>.</param>
/// <param name="Action">Vorgang, z. B. <c>file.checkedIn</c>.</param>
public sealed record AuditEntry(string Area, string Action)
{
    /// <summary>Betroffenes Ding.</summary>
    public AuditTarget? Target { get; init; }

    /// <summary>Alt- und Neuwerte.</summary>
    public IReadOnlyList<AuditChange> Changes { get; init; } = [];

    /// <summary>Weitere Angaben als Objekt; nie Geheimnisse.</summary>
    public object? Details { get; init; }

    /// <summary>Gelungen (Vorgabe) oder gescheitert.</summary>
    public bool Success { get; init; } = true;
}

/// <summary>Betroffenes Ding mit dem Namen zum Zeitpunkt des Eintrags.</summary>
public sealed record AuditTarget(string Type, string? Id, string? Name);

/// <summary>Geändertes Feld. Bei Geheimnissen steht nur, dass sie geändert wurden.</summary>
public sealed record AuditChange(string Field, object? Old, object? New)
{
    /// <summary>Geheimer Wert: <see cref="Old"/> und <see cref="New"/> bleiben leer.</summary>
    public bool Secret { get; init; }
}

/// <summary>Sammelt Änderungen; gleiche Werte entfallen.</summary>
public sealed class AuditChanges
{
    private readonly List<AuditChange> _items = [];

    /// <summary>Gesammelte Änderungen.</summary>
    public IReadOnlyList<AuditChange> Items => _items;

    /// <summary>Etwas hat sich geändert.</summary>
    public bool Any => _items.Count > 0;

    /// <summary>Vergleicht zwei Werte (über ihre JSON-Form) und merkt sich den Unterschied.</summary>
    public AuditChanges Add<T>(string field, T old, T current)
    {
        if (WindfangJson.Write(old) != WindfangJson.Write(current)) _items.Add(new AuditChange(field, old, current));
        return this;
    }

    /// <summary>Vermerkt ein geändertes Geheimnis ohne Werte.</summary>
    public AuditChanges Secret(string field, bool changed = true)
    {
        if (changed) _items.Add(new AuditChange(field, null, null) { Secret = true });
        return this;
    }
}

/// <summary>Fehler des Moduls <c>audit</c> (1060–1069).</summary>
public static class AuditErrors
{
    /// <summary>Es läuft schon eine Prüfung.</summary>
    public static readonly ErrorCode VerifyRunning = new(409, "WFG-1060", "audit.verifyRunning");
}
