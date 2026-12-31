// SPDX-License-Identifier: MIT
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace IctBaden.Inspection.Scanners;

/// <summary>Ergebnis eines Programms.</summary>
internal sealed record ProgramResult(int ExitCode, string Output);

/// <summary>Startet Programme; in Tests austauschbar.</summary>
internal interface IProgramRunner
{
    Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, string workFolder, CancellationToken ct);
}

/// <summary>Startet ein Programm ohne Shell, mit bereinigter Umgebung und begrenzter Ausgabe. Bei Abbruch endet der ganze Prozessbaum.</summary>
internal sealed class ProgramRunner : IProgramRunner
{
    private const int MaxOutput = 64 * 1024;

    // Alles andere bleibt weg, vor allem die Einstellungen des Servers (Kennwörter, Schlüssel)
    private static readonly string[] Inherited =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "ALLUSERSPROFILE", "USERPROFILE", "LOCALAPPDATA", "APPDATA", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PSModulePath", "HOME", "TZ",
    ];

    public async Task<ProgramResult> RunAsync(string program, IReadOnlyList<string> arguments, string workFolder, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(program)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workFolder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var name in Inherited)
        {
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value) start.Environment[name] = value;
        }
        start.Environment["LC_ALL"] = "C";
        start.Environment["TMPDIR"] = start.Environment["TEMP"] = start.Environment["TMP"] = workFolder;

        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Exception e) when (e is Win32Exception or IOException or InvalidOperationException)
        {
            throw new ScannerException(ScannerReasons.Unreachable, e);
        }

        var output = new BoundedText(MaxOutput);
        var reading = Task.WhenAll(DrainAsync(process.StandardOutput.BaseStream, output), DrainAsync(process.StandardError.BaseStream, output));
        try
        {
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            // Ein übrig gebliebenes Kind kann die Ausgabe offen halten; auf sein Ende wartet niemand ewig
            await reading.WaitAsync(TimeSpan.FromSeconds(30), ct);
            return new(process.ExitCode, output.ToString());
        }
        catch
        {
            Kill(process);
            throw;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(TimeSpan.FromSeconds(10));
        }
        catch (Exception e) when (e is InvalidOperationException or Win32Exception or AggregateException or NotSupportedException)
        {
            // schon beendet
        }
    }

    private static async Task DrainAsync(Stream stream, BoundedText output)
    {
        var buffer = new byte[8192];
        try
        {
            while (await stream.ReadAsync(buffer) is > 0 and var read) output.Append(buffer.AsSpan(0, read));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Der Prozess wurde beendet
        }
    }

    /// <summary>Sammelt beide Ausgaben bis zur Grenze und liest danach nur noch weiter, damit das Programm nicht stehen bleibt.</summary>
    private sealed class BoundedText(int max)
    {
        private readonly MemoryStream _bytes = new();

        public void Append(ReadOnlySpan<byte> data)
        {
            lock (_bytes) _bytes.Write(data[..Math.Min(data.Length, max - (int)_bytes.Length)]);
        }

        /// <summary>
        /// Zeilen enden immer mit <c>\n</c>, damit <c>$</c> in den Suchmustern auch unter Windows passt. Manche Windows-Programme schreiben UTF-16 in eine Leitung;
        /// ohne die Nullbytes ist der englische Teil davon lesbar, und mehr wird nicht gebraucht.
        /// </summary>
        public override string ToString()
        {
            lock (_bytes) return Encoding.UTF8.GetString(_bytes.GetBuffer(), 0, (int)_bytes.Length).Replace("\0", "", StringComparison.Ordinal).Replace("\r\n", "\n", StringComparison.Ordinal);
        }
    }
}

/// <summary>Zustand der Arbeitsdatei nach der Prüfung.</summary>
internal enum WorkFileState
{
    Unchanged,
    Changed,
    Gone,
}

/// <summary>Klartext einer Datei für Scanner, die einen Pfad brauchen: Zufallsname, nur für das Dienstkonto lesbar, danach gelöscht.</summary>
internal sealed class WorkFile : IAsyncDisposable
{
    private const string Prefix = "scan-", Suffix = ".tmp";

    private readonly long _length;
    private byte[] _hash = [];

    private WorkFile(string path, long length)
    {
        Path = path;
        _length = length;
    }

    public string Path { get; }

    public static async Task<WorkFile> CreateAsync(string folder, IInspectionSource content, CancellationToken ct)
    {
        var file = new WorkFile(System.IO.Path.Combine(folder, Prefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) + Suffix), content.Length);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.Read, BufferSize = 0, PreallocationSize = content.Length };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using var stream = new FileStream(file.Path, options);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var reader = new SourceReader(content);
            var buffer = new byte[SourceReader.BlockSize];
            while (await reader.ReadAsync(buffer, ct) is > 0 and var read)
            {
                hash.AppendData(buffer, 0, read);
                await stream.WriteAsync(buffer.AsMemory(0, read), ct);
            }
            file._hash = hash.GetHashAndReset();
            return file;
        }
        catch (Exception e)
        {
            await file.DisposeAsync();
            if (e is IOException or UnauthorizedAccessException) throw new ScannerException(ScannerReasons.WorkFolder, e);
            throw;
        }
    }

    /// <summary>Vergleicht mit dem geschriebenen Inhalt. „Nichts gefunden“ zählt nur, wenn die Datei noch unverändert da ist: Sonst hat jemand eingegriffen.</summary>
    public async Task<WorkFileState> StateAsync(CancellationToken ct)
    {
        try
        {
            await using var stream = new FileStream(Path, new FileStreamOptions { Share = FileShare.ReadWrite | FileShare.Delete, Options = FileOptions.SequentialScan });
            if (stream.Length != _length) return WorkFileState.Changed;
            return (await SHA256.HashDataAsync(stream, ct)).AsSpan().SequenceEqual(_hash) ? WorkFileState.Unchanged : WorkFileState.Changed;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Auch „Zugriff verweigert“ kommt vom Virenschutz, der die Datei gerade sperrt
            return WorkFileState.Gone;
        }
    }

    public async ValueTask DisposeAsync()
    {
        // Ein Scanner kann die Datei noch kurz offen halten
        for (var attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                File.Delete(Path);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(100);
            }
        }
    }

    /// <summary>Löscht Reste eines Absturzes. Jüngere Dateien können zu einer laufenden Prüfung gehören.</summary>
    public static void Sweep(string folder, DateTime olderThanUtc)
    {
        // Beim nächsten Mal wieder. Eine gesperrte Datei darf die übrigen nicht liegen lassen
        string[] files = [];
        Try(() => files = Directory.GetFiles(folder, Prefix + "*" + Suffix));
        foreach (var path in files) Try(() =>
        {
            if (File.GetLastWriteTimeUtc(path) < olderThanUtc) File.Delete(path);
        });

        static void Try(Action action)
        {
            try
            {
                action();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Siehe oben
            }
        }
    }
}
