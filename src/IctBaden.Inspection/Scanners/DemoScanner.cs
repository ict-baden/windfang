// SPDX-License-Identifier: MIT
using System.IO.Compression;

namespace IctBaden.Inspection.Scanners;

/// <summary>
/// Nachgestellter Scanner der Demo. Kennt nur die EICAR-Testdatei und die harmlose Marke <see cref="Marker"/>, auch in ZIP-Dateien bis 64 MB.
/// Heißt überall „Demo-Scanner“ und lässt sich nur mit <see cref="ScannerEnvironment.Demo"/> bauen.
/// </summary>
internal sealed class DemoScanner(ScannerSettings settings, TimeProvider time) : ScannerEngine(settings)
{
    /// <summary>Text, der in der Demo als Fund gilt.</summary>
    public static ReadOnlySpan<byte> Marker => "WINDFANG-DEMO-FUND"u8;

    private const int MaxDepth = 8, MaxEntries = 2000, MaxUnpacked = 64 << 20;

    public override IReadOnlyList<string> Warnings => [ScannerWarnings.Demo];

    protected override Task<ScannerStatus> QueryAsync(CancellationToken ct)
    {
        // Wie bei echten Signaturen: einmal täglich neu, um vier Uhr
        var now = time.GetUtcNow();
        var at = new DateTimeOffset(now.AddHours(-4).Date, TimeSpan.Zero).AddHours(4);
        return Task.FromResult(new ScannerStatus(true, null, "Demo-Scanner", at, $"demo-{at:yyyyMMdd}"));
    }

    protected override async Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        var eicar = ProbeFiles.Eicar();
        var reader = new SourceReader(content);
        var buffer = new byte[1 << 20];
        var kept = 0;
        while (await reader.ReadAsync(buffer.AsMemory(kept), ct) is > 0 and var read)
        {
            var window = buffer.AsMemory(0, kept + read);
            if (Match(window.Span, eicar) is { } threat) return ScanAnswer.Found(threat);
            // Ein Muster kann über die Grenze reichen
            kept = Math.Min(window.Length, eicar.Length - 1);
            window[^kept..].CopyTo(buffer);
        }

        if (content.Length < 4) return ScanAnswer.Clean;
        var start = new byte[4];
        await new SourceReader(content).ReadAsync(start, ct);
        if (!IsZip(start)) return ScanAnswer.Clean;
        if (content.Length > MaxUnpacked) return ScanAnswer.Unchecked(ScannerReasons.LimitExceeded);
        var bytes = new byte[content.Length];
        await new SourceReader(content).ReadAsync(bytes, ct);
        var budget = new Budget { Bytes = MaxUnpacked, Entries = MaxEntries };
        try
        {
            return Unpack(bytes, eicar, 1, budget, ct);
        }
        catch (InvalidDataException)
        {
            return ScanAnswer.Unchecked(ScannerReasons.FileDamaged);
        }
    }

    private static ScanAnswer Unpack(byte[] zip, byte[] eicar, int depth, Budget budget, CancellationToken ct)
    {
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();
            if (--budget.Entries < 0) return ScanAnswer.Unchecked(ScannerReasons.LimitExceeded);
            using var stream = entry.Open();
            using var unpacked = new MemoryStream();
            var buffer = new byte[SourceReader.BlockSize];
            while (stream.Read(buffer) is > 0 and var read)
            {
                if ((budget.Bytes -= read) < 0) return ScanAnswer.Unchecked(ScannerReasons.LimitExceeded);
                unpacked.Write(buffer, 0, read);
            }
            var content = unpacked.ToArray();
            if (Match(content, eicar) is { } threat) return ScanAnswer.Found(threat);
            if (!IsZip(content)) continue;
            if (depth == MaxDepth) return ScanAnswer.Unchecked(ScannerReasons.LimitExceeded);
            var inner = Unpack(content, eicar, depth + 1, budget, ct);
            if (inner.Outcome != ScanOutcome.Clean) return inner;
        }
        return ScanAnswer.Clean;
    }

    private static string? Match(ReadOnlySpan<byte> data, byte[] eicar) =>
        data.IndexOf(eicar) >= 0 ? "Demo.Eicar-Testdatei" : data.IndexOf(Marker) >= 0 ? "Demo.Beispielfund" : null;

    private static bool IsZip(ReadOnlySpan<byte> data) => data.StartsWith("PK\x03\x04"u8);

    private sealed class Budget
    {
        public long Bytes;
        public int Entries;
    }
}
