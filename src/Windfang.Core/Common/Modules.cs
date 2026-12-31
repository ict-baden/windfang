// SPDX-License-Identifier: MIT
using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Data;

namespace Windfang.Core;

/// <summary>Ein Modul des Servers. Je Modul eine öffentliche Klasse mit leerem Konstruktor; sie wird per Reflexion gefunden.</summary>
public interface IModule
{
    /// <summary>Name in Kleinbuchstaben wie in <see cref="ModuleCatalog.Order"/>, z. B. <c>routes</c>.</summary>
    string Name { get; }

    /// <summary>Meldet die Dienste des Moduls an.</summary>
    void AddServices(IServiceCollection services, WindfangOptions options);
}

/// <summary>Gefundene Module, Migrationen und Fehlercodes der angegebenen Assemblys.</summary>
public sealed class ModuleCatalog
{
    /// <summary>Reihenfolge der Module (ARCHITEKTUR.md Abschnitt 2); danach laufen auch die Migrationen.</summary>
    public static IReadOnlyList<string> Order { get; } =
    [
        "data", "security", "audit", "operations", "routes", "vault", "shipments", "inspection", "approval", "package", "reports", "demo",
    ];

    /// <summary>Durchsucht die Assemblys.</summary>
    public ModuleCatalog(params Assembly[] assemblies)
    {
        Assemblies = [.. assemblies.Distinct()];
        var types = Assemblies.SelectMany(a => a.GetTypes()).Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }).ToList();
        Modules = [.. Create<IModule>(types).OrderBy(m => Rank(m.Name)).ThenBy(m => m.Name, StringComparer.Ordinal)];
        Migrations = [.. Create<IMigration>(types).OrderBy(m => Rank(m.Module)).ThenBy(m => m.Module, StringComparer.Ordinal).ThenBy(m => m.Number)];
        Check();
    }

    /// <summary>Durchsuchte Assemblys.</summary>
    public IReadOnlyList<Assembly> Assemblies { get; }

    /// <summary>Module in fester Reihenfolge.</summary>
    public IReadOnlyList<IModule> Modules { get; }

    /// <summary>Migrationen in der Reihenfolge ihrer Ausführung.</summary>
    public IReadOnlyList<IMigration> Migrations { get; }

    /// <summary>Alle Fehlercodes (öffentliche statische Felder vom Typ <see cref="ErrorCode"/>).</summary>
    public IReadOnlyList<ErrorCode> ErrorCodes() =>
    [
        .. Assemblies.SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.Static))
            .Where(f => f.FieldType == typeof(ErrorCode))
            .Select(f => (ErrorCode)f.GetValue(null)!)
            .OrderBy(e => e.Code, StringComparer.Ordinal),
    ];

    /// <summary>Erzeugt je eine Instanz aller Klassen, die <typeparamref name="T"/> umsetzen (für <see cref="IModule"/>, <see cref="IMigration"/> und die API-Module des Hosts).</summary>
    public IReadOnlyList<T> Create<T>() where T : class => Create<T>(Assemblies.SelectMany(a => a.GetTypes()).Where(t => t is { IsAbstract: false, IsGenericTypeDefinition: false }));

    private static List<T> Create<T>(IEnumerable<Type> types) where T : class =>
        [.. types.Where(t => typeof(T).IsAssignableFrom(t) && t.IsClass && t.GetConstructor(Type.EmptyTypes) is not null).Select(t => (T)Activator.CreateInstance(t)!)];

    private static int Rank(string module)
    {
        var index = Order.ToList().IndexOf(module);
        return index < 0 ? int.MaxValue : index;
    }

    private void Check()
    {
        var twice = Modules.GroupBy(m => m.Name).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new InvalidOperationException($"Modul „{twice.Key}“ gibt es mehrfach.");
        foreach (var group in Migrations.GroupBy(m => m.Module))
        {
            var numbers = group.Select(m => m.Number).ToList();
            if (!numbers.SequenceEqual(Enumerable.Range(1, numbers.Count)))
            {
                throw new InvalidOperationException($"Migrationen des Moduls „{group.Key}“ sind nicht lückenlos ab 1 nummeriert: {string.Join(", ", numbers)}.");
            }
        }
    }
}

/// <summary>Übersetzte Texte des Servers (Mails, Exporte) aus denselben Sprachdateien wie die Oberfläche.</summary>
public interface ITexts
{
    /// <summary>
    /// Text zu einem Schlüssel; Platzhalter in geschweiften Klammern (<c>{name}</c>) werden aus <paramref name="args"/> ersetzt.
    /// Fehlt der Text, gilt Englisch, sonst der Schlüssel selbst.
    /// </summary>
    string Get(string language, string key, IReadOnlyDictionary<string, object?>? args = null);

    /// <summary>Der Schlüssel ist in irgendeiner Sprachdatei vorhanden.</summary>
    bool Has(string key);
}
