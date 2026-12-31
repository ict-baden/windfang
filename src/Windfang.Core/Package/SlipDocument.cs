// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Operations;

namespace Windfang.Core.Package;

/// <summary>
/// Begleitzettel im Paket: eine einzelne HTML-Seite ohne Skript und ohne Verweise nach außen, zum Lesen und Drucken auf Rechnern ohne Windfang. Alles von außen (Namen, Betreff, Begründungen) steht
/// darin nur maskiert.
/// </summary>
internal sealed class SlipDocument
{
    private const string Style =
        """
        :root{color-scheme:light}body{font:15px/1.5 "Segoe UI",system-ui,sans-serif;color:#14181f;background:#fff;margin:0 auto;padding:32px 24px;max-width:820px}
        h1{font-size:24px;margin:0 0 2px}h2{font-size:16px;margin:28px 0 8px;border-bottom:1px solid #bfc6d1;padding-bottom:4px}p{margin:4px 0}.sub{color:#4a5260}
        dl{display:grid;grid-template-columns:max-content 1fr;gap:4px 18px;margin:16px 0}dt{color:#4a5260}dd{margin:0;overflow-wrap:anywhere;white-space:pre-line}
        .release{border:1px solid #bfc6d1;border-radius:6px;padding:10px 14px;margin:18px 0}
        ol,ul{margin:0;padding:0;list-style:none}li{padding:10px 0;border-top:1px solid #dfe3ea;break-inside:avoid}li:first-child{border-top:0}li ul{padding:4px 0 0 16px;list-style:disc}li li{border:0;padding:2px 0}
        code{font:12.5px/1.5 Consolas,ui-monospace,monospace;overflow-wrap:anywhere}.name{font-weight:600;overflow-wrap:anywhere}
        .sign{display:grid;grid-template-columns:1fr 1fr;gap:32px;margin-top:56px;break-inside:avoid}.sign div{border-top:1px solid #14181f;padding-top:6px;font-size:13px}
        .foot{margin-top:28px;color:#4a5260;font-size:13px}@media print{body{padding:0}}
        """;

    private static readonly HtmlEncoder Encoder = HtmlEncoder.Create(UnicodeRanges.All);
    private readonly StringBuilder _html = new();
    private readonly ITexts _texts;
    private readonly string _language;
    private readonly TimeZoneInfo _zone;

    private SlipDocument(ITexts texts, string language, TimeZoneInfo zone) => (_texts, _language, _zone) = (texts, language, zone);

    /// <summary>Der Zettel zu einem Verzeichnis; dessen Angabe zum Zettel selbst zählt nicht.</summary>
    public static string Write(PackageManifest manifest, ITexts texts, string language, TimeZoneInfo zone) => new SlipDocument(texts, language, zone).Build(manifest);

    private string Build(PackageManifest m)
    {
        var title = T("slip.heading", ("number", m.Shipment.Number));
        _html.Append(CultureInfo.InvariantCulture, $"<!doctype html>\n<html lang=\"{_language}\">\n<head>\n<meta charset=\"utf-8\">\n<meta http-equiv=\"Content-Security-Policy\" content=\"default-src 'none'; style-src 'unsafe-inline'\">\n");
        _html.Append("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n<title>").Append(E(title)).Append("</title>\n<style>\n").Append(Style).Append("\n</style>\n</head>\n<body>\n");
        Element("h1", title);
        Element("p", m.Shipment.Subject, "sub");
        _html.Append("<dl>\n");
        Row("slip.field.route", $"{m.Shipment.Route.Name} ({T("ui.side." + EnumText.Of(m.Shipment.Route.From))} → {T("ui.side." + EnumText.Of(m.Shipment.Route.To))})");
        Row("slip.field.sender", m.Shipment.Sender.Name);
        Row("slip.field.purpose", m.Shipment.Purpose);
        if (m.Shipment.SubmittedAt is { } submitted) Row("slip.field.submitted", Time(submitted));
        Row("slip.field.collected", T("slip.collected", ("person", m.CollectedBy.Name), ("time", Time(m.CreatedAt))));
        _html.Append("</dl>\n");
        Element("p", T(ReleaseForms.TextOf(m.Release)), "release");

        Element("h2", T("slip.files", ("count", m.Files.Count)));
        _html.Append("<ol>\n");
        foreach (var file in m.Files) File(file);
        _html.Append("</ol>\n");

        Element("h2", T("slip.decisions"));
        _html.Append("<ul>\n");
        foreach (var decision in m.Decisions) Decision(decision);
        _html.Append("</ul>\n");

        Element("h2", T("slip.package"));
        Element("p", T("slip.packageText", ("server", m.Server.Name)));
        _html.Append("<p><code>").Append(E(m.Server.Fingerprint)).Append("</code></p>\n<p><code>windfang verify ").Append(E(m.Shipment.Number)).Append(".windfang.zip</code></p>\n");
        _html.Append("<div class=\"sign\"><div>").Append(E(T("slip.sign.given"))).Append("</div><div>").Append(E(T("slip.sign.taken"))).Append("</div></div>\n");
        Element("p", T("slip.limits"), "foot");
        _html.Append("</body>\n</html>\n");
        return _html.ToString();
    }

