// SPDX-License-Identifier: MIT
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>
/// Einstellungen in der Datenbank, je Bereich ein Objekt mit Vorgaben. Ein Modul meldet seine Bereiche mit
/// <c>services.AddSettings(new SettingsSection&lt;T&gt;(…))</c> an; Seite, Prüfung, Verlauf und Schutz der Geheimnisse entstehen daraus von selbst.
/// </summary>
public interface ISettings
{
    /// <summary>Einstellungen des Bereichs <paramref name="key"/>; ohne gespeicherte Werte die Vorgaben. Zwischengespeichert.</summary>
    Task<T> GetAsync<T>(string key) where T : class, new();

    /// <summary>Einstellungen des Bereichs, der <typeparamref name="T"/> benutzt.</summary>
    Task<T> GetAsync<T>(CancellationToken ct = default) where T : class, new();

    /// <summary>Einstellungen aus einer laufenden Sitzung (innerhalb einer Transaktion).</summary>
    Task<T> GetAsync<T>(DbSession session) where T : class, new();

    /// <summary>Ändert Einstellungen aus dem Programm heraus, mit Prüfung und Eintrag im Systemverlauf.</summary>
    Task UpdateAsync<T>(DbTx tx, Actor actor, Func<T, T> change) where T : class, new();
}

/// <summary>Kurze Meldungen an angemeldete Oberflächen und an andere Knoten.</summary>
public interface IEventHub
{
    /// <summary>
    /// Meldet sofort. Themen mit <c>services.AddEventTopic(name, recht)</c> anmelden. Daten sind Hinweise („Rechner x hat sich gemeldet“), keine
    /// vollständigen Objekte; der Empfänger lädt nach. <paramref name="scope"/> schränkt ein, wer die Meldung sieht.
    /// </summary>
    void Publish(string topic, object data, EventScope? scope = null);

    /// <summary>Meldet nach dem Commit der Transaktion; bei Abbruch nie.</summary>
    void PublishAfter(DbTx tx, string topic, object data, EventScope? scope = null);

    /// <summary>
    /// Ruft <paramref name="handler"/> bei jeder Meldung eines Themas auf, auch von anderen Knoten. Schnell zurückkehren; für Arbeit nur ein
    /// Signal setzen. Meldungen können verloren gehen: immer zusätzlich im Takt nachsehen.
    /// </summary>
    IDisposable Listen(string topic, Action<EventMessage> handler);
}

/// <summary>Wer eine Meldung sehen darf; alle gesetzten Bedingungen müssen zutreffen.</summary>
public sealed record EventScope
{
    /// <summary>Nur mit diesem allgemeinen Recht.</summary>
    public string? Permission { get; init; }

    /// <summary>Nur dieser Benutzer oder API-Zugang.</summary>
    public string? PrincipalId { get; init; }

    /// <summary>Nur wer auf seiner Seite irgendein Recht an dieser Strecke hat.</summary>
    public string? RouteId { get; init; }

    /// <summary>Die Meldung ist für diesen Empfänger sichtbar.</summary>
    public bool Allows(IAccess access) =>
        (Permission is null || access.Has(Permission))
        && (PrincipalId is null || access.Actor.Id == PrincipalId)
        && (RouteId is null || Enum.GetValues<RouteRight>().Any(right => access.HasOnRoute(RouteId, right)));
}

/// <summary>Meldung.</summary>
/// <param name="Topic">Thema.</param>
/// <param name="Data">Daten als JSON; <c>{"refresh":true}</c>, wenn Meldungen verloren gingen und neu geladen werden muss.</param>
/// <param name="Scope">Sichtbarkeit.</param>
public sealed record EventMessage(string Topic, System.Text.Json.JsonElement Data, EventScope? Scope);

/// <summary>Thema für <c>/api/v1/events</c>.</summary>
/// <param name="Name">Name.</param>
/// <param name="Permission">Nötiges Recht; <c>null</c> = jeder Angemeldete (Einschränkung je Meldung über <see cref="EventScope"/>).</param>
public sealed record EventTopic(string Name, string? Permission);

/// <summary>
/// Art eines Betriebsereignisses, die ein Modul meldet; damit steht sie schon vor dem ersten Mal für Alarmregeln zur Auswahl. Anmelden mit
/// <c>services.AddEventTypes(…)</c>. Texte: <c>event.&lt;Art&gt;</c> (Satz mit Werten) und <c>events.type.&lt;Art&gt;</c> (Name in Listen).
/// </summary>
/// <param name="Name">Name, z. B. <c>shipment.changed</c>.</param>
public sealed record EventType(string Name);

