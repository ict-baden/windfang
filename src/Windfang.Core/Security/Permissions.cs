// SPDX-License-Identifier: MIT
namespace Windfang.Core.Security;

/// <summary>Allgemeines Recht im Katalog.</summary>
/// <param name="Key">Schlüssel, z. B. <c>routes.manage</c>.</param>
/// <param name="Area">Bereich für die Darstellung.</param>
/// <param name="Requires">Rechte, die der Server beim Speichern dazunimmt.</param>
/// <param name="Elevated">Kommt weitreichender Kontrolle über den Server gleich.</param>
public sealed record Permission(string Key, string Area, IReadOnlyList<string> Requires, bool Elevated)
{
    /// <summary>Textschlüssel der Bezeichnung.</summary>
    public string LabelKey => $"security.permission.{Key}";

    /// <summary>Textschlüssel der Beschreibung.</summary>
    public string DescriptionKey => $"{LabelKey}.description";
}

/// <summary>
/// Alle allgemeinen Rechte. Sie gelten nur in der Verwaltung; was jemand mit Sendungen darf, regeln die Rechte an Strecken (<see cref="RouteRight"/>). Neue Rechte nur hier.
/// </summary>
public static class Permissions
{
#pragma warning disable CS1591 // Die Bedeutung steht einmal, in den Sprachdateien (security.permission.<schlüssel>.description).
    public const string RoutesView = "routes.view";
    public const string RoutesManage = "routes.manage";

    public const string ScannersView = "scanners.view";
    public const string ScannersManage = "scanners.manage";

    public const string ReportsView = "reports.view";

    public const string UsersView = "users.view";
    public const string UsersManage = "users.manage";
    public const string RolesManage = "roles.manage";
    public const string UsersPasswordPolicy = "users.passwordPolicy";
    public const string UsersAuthentication = "users.authentication";
    public const string UsersSessions = "users.sessions";

    public const string AuditView = "audit.view";
    public const string AuditExport = "audit.export";
    public const string OperationsSettings = "operations.settings";
    public const string OperationsMail = "operations.mail";
    public const string OperationsAlertsView = "operations.alertsView";
    public const string OperationsAlerts = "operations.alerts";
    public const string OperationsBackup = "operations.backup";
    public const string OperationsSystem = "operations.system";
    public const string OperationsTasks = "operations.tasks";
    public const string OperationsNotices = "operations.notices";
    public const string OperationsMetrics = "operations.metrics";

    public const string ApiClientsManage = "apiClients.manage";
#pragma warning restore CS1591

    /// <summary>Bereiche in der Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<string> Areas { get; } =
    [
        "routes", "scanners", "reports", "users", "administration", "api",
    ];

    /// <summary>Alle Rechte in der Reihenfolge der Darstellung.</summary>
    public static IReadOnlyList<Permission> All { get; } =
    [
        P(RoutesView, "routes"),
        E(RoutesManage, "routes", RoutesView),

        P(ScannersView, "scanners"),
        E(ScannersManage, "scanners", ScannersView),

        P(ReportsView, "reports"),

        P(UsersView, "users"),
        E(UsersManage, "users", UsersView),
        E(RolesManage, "users", UsersView),
        E(UsersPasswordPolicy, "users"),
        E(UsersAuthentication, "users"),
        E(UsersSessions, "users", UsersView),

        P(AuditView, "administration"),
        P(AuditExport, "administration", AuditView),
        E(OperationsSettings, "administration"),
        P(OperationsMail, "administration"),
        P(OperationsAlertsView, "administration"),
        P(OperationsAlerts, "administration", OperationsAlertsView),
        E(OperationsBackup, "administration"),
        P(OperationsSystem, "administration"),
        P(OperationsTasks, "administration"),
        P(OperationsNotices, "administration"),
        P(OperationsMetrics, "administration"),

        E(ApiClientsManage, "api"),
    ];

    private static readonly Dictionary<string, Permission> ByKey = All.ToDictionary(p => p.Key, StringComparer.Ordinal);

    /// <summary>Recht zum Schlüssel oder <c>null</c>.</summary>
    public static Permission? Find(string key) => ByKey.GetValueOrDefault(key);

    /// <summary>Ergänzt alle vorausgesetzten Rechte und sortiert nach Katalog; Unbekannte entfallen.</summary>
    public static IReadOnlyList<string> Complete(IEnumerable<string> keys)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var open = new Stack<string>(keys);
        while (open.TryPop(out var key))
        {
            if (!ByKey.TryGetValue(key, out var permission) || !result.Add(key)) continue;
            foreach (var required in permission.Requires) open.Push(required);
        }
        return [.. All.Select(p => p.Key).Where(result.Contains)];
    }

    private static Permission P(string key, string area, params string[] requires) => new(key, area, requires, false);

    private static Permission E(string key, string area, params string[] requires) => new(key, area, requires, true);
}
