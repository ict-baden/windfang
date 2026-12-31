// SPDX-License-Identifier: MIT
namespace Windfang.Core.Demo;

/// <summary>
/// Texte der Beispieldaten in der Sprache der Demo, aus den Sprachdateien <c>demo.&lt;sprache&gt;.json</c>. Auch Namen stehen dort; Programmteile unterscheiden
/// Dinge deshalb nie am Namen, sondern an festen Schlüsseln.
/// </summary>
public sealed class DemoTexts(ITexts texts, string language)
{
    /// <summary>Sprache der Demo, eine aus <see cref="ProductInfo.Languages"/>.</summary>
    public string Language { get; } = language;

    /// <summary>Text zum Schlüssel <c>demo.&lt;key&gt;</c>.</summary>
    public string this[string key] => Get(key);

    /// <summary>Text mit eingesetzten Werten.</summary>
    public string Get(string key, params (string Name, string Value)[] args)
    {
        var full = "demo." + key;
        return texts.Has(full) ? texts.Get(Language, full, args.ToDictionary(a => a.Name, a => (object?)a.Value)) : throw new InvalidOperationException($"Der Text „{full}“ der Beispieldaten fehlt.");
    }
}