/// <summary>
/// Wiederkehrende Aufgabe; läuft zu jeder Zeit auf höchstens einem Knoten. Anmelden mit <c>services.AddScheduledTask&lt;T&gt;()</c>.
/// Textschlüssel der Bezeichnung: <c>tasks.&lt;Name&gt;</c>.
/// </summary>
public interface IScheduledTask
{
    /// <summary>Fester Name, z. B. <c>operations.events.cleanup</c>.</summary>
    string Name { get; }

    /// <summary>Abstand zwischen zwei Läufen.</summary>
    TimeSpan Interval { get; }

    /// <summary>Führt die Aufgabe aus. <paramref name="ct"/> endet beim Beenden des Servers und beim Verlust des Alleinrechts.</summary>
    Task RunAsync(CancellationToken ct);

    /// <summary>Zeitpunkt des nächsten Laufs nach einem Lauf, der bei <paramref name="lastStart"/> begann (für Aufgaben zu einer Uhrzeit).</summary>
    DateTimeOffset NextRun(DateTimeOffset lastStart) => lastStart + Interval;
}

/// <summary>Schweregrad eines Hinweises.</summary>
public enum NoticeSeverity
{
    /// <summary>Zur Kenntnis.</summary>
    Info,

    /// <summary>Sollte behoben werden.</summary>
    Warning,

    /// <summary>Betrieb gefährdet; nicht ausblendbar.</summary>
    Critical,
}

/// <summary>Dauerhafter Hinweis über allen Seiten.</summary>
/// <param name="Id">Feste Kennung; ausgeblendet wird je Benutzer und Kennung. Ändert sich der Anlass, die Kennung ändern (z. B. Datum anhängen).</param>
/// <param name="Severity">Schweregrad.</param>
/// <param name="Key">Textschlüssel; <c>null</c> nur bei freiem Text.</param>
public sealed record Notice(string Id, NoticeSeverity Severity, string? Key)
{
    /// <summary>Werte für den Text.</summary>
    public IReadOnlyDictionary<string, object?> Args { get; init; } = new Dictionary<string, object?>();

    /// <summary>Freier Text (Mitteilung des Verwalters).</summary>
    public string? Text { get; init; }

    /// <summary>Sprung in der Oberfläche, z. B. <c>#/verwaltung/aufgaben</c>.</summary>
    public string? Link { get; init; }

    /// <summary>Seit wann.</summary>
    public DateTimeOffset? Since { get; init; }

    /// <summary>Lässt sich ausblenden.</summary>
    public bool Dismissible => Severity != NoticeSeverity.Critical;
}

/// <summary>Für wen Hinweise gesammelt werden.</summary>
/// <param name="Access">Angemeldeter; Einzelheiten nur mit passendem Recht liefern.</param>
/// <param name="InsecureTransport">Diese Anfrage kam unverschlüsselt von einem anderen Rechner.</param>
public sealed record NoticeContext(IAccess Access, bool InsecureTransport);

/// <summary>
/// Liefert Hinweise eines Moduls. Wird bei jedem Laden der Hinweise gefragt, also nur billige Abfragen. Ändert sich etwas, das Thema
/// <c>notices</c> mit <c>{ refresh = true }</c> melden. Anmelden mit <c>services.AddNoticeSource&lt;T&gt;()</c>.
/// </summary>
public interface INoticeSource
{
    /// <summary>Aktuelle Hinweise für diesen Benutzer.</summary>
    Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct);
}

/// <summary>Messwerte für <c>/metrics</c>. Anmelden mit <c>services.AddMetricSource&lt;T&gt;()</c>.</summary>
public interface IMetricSource
{
    /// <summary>Schreibt die aktuellen Werte; Namen beginnen mit <c>windfang_</c>.</summary>
    Task CollectAsync(MetricWriter writer, CancellationToken ct);
}

/// <summary>Ein Schritt beim Start, nach den Migrationen und bevor Anfragen angenommen werden (mitgelieferte Daten anlegen, Zustände aufräumen).</summary>
public interface IStartupStep
{
    /// <summary>Läuft bei jedem Start; muss auf mehreren Knoten gleichzeitig und wiederholt laufen dürfen.</summary>
    Task RunAsync(CancellationToken ct);
}

/// <summary>
/// Räumt nach dem Zurückspielen einer Sicherung auf, was mit dem alten Stand nicht wieder aufleben darf: Läufe, die damals im
/// Gang waren, gelten als abgebrochen, wartende Mails gehen nicht von selbst hinaus. Jedes Modul mit solchen Zuständen setzt das
/// für seine Tabellen um und meldet es mit <c>services.AddRestoreCleanup&lt;T&gt;()</c> an. Gilt für SQLite und PostgreSQL.
/// </summary>
public interface IRestoreCleanup
{
    /// <summary>
    /// Läuft einmal, nach den Migrationen und bevor irgendein Dienst arbeitet, zusammen mit allen anderen Modulen in einer Transaktion:
    /// nur Datenbank, kein Netz.
    /// </summary>
    Task RunAsync(DbTx tx, CancellationToken ct);
}

