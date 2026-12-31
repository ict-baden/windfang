// SPDX-License-Identifier: MIT
using System.Text.RegularExpressions;

namespace IctBaden.Inspection.Scanners;

/// <summary>Baut Scanner aus Einstellungen und prüft diese vorher.</summary>
public sealed partial class ScannerFactory : IScannerFactory
{
    private const long MinBytes = 1L << 20, MaxBytes = 64L << 30;

    private readonly ScannerEnvironment _environment;
    private readonly TimeProvider _time;
    private readonly IProgramRunner _programs;
    private readonly DefenderPlaces? _defender;

    /// <summary>Fabrik mit den Vorgaben des Betreibers.</summary>
    public ScannerFactory(ScannerEnvironment environment, TimeProvider? time = null)
        : this(environment, time ?? TimeProvider.System, new ProgramRunner(), OperatingSystem.IsWindows() ? DefenderPlaces.System() : null)
    {
    }

    internal ScannerFactory(ScannerEnvironment environment, TimeProvider time, IProgramRunner programs, DefenderPlaces? defender)
    {
        _environment = environment;
        _time = time;
        _programs = programs;
        _defender = defender;
    }

    /// <inheritdoc />
    public IReadOnlyList<ScannerProblem> Validate(ScannerSettings settings)
    {
        var problems = new List<ScannerProblem>();
        void Require(bool condition, string field, string id)
        {
            if (!condition) problems.Add(new(field, id));
        }

        Require(IdPattern().IsMatch(settings.Id), nameof(settings.Id), ScannerSettingProblems.Id);
        var largest = settings.Kind == ScannerKind.ClamAv ? ScannerSettings.DefaultMaxBytes : MaxBytes;
        Require(settings.MaxBytes >= MinBytes && settings.MaxBytes <= largest, nameof(settings.MaxBytes), ScannerSettingProblems.MaxBytes);
        Require(settings.Parallel is >= 1 and <= 64, nameof(settings.Parallel), ScannerSettingProblems.Parallel);
        Require(Between(settings.Timeout, TimeSpan.FromHours(24)), nameof(settings.Timeout), ScannerSettingProblems.Duration);
        Require(Between(settings.ConnectTimeout, TimeSpan.FromMinutes(5)), nameof(settings.ConnectTimeout), ScannerSettingProblems.Duration);
        Require(Between(settings.StallTimeout, TimeSpan.FromHours(1)), nameof(settings.StallTimeout), ScannerSettingProblems.Duration);
        Require(Between(settings.WarnAge, TimeSpan.FromDays(365)), nameof(settings.WarnAge), ScannerSettingProblems.Age);
        Require(settings.MaxAge >= settings.WarnAge && settings.MaxAge <= TimeSpan.FromDays(365), nameof(settings.MaxAge), ScannerSettingProblems.Age);

        switch (settings.Kind)
        {
            case ScannerKind.ClamAv:
                Require(ClamAvScanner.ParseAddress(settings.Address) is not null, nameof(settings.Address), ScannerSettingProblems.Address);
                break;
            case ScannerKind.Icap:
                Require(IcapScanner.ParseAddress(settings.Address) is not null, nameof(settings.Address), ScannerSettingProblems.Address);
                break;
            case ScannerKind.Command:
                RequireWorkFolder();
                if (_environment.Commands.TryGetValue(settings.Address, out var profile)) CheckProfile(profile, Require);
                else Require(false, nameof(settings.Address), ScannerSettingProblems.CommandUnknown);
                break;
            case ScannerKind.Defender:
                RequireWorkFolder();
                Require(_defender is not null, nameof(settings.Kind), ScannerSettingProblems.WindowsOnly);
                break;
            case ScannerKind.Demo:
                Require(_environment.Demo, nameof(settings.Kind), ScannerSettingProblems.DemoOnly);
                break;
            default:
                Require(false, nameof(settings.Kind), ScannerSettingProblems.Kind);
                break;
        }
        return problems;

        void RequireWorkFolder() => Require(_environment.WorkFolder is { } folder && Path.IsPathFullyQualified(folder), nameof(ScannerEnvironment.WorkFolder), ScannerSettingProblems.WorkFolder);
    }

    /// <inheritdoc />
    public ICheckedScanner Create(ScannerSettings settings)
    {
        var problems = Validate(settings);
        if (problems.Count > 0) throw new ArgumentException(string.Join(", ", problems.Select(p => $"{p.Field}: {p.Id}")), nameof(settings));
        ScannerEngine engine = settings.Kind switch
        {
            ScannerKind.ClamAv => new ClamAvScanner(settings, ClamAvScanner.ParseAddress(settings.Address)!),
            ScannerKind.Icap => new IcapScanner(settings, IcapScanner.ParseAddress(settings.Address)!),
            ScannerKind.Command => new CommandScanner(settings, _environment.Commands[settings.Address], _environment.WorkFolder!, _programs, _time),
            ScannerKind.Defender => new DefenderScanner(settings, _environment.WorkFolder!, _programs, _defender!, _time),
            _ => new DemoScanner(settings, _time),
        };
        return new CheckedScanner(engine, settings, _time);
    }

    private static void CheckProfile(CommandProfile profile, Action<bool, string, string> require)
    {
        var extension = Path.GetExtension(profile.Program);
        var script = extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase) || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase);
        require(Path.IsPathFullyQualified(profile.Program) && !script, nameof(profile.Program), ScannerSettingProblems.CommandProgram);
        require(profile.Arguments.Any(a => a.Contains(CommandScanner.FilePlaceholder, StringComparison.Ordinal)), nameof(profile.Arguments), ScannerSettingProblems.CommandFile);
        require(profile.CleanExitCodes.Count > 0 && !profile.CleanExitCodes.Intersect(profile.InfectedExitCodes).Any(), nameof(profile.CleanExitCodes), ScannerSettingProblems.CommandExitCodes);
        require(profile.InfectedExitCodes.Count > 0, nameof(profile.InfectedExitCodes), ScannerSettingProblems.CommandExitCodes);
        require(profile.SignaturePath is null || Path.IsPathFullyQualified(profile.SignaturePath), nameof(profile.SignaturePath), ScannerSettingProblems.CommandSignatures);
        if (profile.ThreatPattern is null) return;
        try
        {
            CommandScanner.ThreatPattern(profile.ThreatPattern);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException)
        {
            require(false, nameof(profile.ThreatPattern), ScannerSettingProblems.CommandPattern);
        }
    }

    private static bool Between(TimeSpan value, TimeSpan max) => value > TimeSpan.Zero && value <= max;

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,39}\z")]
    private static partial Regex IdPattern();
}
