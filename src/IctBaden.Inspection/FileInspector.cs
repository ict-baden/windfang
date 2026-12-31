// SPDX-License-Identifier: MIT
using System.Globalization;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;

namespace IctBaden.Inspection;

/// <summary>
/// Prüft im eigenen Prozess. Für Dateien von außen gehört diese Klasse in den Hilfsprozess (<see cref="Worker.InspectWorker"/>); der Server benutzt
/// <see cref="Worker.IsolatedInspector"/>.
/// </summary>
/// <param name="tempFolder">Ordner für große entpackte Dateien, immer verschlüsselt; <c>null</c>: der des Systems.</param>
/// <param name="space">Genehmigt den Platz dort, je Prüfung; <c>null</c>: Es muss nur ein Gigabyte frei bleiben.</param>
public sealed class FileInspector(string? tempFolder = null, Func<ITempSpace>? space = null) : IFileInspector
{
    /// <summary>Stand der Regeln. Ändert sich, wenn dieselbe Datei ein anderes Urteil bekommen kann.</summary>
    public const string RulesVersion = "1.0";

    /// <inheritdoc/>
    public Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(policy);
        var names = new FindingList();
        NameRules.Check(fileName, "", names);
        // Eigener Thread: Die Zerleger rechnen lange und warten blockierend auf die Quelle
        return Task.Factory.StartNew(() => Inspect(fileName, content, policy, unpacked, names, ct), ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>Nur Schritt 1; der braucht keinen Hilfsprozess.</summary>
    internal static IReadOnlyList<Finding> InspectName(string fileName)
    {
        var findings = new FindingList();
        NameRules.Check(fileName, "", findings);
        return findings.Build();
    }

    /// <summary>Schritte 2 bis 5, ohne den Namen selbst noch einmal zu beurteilen.</summary>
    internal InspectionReport InspectContent(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct) => Inspect(fileName, content, policy, unpacked, new FindingList(), ct);

    private InspectionReport Inspect(string fileName, IInspectionSource source, InspectionPolicy policy, IUnpackedReceiver? unpacked, FindingList names, CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var allowance = new Allowance(limited, policy.Timeout);
        var folder = tempFolder ?? Path.GetTempPath();
        using var room = space?.Invoke() ?? new FolderSpace(folder);
        using var bundle = new UnpackedBundle(unpacked, policy.MaxEntryBytes, allowance, limited.Token);
        var examination = new Examination(policy, new HeldMemory(folder, room, limited.Token), bundle, source.Length, limited.Token);
        foreach (var finding in names.Build()) examination.Findings.Add(finding);
        string? type = null;
        var complete = false;
        try
        {
            using var content = new SourceContent(source, limited.Token);
            var finished = true;
            try
            {
                type = examination.Examine(fileName, content, "", Surroundings.Outside);
            }
            catch (LimitReachedException ex)
            {
                examination.Findings.Add(ex.Id, Verdict.Blocked, "", ("limit", ex.Limit));
                finished = false;
            }
            bundle.Flush();
            complete = finished;
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is not OutOfMemoryException)
        {
            throw new OperationCanceledException(ct);
        }
        catch (Exception) when (limited.IsCancellationRequested)
        {
            examination.Findings.Add(FindingIds.InspectionTimeout, Verdict.Unchecked, "", ("limit", Minutes(policy.Timeout)));
        }
        catch (Exception ex)
        {
            // Jeder Fehler eines Zerlegers heißt: nicht geprüft
            var id = ex switch { OutOfMemoryException => FindingIds.InspectionMemory, SourceFailedException => FindingIds.InspectionReadFailed, SpaceRefusedException { ForGood: true } => FindingIds.InspectionTooLarge, SpaceRefusedException => FindingIds.InspectionSpace, _ => FindingIds.InspectionFailed };
            examination.Findings.Add(id, Verdict.Unchecked, "");
        }
        return Report(type, examination.Findings.Build(), complete);
    }

    /// <summary>Das schlechteste Urteil gewinnt; Unvollständiges ist nie erlaubt.</summary>
    internal static InspectionReport Report(string? type, IReadOnlyList<Finding> findings, bool complete)
    {
        var worst = complete ? Verdict.Allowed : Verdict.Unchecked;
        foreach (var finding in findings) if (finding.Verdict > worst) worst = finding.Verdict;
        return new InspectionReport(worst, type, findings, complete, RulesVersion);
    }

    /// <summary>Grenze in Minuten, für den Klartext.</summary>
    internal static string Minutes(TimeSpan time) => Math.Max(0.1, Math.Round(time.TotalMinutes, 1)).ToString(CultureInfo.InvariantCulture);
}
