// SPDX-License-Identifier: MIT
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Falscher Aufruf; die Meldung erscheint zusammen mit dem Verweis auf <c>--help</c>.</summary>
internal sealed class UsageException(string message) : Exception(message);

/// <summary>Zerlegte Befehlszeile: Befehlswörter, <c>--name wert</c>, <c>--name=wert</c> und Schalter.</summary>
internal sealed class Arguments
{
    private readonly IReadOnlyDictionary<string, string> _valued;
    private readonly Dictionary<string, List<string>> _values = new(StringComparer.Ordinal);
    private readonly HashSet<string> _switches = new(StringComparer.Ordinal);
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);

    private Arguments(IReadOnlyDictionary<string, string> valued) => _valued = valued;

    /// <summary>Wörter ohne <c>--</c>, z. B. <c>admin reset-password anna</c>.</summary>
    public List<string> Words { get; } = [];

    /// <summary>Angaben, die Werte aus der Konfigurationsdatei überschreiben.</summary>
    public Dictionary<string, string> Overrides
    {
        get
        {
            var overrides = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, key) in _valued.Where(v => v.Value.Length > 0))
            {
                if (Value(name) is { } value) overrides[key] = value;
            }
            return overrides;
        }
    }

    /// <summary>Zerlegt eine Befehlszeile.</summary>
    /// <param name="args">Angaben des Aufrufs.</param>
    /// <param name="switches">Optionen ohne Wert.</param>
    /// <param name="valued">Optionen mit Wert und ihre Entsprechung in der Konfigurationsdatei (leer = nur für den Befehl).</param>
    public static Arguments Parse(IReadOnlyList<string> args, IReadOnlyCollection<string> switches, IReadOnlyDictionary<string, string> valued)
    {
        var result = new Arguments(valued);
        for (var i = 0; i < args.Count; i++)
        {
            var text = args[i];
            if (text is "-h" or "-?" or "/?") text = "--help";
            if (!text.StartsWith("--", StringComparison.Ordinal))
            {
                result.Words.Add(text);
                continue;
            }
            var split = text.IndexOf('=');
            var name = split < 0 ? text[2..] : text[2..split];
            if (switches.Contains(name))
            {
                if (split >= 0) throw new UsageException($"--{name} nimmt keinen Wert an.");
                result._switches.Add(name);
                continue;
            }
            if (!valued.ContainsKey(name)) throw new UsageException($"Die Option --{name} gibt es nicht.");
            var value = split >= 0 ? text[(split + 1)..] : ++i < args.Count ? args[i] : "";
            if (value.Length == 0 || (split < 0 && value.StartsWith("--", StringComparison.Ordinal))) throw new UsageException($"Zu --{name} fehlt der Wert.");
            if (!result._values.TryGetValue(name, out var list)) result._values[name] = list = [];
            list.Add(value);
        }
        return result;
    }

    public bool Has(string name)
    {
        _used.Add(name);
        return _switches.Contains(name);
    }

    public string? Value(string name)
    {
        var values = Values(name);
        return values.Count > 1 ? throw new UsageException($"--{name} darf nur einmal vorkommen.") : values.FirstOrDefault();
    }

    public IReadOnlyList<string> Values(string name)
    {
        _used.Add(name);
        return _values.TryGetValue(name, out var values) ? values : [];
    }

    /// <summary>Meldet Optionen, die der Befehl nicht kennt.</summary>
    public void CheckAllUsed()
    {
        if (_values.Keys.Concat(_switches).FirstOrDefault(n => !_used.Contains(n)) is { } unused) throw new UsageException($"--{unused} passt nicht zu diesem Befehl.");
    }

    public int? Number(string name, int min, int max)
    {
        if (Value(name) is not { } text) return null;
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var number) && number >= min && number <= max
            ? number
            : throw new ConfigurationException($"--{name}: „{text}“ ist keine Zahl von {min} bis {max}.");
    }
}
