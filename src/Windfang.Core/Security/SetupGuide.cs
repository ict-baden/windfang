// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;
using Windfang.Core.Operations;

namespace Windfang.Core.Security;

/// <summary>Stand eines Schritts der Einrichtung.</summary>
public enum SetupStepState
{
    /// <summary>Steht noch aus.</summary>
    Open,

    /// <summary>Erledigt.</summary>
    Done,

    /// <summary>Geht erst, wenn ein früherer Schritt erledigt ist.</summary>
    Waiting,
}

/// <summary>
/// Ein Schritt nach der ersten Anmeldung: Zugänge → Scanner → erste Strecke → Personen. Der Stand folgt aus den Daten; niemand hakt ihn ab. Anmelden mit
/// <c>services.AddSetupStep&lt;T&gt;()</c>. Texte: <c>setup.step.&lt;Id&gt;</c>, <c>setup.step.&lt;Id&gt;.text</c>.
/// </summary>
public interface ISetupStep
{
    /// <summary>Fester Name, z. B. <c>access</c>.</summary>
    string Id { get; }

    /// <summary>Reihenfolge: Zugänge 10, Scanner 20, Strecke 30, Personen 40.</summary>
    int Order { get; }

    /// <summary>Weg in der Oberfläche, z. B. <c>#/verwaltung/zugaenge</c>.</summary>
    string Link { get; }

    /// <summary>Stand; nur billige Abfragen.</summary>
    Task<SetupStepState> StateAsync(DbSession session);
}

/// <summary>Schritt für den Assistenten.</summary>
public sealed record SetupStepView(string Id, SetupStepState State, string Link);

/// <summary>Anmeldung von Schritten.</summary>
public static class SetupStepRegistration
{
    /// <summary>Meldet einen Schritt der Einrichtung an.</summary>
    public static IServiceCollection AddSetupStep<T>(this IServiceCollection services) where T : class, ISetupStep => services.AddSingleton<ISetupStep, T>();
}

/// <summary>Sammelt die Schritte aller Module.</summary>
internal sealed class SetupGuide(Db db, IEnumerable<ISetupStep> steps)
{
    public async Task<IReadOnlyList<SetupStepView>> GetAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsSettings);
        return await db.ReadAsync(async r =>
        {
            var result = new List<SetupStepView>();
            foreach (var step in steps.OrderBy(s => s.Order)) result.Add(new SetupStepView(step.Id, await step.StateAsync(r), step.Link));
            return (IReadOnlyList<SetupStepView>)result;
        }, ct);
    }
}

/// <summary>Büro- und Anlagenseite nehmen Verbindungen an, und ihre Adressen sind eingetragen: Ohne sie fehlt in jeder Mail der Verweis.</summary>
internal sealed class AccessStep(WindfangOptions options, ClientAuthority authority, ISettings settings) : ISetupStep
{
    public string Id => "access";

    public int Order => 10;

    public string Link => "#/verwaltung/zugaenge";

    public async Task<SetupStepState> StateAsync(DbSession session)
    {
        var general = await settings.GetAsync<GeneralSettings>(session);
        var named = new[] { Side.Office, Side.Plant }.All(s => options.UrlsOf(s).Count == 0 || general.UrlOf(s) is not null);
        return named && (!options.IssuesCertificate || authority.Current is not null) ? SetupStepState.Done : SetupStepState.Open;
    }
}

/// <summary>Auf beiden Seiten kann sich jemand anmelden, der dort etwas darf.</summary>
internal sealed class PeopleStep : ISetupStep
{
    public string Id => "people";

    public int Order => 40;

    public string Link => "#/benutzer";

    public async Task<SetupStepState> StateAsync(DbSession session)
    {
        foreach (var side in new[] { Side.Office, Side.Plant })
        {
            var found = await session.ScalarAsync<long>(
                $"""
                SELECT (SELECT COUNT(*) FROM security_users u WHERE u.status = 'active' AND u.source = 'local' AND {Sides.Contains("u.sides", side)})
                     + (SELECT COUNT(*) FROM security_providers p WHERE p.enabled = 1 AND {Sides.Contains("p.sides", side)})
                """);
            if (found == 0) return SetupStepState.Open;
        }
        return SetupStepState.Done;
    }
}
