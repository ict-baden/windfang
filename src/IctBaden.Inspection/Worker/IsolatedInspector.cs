// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using IctBaden.Inspection.Content;

namespace IctBaden.Inspection.Worker;

/// <summary>Wie der Hilfsprozess gestartet wird.</summary>
public sealed record IsolatedInspectorOptions
{
    /// <summary>Programm. Es ruft <see cref="InspectWorker.RunAsync"/> mit seiner Standardein- und -ausgabe auf.</summary>
    public required string Program { get; init; }

    /// <summary>Argumente, z. B. <c>inspect-worker</c>. Nie über eine Shell.</summary>
    public IReadOnlyList<string> Arguments { get; init; } = [];

    /// <summary>Speicher für den Hilfsprozess. Reicht er nicht, ist die Datei nicht prüfbar.</summary>
    public long MemoryBytes { get; init; } = 1L << 30;

    /// <summary>
    /// Ordner für große entpackte Dateien, immer mit Wegwerfschlüssel. Er muss da sein; darin entsteht je Prüfung ein Unterordner, der danach verschwindet.
    /// </summary>
    public string? TempFolder { get; init; }

    /// <summary>Genehmigt je Prüfung den Platz in <see cref="TempFolder"/>; <c>null</c>: Es muss nur ein Gigabyte frei bleiben.</summary>
    public Func<ITempSpace>? TempSpace { get; init; }

    /// <summary>Zugabe zur Zeitgrenze der Strecke für Start und Antwort. Danach wird der Hilfsprozess beendet.</summary>
    public TimeSpan Grace { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>
/// Prüft jede Datei in einem eigenen Prozess. Er bekommt weder Pfad noch Schlüssel, nur die Bytes, nach denen er fragt. Absturz, Zeitablauf und Unsinn heißen
/// „nicht prüfbar“ und treffen nur diese eine Datei. Mehrere Aufrufe zugleich sind erlaubt; wie viele, begrenzt der Aufrufer.
/// </summary>
public sealed class IsolatedInspector(IsolatedInspectorOptions options) : IFileInspector
{
    private const string FolderPrefix = "windfang-inspect-";

    /// <summary>Nur diese Variablen sieht der Hilfsprozess: was Laufzeit, Zertifikatsspeicher und Sprache brauchen.</summary>
    private static readonly string[] PassedOn = ["SystemRoot", "windir", "SystemDrive", "ProgramFiles", "ProgramData", "PATH", "HOME", "USERPROFILE", "LOCALAPPDATA", "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_ROOT_ARM64", "DOTNET_BUNDLE_EXTRACT_BASE_DIR", "DOTNET_SYSTEM_GLOBALIZATION_INVARIANT", "LD_LIBRARY_PATH", "SSL_CERT_DIR", "SSL_CERT_FILE", "LANG", "LC_ALL"];

    /// <inheritdoc/>
    public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(policy);
        ct.ThrowIfCancellationRequested();
        var names = FileInspector.InspectName(fileName);
        InspectionReport report;
        try
        {
            report = await RunAsync(fileName, content, policy, unpacked, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Programm fehlt, Ordner nicht beschreibbar, Leitung abgerissen
            report = Failed(FindingIds.InspectionCrashed);
        }
        ct.ThrowIfCancellationRequested();
        // Das Urteil rechnet der Server selbst aus den Befunden; ein übernommener Hilfsprozess kann es nicht einfach behaupten
        var honest = report.Verdict == FileInspector.Report(null, report.Findings, report.Complete).Verdict;
        return FileInspector.Report(report.TypeId, [.. names.Concat(report.Findings).OrderByDescending(f => f.Verdict)], report.Complete && honest);
    }

    /// <summary>Löscht liegen gebliebene Zwischenordner nach einem harten Abbruch des Servers. Nur aufrufen, wenn in diesem Ordner keine Prüfung läuft.</summary>
    public void RemoveLeftovers()
    {
        foreach (var folder in Directory.GetDirectories(options.TempFolder ?? Path.GetTempPath(), FolderPrefix + "*")) Remove(folder);
    }

    private async Task<InspectionReport> RunAsync(string fileName, IInspectionSource content, InspectionPolicy policy, IUnpackedReceiver? unpacked, CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var allowance = new Allowance(limited, policy.Timeout + options.Grace);
        // Kurzer Name: Der Arbeitsordner eines Prozesses darf unter Windows nur 260 Zeichen lang sein
        var folder = Directory.CreateDirectory(Path.Combine(options.TempFolder ?? Path.GetTempPath(), FolderPrefix + Guid.NewGuid().ToString("N")[..16])).FullName;
        try
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            using var process = new Process { StartInfo = StartInfo(folder) };
            using var space = options.TempSpace?.Invoke() ?? new FolderSpace(folder);
            using var job = OperatingSystem.IsWindows() ? WindowsJob.Create(options.MemoryBytes * 2) : null;
            process.Start();
            var errors = Drain(process.StandardError.BaseStream);
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(limited.Token);
            var tooLarge = false;
            var watch = WatchMemory(process, () => tooLarge = true, watching.Token);
            InspectionReport? report = null;
            // Unter Windows bricht ein Token das Lesen aus der Leitung nicht ab, es endet erst mit dem Prozess
            using (limited.Token.Register(() => End(process)))
            {
                try
                {
                    // Der Hilfsprozess wartet auf seinen Auftrag; bis dahin gehört er schon zum Job
                    if (OperatingSystem.IsWindows()) job!.Add(process);
                    using var talk = new Conversation(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, new StartMessage(fileName, content.Length, policy, unpacked is not null, unpacked?.Together == true), content, space, unpacked, allowance, limited.Token);
                    report = await talk.RunAsync().ConfigureAwait(false);
                }
                catch (Exception) when (tooLarge || limited.IsCancellationRequested)
                {
                    // Der Grund steht unten
                }
                finally
                {
                    Kill(process);
                    await watching.CancelAsync().ConfigureAwait(false);
                    await watch.ConfigureAwait(false);
                    await errors.ConfigureAwait(false);
                }
            }
            if (report is not null) return report;
            if (tooLarge) return Failed(FindingIds.InspectionMemory);
            ct.ThrowIfCancellationRequested();
            if (!limited.IsCancellationRequested) return Failed(FindingIds.InspectionCrashed);
            var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["limit"] = FileInspector.Minutes(policy.Timeout) };
            return FileInspector.Report(null, [new Finding(FindingIds.InspectionTimeout, Verdict.Unchecked, "", values)], false);
        }
        finally
        {
            await RemoveAsync(folder).ConfigureAwait(false);
        }
    }