    private void File(PackageFile file)
    {
        _html.Append("<li>\n");
        Element("div", file.Name, "name");
        Element("p", $"{FindingTexts.TypeName(_texts, _language, file.TypeId, file.Check?.Findings.Select(f => (f.Id, f.Path, f.Values)))}, {Bytes(file.Size)}. {T("slip.verdict." + (file.Verdict is { } verdict ? EnumText.Of(verdict) : "none"))}");
        _html.Append("<p><code>SHA-256 ").Append(E(file.Sha256)).Append("</code></p>\n");
        Element("p", T(file.VendorSha256 is null ? "slip.vendor.none" : string.Equals(file.VendorSha256, file.Sha256, StringComparison.OrdinalIgnoreCase) ? "slip.vendor.match" : "slip.vendor.mismatch"));
        if (file.Check is { } check && check.Findings.Count + check.Scans.Count > 0)
        {
            _html.Append("<ul>\n");
            foreach (var scan in check.Scans)
            {
                Element("li", scan.Outcome switch
                {
                    ScanOutcome.Clean => scan.SignaturesAt is { } at ? T("slip.scan.clean", ("scanner", scan.Scanner), ("time", Time(at))) : T("slip.scan.cleanUndated", ("scanner", scan.Scanner)),
                    ScanOutcome.Infected => T("slip.scan.infected", ("scanner", scan.Scanner), ("threat", scan.Threat ?? "?")),
                    _ => T("slip.scan.unchecked", ("scanner", scan.Scanner)),
                });
            }
            foreach (var finding in check.Findings) Element("li", (finding.Path.Length > 0 ? finding.Path + ": " : "") + FindingTexts.Text(_texts, _language, finding.Id, finding.Values));
            _html.Append("</ul>\n");
        }
        _html.Append("</li>\n");
    }

    private void Decision(PackageDecision decision)
    {
        var kind = decision is { Kind: DecisionKind.Approved, Person.Kind: ActorKind.System } ? "automatic" : EnumText.Of(decision.Kind);
        _html.Append("<li>\n");
        Element("p", T($"slip.decision.{kind}", ("person", decision.Person.Name), ("time", Time(decision.At))));
        if (decision.OnBehalfOf is { } other) Element("p", T("slip.onBehalfOf", ("person", other.Name)));
        if (decision.Own) Element("p", T("slip.own"));
        if (decision.Reason is { } reason) Element("p", T("slip.reason", ("reason", reason)));
        _html.Append("</li>\n");
    }

    private void Row(string label, string value) => _html.Append("<dt>").Append(E(T(label))).Append("</dt><dd>").Append(E(value)).Append("</dd>\n");

    private void Element(string tag, string text, string? style = null) => _html.Append('<').Append(tag).Append(style is null ? "" : $" class=\"{style}\"").Append('>').Append(E(text)).Append("</").Append(tag).Append(">\n");

    private string T(string key, params ReadOnlySpan<(string Name, object? Value)> args)
    {
        var values = new Dictionary<string, object?>();
        foreach (var (name, value) in args) values[name] = value;
        return _texts.Get(_language, key, values);
    }

    private string Time(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, _zone).ToString("g", CultureInfo.GetCultureInfo(_language));

    private string Bytes(long size)
    {
        var (value, unit) = ((double)size, 0);
        for (; value >= 1000 && unit < 4; unit++) value /= 1024;
        return value.ToString(unit == 0 ? "0" : "0.#", CultureInfo.GetCultureInfo(_language)) + " " + new[] { "B", "KB", "MB", "GB", "TB" }[unit];
    }

    private static string E(string text) => Encoder.Encode(text);
}

/// <summary>Klartext zu Befunden der Prüf-Engine auf dem Server: Begleitzettel im Paket, Nachweis als Tabelle.</summary>
internal static class FindingTexts
{
    private const string TypePrefix = "findings.type.";

    /// <summary>Satz zu einem Befund; eine Kennung ohne Text bleibt als sie selbst lesbar.</summary>
    public static string Text(ITexts texts, string language, string id, IReadOnlyDictionary<string, string> values)
    {
        var key = $"findings.{id}.text";
        return texts.Has(key) ? TextArgs.Get(texts, language, key, Args(values)) : id;
    }

    /// <summary>Name eines Dateityps. Einen eigenen Typ des Betreibers nennt der Befund beim Namen.</summary>
    public static string TypeName(ITexts texts, string language, string? typeId, IEnumerable<(string Id, string Path, IReadOnlyDictionary<string, string> Values)>? findings) =>
        typeId is null ? texts.Get(language, TypePrefix + "unknown") : texts.Has(TypePrefix + typeId) ? texts.Get(language, TypePrefix + typeId)
            : findings?.FirstOrDefault(f => f.Id == FindingIds.TypeCustom && f.Path.Length == 0).Values?.GetValueOrDefault("name") ?? texts.Get(language, "approval.file.ownType");

    /// <summary>Werte eines Befunds, wie sie die Texte brauchen.</summary>
    public static IReadOnlyDictionary<string, object?> Args(IReadOnlyDictionary<string, string> values) => values.ToDictionary(v => v.Key, v => Value(v.Key, v.Value));

    /// <summary>Ein Dateityp ist selbst ein Textschlüssel, Zahlen kommen als Text.</summary>
    private static object? Value(string name, string value) => value.StartsWith(TypePrefix, StringComparison.Ordinal) ? new LocalizedText(value)
        : name is "bytes" or "count" or "limit" && long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number) ? number : value;
}
