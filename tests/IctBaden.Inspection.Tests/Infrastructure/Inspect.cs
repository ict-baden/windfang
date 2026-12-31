// SPDX-License-Identifier: MIT
using System.Text;

namespace IctBaden.Inspection.Tests;

/// <summary>Quelle im Speicher; liefert absichtlich kurze Stücke, wenn verlangt.</summary>
internal sealed class MemorySource(byte[] data, int longestRead = int.MaxValue) : IInspectionSource
{
    public long Length => data.Length;

    public ValueTask<int> ReadAsync(long offset, Memory<byte> buffer, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var count = (int)Math.Min(Math.Min(buffer.Length, longestRead), Math.Max(0, data.Length - offset));
        data.AsMemory((int)offset, count).CopyTo(buffer);
        return ValueTask.FromResult(count);
    }
}

/// <summary>Kurzform für Tests; prüft bei jedem Bericht nebenbei, was immer gelten muss.</summary>
internal static class Inspect
{
    public static readonly InspectionPolicy Default = new();

    public static async Task<InspectionReport> File(string name, byte[] content, InspectionPolicy? policy = null)
    {
        var report = await new FileInspector().InspectAsync(name, new MemorySource(content, 10_000), policy ?? Default, CancellationToken.None);
        Check(report);
        return report;
    }

    public static Task<InspectionReport> File(string name, string content, InspectionPolicy? policy = null) => File(name, Encoding.UTF8.GetBytes(content), policy);

    /// <summary>Jeder Befund ist bekannt, hat genau die angekündigten Werte, und das Urteil ist das schlechteste.</summary>
    public static void Check(InspectionReport report)
    {
        foreach (var finding in report.Findings)
        {
            Assert.True(FindingIds.All.TryGetValue(finding.Id, out var values), finding.Id);
            Assert.Equal(values!.Order(), finding.Values.Keys.Order());
        }
        var worst = report.Findings.Select(f => f.Verdict).Append(report.Complete ? Verdict.Allowed : Verdict.Unchecked).Max();
        Assert.Equal(worst, report.Verdict);
    }

    public static void Has(this InspectionReport report, string id, Verdict verdict, string? path = null) =>
        Assert.True(report.Findings.Any(f => f.Id == id && f.Verdict == verdict && (path is null || f.Path == path)), $"{id} ({verdict}) fehlt: {Show(report)}");

    public static void Lacks(this InspectionReport report, string id) => Assert.True(report.Findings.All(f => f.Id != id), $"{id} zu viel: {Show(report)}");

    /// <summary>Gar nichts zu melden.</summary>
    public static void IsClean(this InspectionReport report, string type)
    {
        Assert.True(report.Findings.Count == 0 && report.Verdict == Verdict.Allowed, Show(report));
        Assert.Equal(type, report.TypeId);
    }

    public static string Show(InspectionReport report) => $"{report.Verdict} {report.TypeId} [" + string.Join("; ", report.Findings.Select(f => $"{f.Id}:{f.Verdict}@{f.Path} {string.Join(",", f.Values.Select(v => v.Key + "=" + v.Value))}")) + "]";
}
