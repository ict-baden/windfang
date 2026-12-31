// SPDX-License-Identifier: MIT
namespace IctBaden.Inspection.Scanners;

/// <summary>Stimmt die Dateiprüfung auf die Scanner ab.</summary>
public static class ScannerLimits
{
    /// <summary>
    /// Setzt <see cref="InspectionPolicy.MaxEntryBytes"/> auf die kleinste Höchstgröße der Pflicht-Scanner. Ein größerer Eintrag gilt damit in jeder Ebene als
    /// nicht prüfbar: ClamAV antwortet auf solche Einträge in ZIP-Dateien „OK“, ohne sie ganz gelesen zu haben. Vor jeder Prüfung mit
    /// <see cref="IFileInspector"/> anwenden.
    /// </summary>
    public static InspectionPolicy Apply(InspectionPolicy policy, IEnumerable<IScanner> required)
    {
        var smallest = required.Min(s => s.MaxBytes);
        return smallest is null || policy.MaxEntryBytes <= smallest ? policy : policy with { MaxEntryBytes = smallest };
    }
}