/// <summary>Empfänger einer Mail: genau eine der Angaben.</summary>
public sealed record MailRecipient
{
    /// <summary>Benutzer.</summary>
    public string? UserId { get; init; }

    /// <summary>Gruppe: ihre Sammeladresse, sonst alle aktiven Mitglieder.</summary>
    public string? GroupId { get; init; }

    /// <summary>Alle aktiven Benutzer mit dieser Rolle.</summary>
    public string? RoleId { get; init; }

    /// <summary>Freie Adresse.</summary>
    public string? Address { get; init; }
}

/// <summary>Mail aus Textschlüsseln; jeder Empfänger bekommt sie in seiner Sprache.</summary>
public sealed record MailMessage
{
    /// <summary>Anlass, z. B. <c>alert</c>; steht im Mailverlauf.</summary>
    public required string Kind { get; init; }

    /// <summary>Empfänger; Doppelte werden zusammengefasst.</summary>
    public required IReadOnlyList<MailRecipient> To { get; init; }

    /// <summary>Textschlüssel des Betreffs. Leer, wenn <see cref="Subject"/> gesetzt ist.</summary>
    public string? SubjectKey { get; init; }

    /// <summary>Textschlüssel des Inhalts (reiner Text; der Versand baut daraus zusätzlich eine einfache HTML-Fassung und maskiert Werte).</summary>
    public string? BodyKey { get; init; }

    /// <summary>Werte für beide Texte.</summary>
    public IReadOnlyDictionary<string, object?> Args { get; init; } = new Dictionary<string, object?>();

    /// <summary>Fertiger Betreff statt eines Schlüssels (vom Verwalter gestaltete Alarme).</summary>
    public string? Subject { get; init; }

    /// <summary>Fertiger Inhalt statt eines Schlüssels.</summary>
    public string? Body { get; init; }

    /// <summary>Weg in der Oberfläche, z. B. <c>#/verwaltung/aufgaben</c>; wird mit der öffentlichen Adresse der Seite <see cref="LinkSide"/> zum Verweis.</summary>
    public string? Link { get; init; }

    /// <summary>Seite, zu der <see cref="Link"/> führt: Wer Sendungen bekommt oder freigibt, arbeitet nicht in der Verwaltung.</summary>
    public Side LinkSide { get; init; } = Side.Management;

    /// <summary>Gleicher Schlüssel innerhalb eines Tages wird nur einmal verschickt.</summary>
    public string? DeduplicationKey { get; init; }

    /// <summary>
    /// Gleich nach dem Commit zustellen und bei einem Fehler nicht wiederholen, z. B. weil der Inhalt schnell veraltet. Gesendet wird auch dann
    /// nie innerhalb der Transaktion; das Ergebnis steht im Mailverlauf.
    /// </summary>
    public bool Immediate { get; init; }

    /// <summary>Absendername statt des eingestellten, z. B. für einen Alarm.</summary>
    public string? SenderName { get; init; }
}

/// <summary>Mailversand über eine dauerhafte Warteschlange mit Wiederholung (Modul <c>operations</c>).</summary>
public interface IMailQueue
{
    /// <summary>Reiht eine Mail in derselben Transaktion ein wie ihr Anlass; liefert die Kennung. Ohne eingerichteten Mailserver wird sie als „nicht zugestellt“ vermerkt.</summary>
    Task<string> EnqueueAsync(DbTx tx, MailMessage message);

    /// <summary>Ein Mailserver ist eingerichtet.</summary>
    Task<bool> IsConfiguredAsync(CancellationToken ct = default);
}

/// <summary>Schweregrad eines Betriebsereignisses.</summary>
public enum EventSeverity
{
    /// <summary>Zur Kenntnis.</summary>
    Info,

    /// <summary>Auffällig, Betrieb läuft.</summary>
    Warning,

    /// <summary>Etwas ist gescheitert.</summary>
    Error,

    /// <summary>Betrieb steht oder ist gefährdet.</summary>
    Critical,
}

/// <summary>Worum es in einem Ereignis geht, mit dem Namen zum Zeitpunkt der Meldung.</summary>
/// <param name="Type">Art, z. B. <c>shipment</c>, <c>scanner</c>; Text: <c>audit.target.&lt;Art&gt;</c>.</param>
/// <param name="Id">Kennung.</param>
/// <param name="Name">Anzeigename.</param>
public sealed record EventSubject(string Type, string? Id, string Name);

