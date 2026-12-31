// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Windfang.Core.Operations;

/// <summary>Schreibt Messwerte im Textformat von Prometheus.</summary>
public sealed partial class MetricWriter
{
    private readonly Dictionary<string, (string Type, string Help, List<string> Lines)> _families = new(StringComparer.Ordinal);

    /// <summary>Zählerstand (steigt nur).</summary>
    public MetricWriter Counter(string name, string help, double value, params (string Name, string Value)[] labels) => Add(name, "counter", help, value, labels);

    /// <summary>Augenblickswert.</summary>
    public MetricWriter Gauge(string name, string help, double value, params (string Name, string Value)[] labels) => Add(name, "gauge", help, value, labels);

    /// <summary>Text der Antwort.</summary>
    public override string ToString()
    {
        var text = new StringBuilder();
        foreach (var (name, family) in _families.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            text.Append("# HELP ").Append(name).Append(' ').Append(family.Help.ReplaceLineEndings(" ")).Append('\n');
            text.Append("# TYPE ").Append(name).Append(' ').Append(family.Type).Append('\n');
            foreach (var line in family.Lines) text.Append(line).Append('\n');
        }
        return text.ToString();
    }

    private MetricWriter Add(string name, string type, string help, double value, (string Name, string Value)[] labels)
    {
        if (!NamePattern().IsMatch(name)) throw new ArgumentException($"Ungültiger Name für einen Messwert: {name}", nameof(name));
        if (!_families.TryGetValue(name, out var family)) _families[name] = family = (type, help, []);
        var labelText = labels.Length == 0 ? "" : "{" + string.Join(",", labels.Select(l => $"{l.Name}=\"{Escape(l.Value)}\"")) + "}";
        family.Lines.Add($"{name}{labelText} {value.ToString("G17", CultureInfo.InvariantCulture)}");
        return this;
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n");

    [GeneratedRegex("^windfang_[a-z0-9_]+$", RegexOptions.CultureInvariant)]
    private static partial Regex NamePattern();
}
