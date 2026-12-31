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
    public async Task<InspectionReport> InspectAsync(string fileName, IInspectionSource content, InspectionPolicy policy, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(fileName);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentNullException.ThrowIfNull(policy);
        ct.ThrowIfCancellationRequested();
        var names = FileInspector.InspectName(fileName);
        InspectionReport report;
        try
        {
            report = await RunAsync(fileName, content, policy, ct).ConfigureAwait(false);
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

    private async Task<InspectionReport> RunAsync(string fileName, IInspectionSource content, InspectionPolicy policy, CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limited.CancelAfter(policy.Timeout + options.Grace);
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
                    report = await ServeAsync(process, new StartMessage(fileName, content.Length, policy), content, space, limited.Token).ConfigureAwait(false);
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

    /// <summary>Beantwortet Leseanfragen, bis das Ergebnis kommt; <c>null</c>, wenn der Prozess vorher endet. Alles, was der Hilfsprozess schickt, gilt als feindlich.</summary>
    private static async Task<InspectionReport?> ServeAsync(Process process, StartMessage start, IInspectionSource content, ITempSpace space, CancellationToken ct)
    {
        var input = process.StandardInput.BaseStream;
        var output = process.StandardOutput.BaseStream;
        await Frames.WriteAsync(input, FrameKind.Start, JsonSerializer.SerializeToUtf8Bytes(start, FrameJson.Default.StartMessage), ct).ConfigureAwait(false);
        var buffer = ArrayPool<byte>.Shared.Rent(Frames.LargestRead);
        var readFailed = false;
        long taken = 0;
        try
        {
            while (true)
            {
                if (await Frames.ReadHeadAsync(output, ct).ConfigureAwait(false) is not var (kind, length)) return null;
                switch (kind)
                {
                    case FrameKind.Read when length == 12:
                        await output.ReadExactlyAsync(buffer.AsMemory(0, 12), ct).ConfigureAwait(false);
                        var offset = BinaryPrimitives.ReadInt64LittleEndian(buffer);
                        var count = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(8));
                        if (offset < 0 || offset > start.Length || count is <= 0 or > Frames.LargestRead) throw new InvalidDataException("Unzulässige Leseanfrage.");
                        var read = -1;
                        try
                        {
                            read = await content.ReadAsync(offset, buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                        }
                        catch (Exception) when (!ct.IsCancellationRequested)
                        {
                            readFailed = true;
                        }
                        await (read < 0 ? Frames.WriteAsync(input, FrameKind.Failed, default, ct) : Frames.WriteAsync(input, FrameKind.Data, buffer.AsMemory(0, read), ct)).ConfigureAwait(false);
                        break;
                    case FrameKind.Space when length == 8:
                        await output.ReadExactlyAsync(buffer.AsMemory(0, 8), ct).ConfigureAwait(false);
                        var bytes = BinaryPrimitives.ReadInt64LittleEndian(buffer);
                        // Mehr als das Doppelte des Erlaubten braucht keine Prüfung, und zurückgeben lässt sich nur, was genehmigt war
                        if (bytes is 0 or > HeldMemory.Step || bytes < -taken || taken > 2 * Math.Max(start.Policy.MaxExpandedBytes, HeldMemory.Step)) throw new InvalidDataException("Unzulässige Bitte um Platz.");
                        if (bytes < 0) space.Return(-bytes);
                        else
                        {
                            var answer = await space.TakeAsync(bytes, ct).ConfigureAwait(false);
                            await Frames.WriteAsync(input, answer switch { SpaceAnswer.Granted => FrameKind.Data, SpaceAnswer.TooLarge => FrameKind.Never, _ => FrameKind.Failed }, default, ct).ConfigureAwait(false);
                            if (answer != SpaceAnswer.Granted) break;
                        }
                        taken += bytes;
                        break;
                    case FrameKind.Report:
                        var message = new byte[length];
                        await output.ReadExactlyAsync(message, ct).ConfigureAwait(false);
                        var report = JsonSerializer.Deserialize(message, FrameJson.Default.InspectionReport);
                        if (report is null || !IsPlausible(report)) throw new InvalidDataException("Unzulässiges Ergebnis.");
                        return readFailed && report.Complete ? Failed(FindingIds.InspectionReadFailed) : report;
                    default:
                        throw new InvalidDataException("Unerwartete Nachricht.");
                }
            }
        }
        finally
        {
            // Der Puffer hatte Klartext
            ArrayPool<byte>.Shared.Return(buffer, true);
        }
    }

    private static bool IsPlausible(InspectionReport report) =>
        Enum.IsDefined(report.Verdict) && report.Findings is not null && report.Findings.Count <= 5000 && report.TypeId is null or { Length: <= 200 }
        && report.Findings.All(f => f is { Id: not null, Path: not null, Values: not null } && Enum.IsDefined(f.Verdict) && FindingIds.All.ContainsKey(f.Id));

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

    private static InspectionReport Failed(string id) => FileInspector.Report(null, [new Finding(id, Verdict.Unchecked, "", new Dictionary<string, string>(StringComparer.Ordinal))], false);
}