    private ProcessStartInfo StartInfo(string folder)
    {
        var info = new ProcessStartInfo(options.Program) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = folder };
        foreach (var argument in options.Arguments) info.ArgumentList.Add(argument);
        info.Environment.Clear();
        foreach (var name in PassedOn) if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) info.Environment[name] = value;
        foreach (var name in (string[])["TMPDIR", "TMP", "TEMP"]) info.Environment[name] = folder;
        info.Environment["DOTNET_GCHeapHardLimit"] = "0x" + options.MemoryBytes.ToString("X", CultureInfo.InvariantCulture);
        info.Environment["DOTNET_gcServer"] = "0";
        // Kein Speicherabbild und kein Anschluss für Fehlersuche: Beides enthielte den Inhalt der Datei
        info.Environment["DOTNET_EnableDiagnostics"] = "0";
        info.Environment["DOTNET_DbgEnableMiniDump"] = "0";
        info.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        return info;
    }

    /// <summary>
    /// <c>DOTNET_GCHeapHardLimit</c> begrenzt nur verwalteten Speicher. Alles andere fällt hier auf; unter Windows sorgt zusätzlich das Job-Objekt dafür.
    /// </summary>
    private async Task WatchMemory(Process process, Action tooLarge, CancellationToken ct)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                process.Refresh();
                if (process.HasExited) return;
                // Das Doppelte lässt Platz für Laufzeit und Übersetzer
                if (process.WorkingSet64 <= options.MemoryBytes * 2) continue;
                tooLarge();
                Kill(process);
                return;
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Beendet
        }
    }

    private static async Task Drain(Stream errors)
    {
        // Wird nur geleert, damit der Hilfsprozess nicht hängt. Nicht ins Protokoll: Es könnten Teile der Datei darin stehen
        var buffer = new byte[4096];
        try
        {
            while (await errors.ReadAsync(buffer).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Beendet
        }
    }

    private static void Kill(Process process)
    {
        End(process);
        try
        {
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Schon beendet
        }
    }

    private static void End(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or AggregateException)
        {
            // Schon beendet
        }
    }

    private static bool Remove(string folder)
    {
        try
        {
            Directory.Delete(folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Ohne Schlüssel wertlos; RemoveLeftovers räumt später auf
            return false;
        }
        return true;
    }

    private static async Task RemoveAsync(string folder)
    {
        // Unter Windows hält ein Virenschutz oder der eben beendete Prozess den Ordner manchmal noch kurz fest
        for (var attempt = 0; !Remove(folder) && attempt < 20; attempt++) await Task.Delay(100).ConfigureAwait(false);
    }

    internal static InspectionReport Failed(string id) => FileInspector.Report(null, [new Finding(id, Verdict.Unchecked, "", new Dictionary<string, string>(StringComparer.Ordinal))], false);
}
