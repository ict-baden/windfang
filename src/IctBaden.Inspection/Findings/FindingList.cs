// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;

namespace IctBaden.Inspection;

/// <summary>Sammelt Befunde. Gleichartige sind begrenzt, das Urteil zählt trotzdem alle.</summary>
internal sealed class FindingList
{
    /// <summary>So viele Befunde derselben Kennung werden einzeln genannt.</summary>
    public const int PerId = 20;

    private const int LongestValue = 200;
    private const int LongestPath = 500;

    private readonly List<Finding> _items = [];
    private readonly Dictionary<string, (int Count, Verdict Worst)> _counts = new(StringComparer.Ordinal);

    /// <summary>So viele Befunde halten die Datei an oder sperren sie.</summary>
    public int Doubts { get; private set; }

    public void Add(string id, Verdict verdict, string path, params ReadOnlySpan<(string Name, object? Value)> values)
    {
        if (verdict >= Verdict.Unchecked) Doubts++;
        var (count, worst) = _counts.GetValueOrDefault(id);
        _counts[id] = (count + 1, verdict > worst ? verdict : worst);
        if (count >= PerId) return;
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in values) texts[name] = Printable(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "", LongestValue);
        _items.Add(new Finding(id, verdict, Printable(path, LongestPath), texts));
    }

    public void Add(Finding finding) => _items.Add(finding);

    /// <summary>Alle Befunde, die schlimmsten zuerst, sonst in der Reihenfolge des Fundes.</summary>
    public IReadOnlyList<Finding> Build()
    {
        var all = new List<Finding>(_items);
        foreach (var (id, (count, worst)) in _counts)
        {
            if (count <= PerId) continue;
            all.Add(new Finding(FindingIds.InspectionMore, worst, "", new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["kind"] = id, ["count"] = (count - PerId).ToString(CultureInfo.InvariantCulture),
            }));
        }
        return [.. all.OrderByDescending(f => f.Verdict)];
    }

    /// <summary>Text von außen zum Anzeigen: Was unsichtbar ist oder die Anzeige verändert, steht als <c>\u202E</c> da; Überlanges wird gekürzt.</summary>
    internal static string Printable(string text, int longest)
    {
        var result = new StringBuilder(Math.Min(text.Length, longest));
        for (var i = 0; i < text.Length; i++)
        {
            if (result.Length >= longest) return result.Append('…').ToString();
            var category = CharUnicodeInfo.GetUnicodeCategory(text, i);
            var pair = char.IsHighSurrogate(text[i]) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]);
            if (category is UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.Surrogate or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned or UnicodeCategory.PrivateUse)
            {
                result.Append(CultureInfo.InvariantCulture, $"\\u{(int)text[i]:X4}");
                if (pair) result.Append(CultureInfo.InvariantCulture, $"\\u{(int)text[++i]:X4}");
                continue;
            }
            result.Append(text[i]);
            if (pair) result.Append(text[++i]);
        }
        return result.ToString();
    }
}
