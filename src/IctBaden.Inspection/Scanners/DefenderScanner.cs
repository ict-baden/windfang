// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IctBaden.Inspection.Scanners;

/// <summary>
/// Microsoft Defender über <c>MpCmdRun.exe</c>. Experimentell: nach der Dokumentation gebaut und nur gegen einen Nachbau geprüft.
/// Rückgabewert 0 heißt dort „nichts gefunden“ oder „gefunden und bereinigt“, 2 heißt „Fund“ oder „Fehler“; deshalb zählt 0 nur mit
/// aktivem Defender und unveränderter Datei, und 2 nur mit einem Namen in der Ausgabe als Fund.
/// </summary>
internal sealed partial class DefenderScanner(ScannerSettings settings, string workFolder, IProgramRunner programs, DefenderPlaces places, TimeProvider time) : ScannerEngine(settings)
{
    // Ausgabe als JSON mit festen Formaten, unabhängig von der Sprache des Systems. Ein fester Text, nichts wird eingesetzt.
    private const string StatusScript =
        "$ProgressPreference='SilentlyContinue'; $ErrorActionPreference='Stop'; $s=Get-CimInstance -Namespace root/Microsoft/Windows/Defender -ClassName MSFT_MpComputerStatus; "
        + "@{service=[bool]$s.AMServiceEnabled;antivirus=[bool]$s.AntivirusEnabled;engine=[string]$s.AMEngineVersion;product=[string]$s.AMProductVersion;"
        + "signatures=[string]$s.AntivirusSignatureVersion;"
        + "updated=$(if($s.AntivirusSignatureLastUpdated){$s.AntivirusSignatureLastUpdated.ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ')}else{''})} | ConvertTo-Json -Compress";

    /// <summary>Mehrere Aufrufe zugleich scheitern laut Berichten oft.</summary>
    public override bool StartsProgram => true;

    public override int Parallel => 1;

    public override IReadOnlyList<string> Warnings => [ScannerWarnings.Experimental];

    protected override async Task<ScannerStatus> QueryAsync(CancellationToken ct)
    {
        if (places.FindProgram() is null) throw new ScannerException(ScannerReasons.Unreachable);
        if (!Directory.Exists(workFolder)) throw new ScannerException(ScannerReasons.WorkFolder);
        WorkFile.Sweep(workFolder, time.GetUtcNow().UtcDateTime - Settings.Timeout - TimeSpan.FromHours(1));

        var result = await programs.RunAsync(places.PowerShell, ["-NoProfile", "-NonInteractive", "-Command", StatusScript], workFolder, ct);
        if (result.ExitCode != 0) throw new ScannerException(ScannerReasons.Inactive);
        try
        {
            // PowerShell schreibt in eine umgeleitete Fehlerausgabe gern noch Fortschritt als XML
            using var json = JsonDocument.Parse(result.Output.Split('\n').FirstOrDefault(l => l.StartsWith('{')) ?? "");
            var state = json.RootElement;
            string Text(string name) => state.GetProperty(name).GetString() ?? "";
            DateTimeOffset? updated = DateTimeOffset.TryParseExact(Text("updated"), "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : null;
            var active = state.GetProperty("service").GetBoolean() && state.GetProperty("antivirus").GetBoolean();
            return new(active, active ? null : ScannerReasons.Inactive, ScannerText.Tidy($"Microsoft Defender {Text("product")} ({Text("engine")})", 100), updated, ScannerText.Tidy(Text("signatures"), 60));
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new ScannerException(ScannerReasons.UnexpectedReply, e);
        }
    }

    protected override async Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        // Je Aufruf neu suchen: Updates bringen einen neuen Ordner
        var program = places.FindProgram() ?? throw new ScannerException(ScannerReasons.Unreachable);
        await using var file = await WorkFile.CreateAsync(workFolder, content, ct);
        var result = await programs.RunAsync(program, ["-Scan", "-ScanType", "3", "-File", file.Path, "-DisableRemediation"], workFolder, ct);
        if (result.ExitCode != 0 && ThreatName().Match(result.Output) is { Success: true } threat) return ScanAnswer.Found(threat.Value);
        return await file.StateAsync(ct) switch
        {
            WorkFileState.Gone => ScanAnswer.Found(null, ScannerReasons.FileRemoved),
            WorkFileState.Changed => ScanAnswer.Found(null, ScannerReasons.ContentChanged),
            _ => result.ExitCode == 0 ? ScanAnswer.Clean : ScanAnswer.Unchecked(ScannerReasons.Error),
        };
    }

    /// <summary>Namen wie <c>Trojan:Win32/Beispiel.A!ml</c>; sie sind anders als der Text darum herum in jeder Sprache gleich.</summary>
    [GeneratedRegex(@"\b[A-Z][A-Za-z]{2,30}:[A-Za-z0-9]{2,20}/[A-Za-z0-9_.!\-]{2,80}", RegexOptions.CultureInvariant)]
    private static partial Regex ThreatName();
}

/// <summary>Wo Windows die Programme ablegt; in Tests austauschbar.</summary>
internal sealed record DefenderPlaces(string PlatformFolder, string FallbackProgram, string PowerShell)
{
    public static DefenderPlaces System()
    {
        static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder);
        return new(
            Path.Combine(Folder(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows Defender", "Platform"),
            Path.Combine(Folder(Environment.SpecialFolder.ProgramFiles), "Windows Defender", "MpCmdRun.exe"),
            Path.Combine(Folder(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"));
    }

    /// <summary>Jüngste Fassung unter <c>Platform\&lt;Version&gt;</c> (z. B. <c>4.18.25010.11-0</c>), sonst die mit Windows gelieferte.</summary>
    public string? FindProgram()
    {
        try
        {
            if (Directory.Exists(PlatformFolder))
            {
                var newest = Directory.EnumerateDirectories(PlatformFolder)
                    .Select(d => (Version: Version.TryParse(Path.GetFileName(d).Replace('-', '.').Split('.') is { Length: >= 4 } p ? string.Join('.', p.Take(4)) : "", out var v) ? v : null, Program: Path.Combine(d, "MpCmdRun.exe")))
                    .Where(d => d.Version is not null && File.Exists(d.Program))
                    .OrderByDescending(d => d.Version).ThenByDescending(d => d.Program, StringComparer.Ordinal).FirstOrDefault();
                if (newest.Program is not null) return newest.Program;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // dann die mitgelieferte
        }
        return File.Exists(FallbackProgram) ? FallbackProgram : null;
    }
}
