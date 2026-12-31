// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Windfang.Core;

namespace Windfang.Hosting;

/// <summary>
/// Schreibt das Protokoll in Dateien im Datenordner: je Tag eine, bei Überschreiten der Größe eine weitere, alte werden gelöscht. Das
/// Schreiben läuft im Hintergrund; eine volle Platte hält das Programm nicht an.
/// </summary>
internal sealed class FileLogProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly string _prefix;
    private readonly string _folder;
    private readonly TimeProvider _time;
    private readonly int _retainDays;
    private readonly long _maxBytes;
    private readonly Channel<(DateTimeOffset Time, string Text)> _lines;
    private readonly Task _writer;
    private long _dropped;
    private FileStream? _file;
    private DateOnly _day;
    private int _part;

    public FileLogProvider(string folder, int retainDays, long maxBytes, TimeProvider time, string prefix = "windfang-")
    {
        _prefix = prefix;
        _folder = folder;
        _time = time;
        _retainDays = retainDays;
        _maxBytes = maxBytes;
        _lines = Channel.CreateBounded<(DateTimeOffset, string)>(new BoundedChannelOptions(20_000) { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite }, _ => Interlocked.Increment(ref _dropped));
        _writer = Task.Run(WriteAsync);
    }

    internal IExternalScopeProvider? Scopes { get; private set; }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => Scopes = scopeProvider;

    public void Dispose()
    {
        _lines.Writer.TryComplete();
        _writer.Wait(TimeSpan.FromSeconds(5));
    }

    internal void Write(LogLevel level, string category, string message, Exception? exception)
    {
        var now = _time.GetLocalNow();
        var text = new StringBuilder(message.Length + 80);
        text.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture)).Append(' ').Append(Short(level)).Append(' ').Append(category).Append(": ");
        AppendIndented(text, message);
        if (exception is not null) AppendIndented(text.Append("\n    "), exception.ToString());
        _lines.Writer.TryWrite((now, text.Append('\n').ToString()));
    }

    /// <summary>Rückt Folgezeilen ein, damit niemand über Eingaben ganze Protokollzeilen vortäuschen kann.</summary>
    private static void AppendIndented(StringBuilder text, string value)
    {
        foreach (var c in value)
        {
            if (c == '\n') text.Append("\n    ");
            else if (c != '\r') text.Append(char.IsControl(c) && c != '\t' ? '\uFFFD' : c);
        }
    }

    private static string Short(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        _ => "CRT",
    };

    private async Task WriteAsync()
    {
        await foreach (var first in _lines.Reader.ReadAllAsync())
        {
            var line = first;
            try
            {
                do
                {
                    await WriteLineAsync(line.Time, line.Text);
                }
                while (_lines.Reader.TryRead(out line));
                if (Interlocked.Exchange(ref _dropped, 0) is > 0 and var lost) await WriteLineAsync(_time.GetLocalNow(), $"… {lost} Einträge verworfen, das Schreiben kam nicht nach.\n");
                await _file!.FlushAsync();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Close(); // Platte voll oder Ordner weg: beim nächsten Eintrag neu versuchen
            }
        }
        Close();
    }

    private async Task WriteLineAsync(DateTimeOffset time, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var day = DateOnly.FromDateTime(time.Date);
        if (_file is null || _day != day) Open(day, day == _day ? _part : 0);
        while (_file!.Length > 0 && _file.Length + bytes.Length > _maxBytes) Open(day, _part + 1);
        await _file.WriteAsync(bytes);
    }

    private void Open(DateOnly day, int part)
    {
        Close();
        DataFolder.CreatePrivateFolder(_folder);
        if (day != _day) DeleteOld(day);
        _day = day;
        _part = part;
        var name = $"{_prefix}{day:yyyy-MM-dd}{(part == 0 ? "" : $".{part}")}.log";
        _file = new FileStream(Path.Combine(_folder, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
    }

    private void DeleteOld(DateOnly today)
    {
        foreach (var path in Directory.GetFiles(_folder, _prefix + "*.log"))
        {
            var name = Path.GetFileName(path);
            if (name.Length < _prefix.Length + 10 || !DateOnly.TryParseExact(name.AsSpan(_prefix.Length, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            if (day < today.AddDays(-_retainDays)) File.Delete(path);
        }
    }

    private void Close()
    {
        try
        {
            _file?.Dispose();
        }
        catch (IOException)
        {
            // Rest ließ sich nicht mehr schreiben
        }
        _file = null;
    }

    private sealed class FileLogger(FileLogProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner.Scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) owner.Write(logLevel, category, formatter(state, exception), exception);
        }
    }
}