/// <summary>Ein Ereignis oder Fehler des Betriebs. Anzeigenamen werden mitgeschrieben, damit der Verlauf auch nach dem Löschen lesbar bleibt.</summary>
/// <param name="Source">Modul, z. B. <c>inspection</c>.</param>
/// <param name="Type">Art, z. B. <c>task.failed</c>, <c>scanner.failed</c>. Text: <c>event.&lt;Art&gt;</c>.</param>
/// <param name="Severity">Schweregrad.</param>
public sealed record OperationalEvent(string Source, string Type, EventSeverity Severity)
{
    /// <summary>Fehler mit Code, Textschlüssel und Werten.</summary>
    public ErrorInfo? Error { get; init; }

    /// <summary>Werte für den Text der Art.</summary>
    public IReadOnlyDictionary<string, object?> Args { get; init; } = new Dictionary<string, object?>();

    /// <summary>Technische Einzelheiten für die Fehlersuche; nie Geheimnisse.</summary>
    public string? Detail { get; init; }

    /// <summary>Wer es ausgelöst hat.</summary>
    public PrincipalRef? Actor { get; init; }

    /// <summary>Worum es geht, z. B. ein Scanner oder eine Sendung.</summary>
    public EventSubject? Subject { get; init; }

    /// <summary>
    /// Fortdauernder Zustand: Ereignisse mit gleichem Schlüssel gehören zusammen (z. B. <c>scanner:clamav</c>), ein späteres mit
    /// <see cref="Resolved"/> beendet ihn. Alarme nutzen ihn für Wiederholsperre und Entwarnung.
    /// </summary>
    public string? ConditionKey { get; init; }

    /// <summary>Der Zustand <see cref="ConditionKey"/> ist beendet.</summary>
    public bool Resolved { get; init; }

    /// <summary>Zeitpunkt, falls er vor der Meldung liegt (nachgereichte Ereignisse).</summary>
    public DateTimeOffset? OccurredAt { get; init; }
}

/// <summary>
/// Ereignisse und Fehler des Betriebs. Jedes Modul meldet hier; <c>operations</c> speichert und zeigt sie und leitet Alarme daraus ab.
/// Der Systemverlauf (<see cref="Audit.IAuditLog"/>) ist etwas anderes: dort stehen Handlungen von Menschen.
/// </summary>
public interface IEventLog
{
    /// <summary>Meldet in der laufenden Transaktion; liefert die Kennung des Ereignisses.</summary>
    Task<string> AppendAsync(DbTx tx, OperationalEvent entry);

    /// <summary>Meldet in eigener Transaktion.</summary>
    Task<string> WriteAsync(OperationalEvent entry, CancellationToken ct = default);
}

/// <summary>
/// Reagiert auf gemeldete Ereignisse (Alarme). Wird in der Transaktion des Ereignisses aufgerufen: nur einreihen, nichts senden.
/// </summary>
public interface IEventSink
{
    /// <summary>Verarbeitet ein Ereignis.</summary>
    Task HandleAsync(DbTx tx, string eventId, OperationalEvent entry);
}

/// <summary>Fehler des Moduls <c>operations</c> (7000–7099 gehören dem Fundament).</summary>
public static class OperationsErrors
{
    /// <summary>Kritische Hinweise lassen sich nicht ausblenden.</summary>
    public static readonly ErrorCode NoticeNotDismissible = new(409, "WFG-7010", "operations.noticeNotDismissible");

    /// <summary>Die Aufgabe läuft schon.</summary>
    public static readonly ErrorCode TaskRunning = new(409, "WFG-7011", "operations.taskRunning");

    /// <summary>Der Server sichert nur SQLite selbst.</summary>
    public static readonly ErrorCode BackupUnsupported = new(409, "WFG-7012", "operations.backupUnsupported");

    /// <summary>Gespeichertes Geheimnis nicht lesbar: anderer Hauptschlüssel oder verändert.</summary>
    public static readonly ErrorCode SecretUnreadable = new(500, "WFG-7020", "operations.secretUnreadable");

    /// <summary>Zu viele offene Ereignisverbindungen.</summary>
    public static readonly ErrorCode TooManyStreams = new(429, "WFG-7021", "operations.tooManyStreams");

    /// <summary>Bei dieser Arbeit ist der Server schon mehrmals ausgefallen; er versucht sie nicht mehr.</summary>
    public static readonly ErrorCode WorkCrashed = new(422, "WFG-7022", "operations.workCrashed");
}
