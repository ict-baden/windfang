// SPDX-License-Identifier: MIT
using Windfang.Core.Demo;

namespace Windfang.Core.Inspection;

/// <summary>
/// Der Demo-Scanner, vor der Geschichte des Werks: Ohne ihn wird keine Strecke aktiv. Wer danach Sendungen anlegt, ruft nach dem Abschicken <see cref="InspectionQueue.DrainAsync"/>; dann ist
/// geprüft, bevor die Uhr weitergeht.
/// </summary>
public sealed class InspectionDemo : IDemoSeeder
{
    /// <summary>Genug für eigene Versuche; ZIP-Dateien über 64 MB prüft er nicht.</summary>
    private const int Megabytes = 100;

    /// <inheritdoc/>
    public int Order => 60;

    /// <inheritdoc/>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        await context.Get<ScannerService>().CreateAsync(context.System, new ScannerInput
        {
            Name = context.Get<ITexts>().Get(context.Texts.Language, "scanners.kind.demo"), Kind = ScannerKind.Demo, Settings = new ScannerConfig { MaxMegabytes = Megabytes },
        }, ct);
        context.Get<InspectionPlaces>().Create();
        await context.Get<ScannerPool>().RefreshAsync(ct);
    }
}
