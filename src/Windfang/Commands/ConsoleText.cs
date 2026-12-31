// SPDX-License-Identifier: MIT
using System.Globalization;
using Windfang.Core;
using Windfang.Core.Operations;

namespace Windfang.Commands;

/// <summary>Kleinigkeiten für Ausgaben der Befehle.</summary>
internal static class ConsoleText
{
    /// <summary>Text von außen: Steuerzeichen könnten in einer Konsole etwas auslösen, unsichtbare etwas vortäuschen.</summary>
    public static string Clean(string text, int max = 200)
    {
        var clean = new string([.. text.Select(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ? '\ufffd' : c)]);
        return clean.Length <= max ? clean : clean[..max] + "…";
    }

    /// <summary>Größe zum Lesen.</summary>
    public static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Ceiling(bytes / 1024.0):0} KB" : bytes < 1L << 30 ? $"{bytes / 1024.0 / 1024.0:0.0} MB" : $"{bytes / 1024.0 / 1024.0 / 1024.0:0.0} GB";

    /// <summary>Zahl und Größe von Dateien.</summary>
    public static string Amount(int count, long bytes) => $"{(count == 1 ? "1 Datei" : $"{count} Dateien")} ({Size(bytes)})";
}

/// <summary>Ergebnis von <c>verify</c> in Worten.</summary>
internal static class PackageSummary
{
    /// <summary>Warum ein Paket nicht in Ordnung ist.</summary>
    public static string Explain(ITexts texts, ApiException problem)
    {
        var error = problem.ToInfo();
        return $"Das Paket ist NICHT in Ordnung: {ConsoleText.Clean(TextArgs.Get(texts, "de", error.Key, error.Args), 1000)} ({error.Code}) Bitte nichts daraus verwenden.";
    }

    /// <summary>Schreibt es auf die Konsole.</summary>
    /// <param name="package">Geprüftes Paket.</param>
    /// <param name="texts">Texte der Oberfläche; die Konsole spricht Deutsch.</param>
    /// <param name="expected">Der Fingerabdruck war vorgegeben und stimmt.</param>
    /// <param name="output">Ausgabe.</param>
    public static void Write(CheckedPackage package, ITexts texts, bool expected, TextWriter output)
    {
        output.WriteLine($"""
            In Ordnung: Das Paket ist vollständig und seit dem Signieren unverändert.

            Sendung:        {ConsoleText.Clean(package.Number)}, {ConsoleText.Clean(package.Subject)}
            Zweck:          {ConsoleText.Clean(package.Purpose)}
            Strecke:        {ConsoleText.Clean(package.Route)}
            Abgegeben von:  {ConsoleText.Clean(package.Sender)}
            Durchgang:      {texts.Get("de", Core.Approval.ReleaseForms.TextOf(package.Release))}
            """);
        foreach (var decision in package.Decisions) output.WriteLine($"Entscheidung:   {ConsoleText.Clean(decision, 500)}");
        output.WriteLine($"""
            Signiert:       {package.CreatedAt.ToLocalTime():yyyy-MM-dd HH:mm} von {ConsoleText.Clean(package.Server)}
            Fingerabdruck:  {package.Fingerprint}{(expected ? " (wie erwartet)" : "")}

            {ConsoleText.Amount(package.Files.Count, package.Files.Sum(f => f.Size))}:
            """);
        foreach (var file in package.Files) output.WriteLine($"  {file.Sha256}  {ConsoleText.Clean(file.Name, 255)}{(file.Checked ? "" : "  (ließ sich nicht vollständig prüfen)")}");
        output.WriteLine();
        if (!expected) output.WriteLine("Wem der Fingerabdruck gehört, kann nur ein Vergleich zeigen: Er steht auf jedem Begleitzettel des absendenden Servers. Einmal verglichen, prüft --fingerprint ihn künftig mit.");
        output.WriteLine("Das sagt, woher die Dateien kommen und dass niemand sie verändert hat. Ob sie harmlos sind, beweist es nicht.");
    }
}
