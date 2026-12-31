// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Security;

namespace Windfang.Core.Demo;

/// <summary>
/// Legt Beispieldaten eines Moduls an, wenn der Server mit <c>--demo</c> und leerer Datenbank startet. Klassen mit leerem Konstruktor werden
/// gefunden. Daten nur über die Dienste des Moduls anlegen, dann stimmen Prüfung, Verlauf und Rechte.
/// </summary>
public interface IDemoSeeder
{
    /// <summary>Reihenfolge: Konten 0, Anmeldedienste 50, die Geschichte des Werks mit allen fachlichen Modulen 100, Betrieb 900.</summary>
    int Order { get; }

    /// <summary>Legt die Daten an; nie eine Verbindung nach außen aufbauen.</summary>
    Task SeedAsync(DemoContext context, CancellationToken ct);
}

/// <summary>
/// Uhr der Demo. Sie geht wie die Systemuhr, lässt sich aber beim Anlegen der Beispieldaten zurückstellen: So entstehen Sendungen, Freigaben und Verlauf der letzten drei Monate
/// über die echten Dienste, jede zu ihrer Zeit, und passen zueinander.
/// </summary>
/// <param name="real">Uhr der Gegenwart; Tests geben einen anderen Tag vor.</param>
public sealed class DemoTime(TimeProvider? real = null) : TimeProvider
{
    private readonly TimeProvider _real = real ?? System;
    private long _offsetTicks;

    /// <summary>Die Gegenwart, unabhängig von der gestellten Zeit.</summary>
    public DateTimeOffset Present => _real.GetUtcNow();

    /// <inheritdoc/>
    public override DateTimeOffset GetUtcNow() => Present.AddTicks(Interlocked.Read(ref _offsetTicks));

    /// <summary>Stellt die Uhr auf einen vergangenen Zeitpunkt.</summary>
    public void TravelTo(DateTimeOffset time) => Interlocked.Exchange(ref _offsetTicks, Math.Min(0, (time - Present).Ticks));

    /// <summary>Zurück in die Gegenwart.</summary>
    public void Return() => Interlocked.Exchange(ref _offsetTicks, 0);
}

/// <summary>Beispielkonten; das Kennwort ist für alle gleich und steht beim Start auf der Konsole.</summary>
public static class DemoAccounts
{
    /// <summary>Kennwort aller Beispielkonten. Die Demo hört nur auf dem eigenen Rechner.</summary>
    public const string Password = "windfang-demo-2026";

    /// <summary>Administrator.</summary>
    public const string Administrator = "admin";

    /// <summary>Gibt Sendungen ab.</summary>
    public const string Sender = "lena";

    /// <summary>Gibt Sendungen frei.</summary>
    public const string Approver = "frank";

    /// <summary>Entscheidet über Angehaltenes.</summary>
    public const string Inspector = "petra";

    /// <summary>Holt Freigegebenes ab.</summary>
    public const string Collector = "ahmet";

    /// <summary>Liest nur.</summary>
    public const string Viewer = "viktor";

    /// <summary>Alle mit ihrer Rolle und ihren Seiten, in der Reihenfolge der Ausgabe beim Start.</summary>
    public static IReadOnlyList<DemoAccount> All { get; } =
    [
        new(Administrator, "Anna Berger", BuiltInRoles.Administrator, [Side.Management]), new(Sender, "Lena Hoffmann", BuiltInRoles.Sender, [Side.Office, Side.Plant]),
        new(Approver, "Frank Seidel", BuiltInRoles.Approver, [Side.Office, Side.Plant]), new(Inspector, "Petra Lindner", BuiltInRoles.Inspector, [Side.Office, Side.Plant]),
        new(Collector, "Ahmet Yilmaz", BuiltInRoles.Collector, [Side.Office, Side.Plant]), new(Viewer, "Viktor Kaiser", BuiltInRoles.Viewer, [Side.Management]),
    ];
}

/// <summary>Beispielkonto.</summary>
/// <param name="UserName">Anmeldename.</param>
/// <param name="DisplayName">Anzeigename.</param>
/// <param name="Role">Mitgelieferte Rolle.</param>
/// <param name="Sides">Seiten.</param>
public sealed record DemoAccount(string UserName, string DisplayName, string Role, IReadOnlyList<Side> Sides);

/// <summary>Was ein <see cref="IDemoSeeder"/> braucht.</summary>
public sealed class DemoContext(IServiceProvider services)
{
    /// <summary>Dienste des Servers.</summary>
    public IServiceProvider Services { get; } = services;

    /// <summary>Ein Dienst des Servers.</summary>
    public T Get<T>() where T : notnull => Services.GetRequiredService<T>();

    /// <summary>Uhr des Servers.</summary>
    public DemoTime Time => (DemoTime)Get<TimeProvider>();

    /// <summary>So weit reicht die Geschichte zurück.</summary>
    public static readonly TimeSpan History = TimeSpan.FromDays(90);

    /// <summary>Der Server selbst mit allen Rechten.</summary>
    public IAccess System => Get<IAccessFactory>().System("Demo");

    /// <summary>Kennungen der Beispielkonten nach Anmeldename.</summary>
    public IDictionary<string, string> UserIds { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Texte in der Sprache der Demo.</summary>
    public DemoTexts Texts { get; } = new(services.GetRequiredService<ITexts>(), services.GetRequiredService<WindfangOptions>().DemoLanguage);

    /// <summary>Kennungen der Beispielgruppen nach festem Schlüssel: <c>it</c> und <c>maintenance</c>.</summary>
    public IDictionary<string, string> GroupIds { get; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Handelt als Beispielkonto auf einer Seite, damit der Verlauf glaubwürdige Namen trägt.</summary>
    public async Task<IAccess> AsAsync(string userName, Side side, CancellationToken ct = default) =>
        await Get<IAccessFactory>().ForUserAsync(UserIds[userName], side, ct) ?? throw new InvalidOperationException($"Beispielkonto „{userName}“ fehlt.");
}
