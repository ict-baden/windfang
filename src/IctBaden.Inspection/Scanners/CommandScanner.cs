// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace IctBaden.Inspection.Scanners;

/// <summary>Ein Programm auf dem Server. „Sauber“ nur bei einem ausdrücklich zugeordneten Rückgabewert und unveränderter Datei.</summary>
internal sealed class CommandScanner(ScannerSettings settings, CommandProfile profile, string workFolder, IProgramRunner programs, TimeProvider time) : ScannerEngine(settings)
{
    public const string FilePlaceholder = "{file}";

    private readonly Regex? _threat = profile.ThreatPattern is null ? null : ThreatPattern(profile.ThreatPattern);

    public override bool StartsProgram => true;

    public override bool ReportsSignatureAge => profile.SignaturePath is not null || profile.VersionArguments is not null;

    /// <summary>Ohne Rückverweise und damit ohne ausufernde Laufzeit bei bösartiger Ausgabe.</summary>
    public static Regex ThreatPattern(string pattern) => new(pattern, RegexOptions.NonBacktracking | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    protected override async Task<ScannerStatus> QueryAsync(CancellationToken ct)
    {
        if (!File.Exists(profile.Program)) throw new ScannerException(ScannerReasons.Unreachable);
        if (!Directory.Exists(workFolder)) throw new ScannerException(ScannerReasons.WorkFolder);
        WorkFile.Sweep(workFolder, time.GetUtcNow().UtcDateTime - Settings.Timeout - TimeSpan.FromHours(1));

        var status = new ScannerStatus(true, null, Path.GetFileNameWithoutExtension(profile.Program), null, null);
        if (profile.VersionArguments is { } arguments)
        {
            var result = await programs.RunAsync(profile.Program, arguments, workFolder, ct);
            if (result.ExitCode != 0) throw new ScannerException(ScannerReasons.Error);
            var line = result.Output.Split('\n')[0].Trim();
            var version = ClamdReply.Version(line);
            status = version.Ready ? version : status with { EngineVersion = ScannerText.Tidy(line, 100) ?? status.EngineVersion, SignatureStamp = ScannerText.Tidy(line) };
        }
        if (profile.SignaturePath is { } path)
        {
            var at = SignatureDate(path) ?? throw new ScannerException(ScannerReasons.SignaturesUnknown);
            status = status with { SignaturesAt = at, SignatureStamp = $"{status.SignatureStamp}@{at:yyyy-MM-ddTHH:mm:ssZ}" };
        }
        return status;
    }

    protected override async Task<ScanAnswer> ExamineAsync(IInspectionSource content, CancellationToken ct)
    {
        await using var file = await WorkFile.CreateAsync(workFolder, content, ct);
        var arguments = profile.Arguments.Select(a => a.Replace(FilePlaceholder, file.Path, StringComparison.Ordinal)).ToArray();
        var result = await programs.RunAsync(profile.Program, arguments, workFolder, ct);
        if (profile.InfectedExitCodes.Contains(result.ExitCode)) return ScanAnswer.Found(ThreatName(result.Output));
        var state = await file.StateAsync(ct);
        if (state == WorkFileState.Gone) return ScanAnswer.Found(null, ScannerReasons.FileRemoved);
        if (!profile.CleanExitCodes.Contains(result.ExitCode)) return ScanAnswer.Unchecked(ScannerReasons.Error);
        return state == WorkFileState.Unchanged ? ScanAnswer.Clean : ScanAnswer.Found(null, ScannerReasons.ContentChanged);
    }

    private string? ThreatName(string output)
    {
        if (_threat?.Match(output) is not { Success: true } match) return null;
        return (match.Groups.Count > 1 ? match.Groups[1] : match.Groups[0]).Value;
    }

    private static DateTimeOffset? SignatureDate(string path)
    {
        try
        {
            if (File.Exists(path)) return File.GetLastWriteTimeUtc(path);
            var newest = new DirectoryInfo(path).EnumerateFiles().Select(f => (DateTime?)f.LastWriteTimeUtc).Max();
            return newest is { } at ? new DateTimeOffset(at, TimeSpan.Zero) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
