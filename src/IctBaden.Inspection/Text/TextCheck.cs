// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Net;
using System.Text;
using System.Text.Json;
using IctBaden.Inspection.Content;
using IctBaden.Inspection.Names;

namespace IctBaden.Inspection.Text;

/// <summary>Regeln für lesbaren Text und die Formate, die daraus bestehen.</summary>
internal static class TextCheck
{
    private static readonly SearchValues<char> Suspicious = SearchValues.Create(
        [.. Enumerable.Range(0, 32).Where(c => c is not (9 or 10 or 12 or 13)).Select(c => (char)c), .. Enumerable.Range(0x7F, 33).Select(c => (char)c), .. "\u202A\u202B\u202C\u202D\u202E\u2066\u2067\u2068\u2069"]);

    private static readonly string[] ScriptStarts =
    [
        "#!", "@echo ", "<?php", "<%@", "<script", "<job>", "<job ", "<hta:", "windows registry editor", "regedit4", "[internetshortcut]", "[desktop entry]", "#requires ", "set-executionpolicy",
        "powershell ", "powershell.exe", "cmd /c", "cmd.exe", "option explicit", "on error resume next", "import-module ", "createobject(", "wscript.",
    ];

    /// <summary>Anfang des Textes ohne führende Leerzeichen, klein geschrieben.</summary>
    public static string Start(FileContent content, TextKind kind)
    {
        using var reader = TextProbe.Open(content, kind.Encoding);
        var head = new char[2048];
        return new string(head, 0, reader.ReadBlock(head)).TrimStart().ToLowerInvariant();
    }

    /// <summary>Beginnt der Text wie ein Skript?</summary>
    public static bool IsScript(string start) => ScriptStarts.Any(s => start.StartsWith(s, StringComparison.Ordinal));

    /// <summary>Beginnt der Text wie eine Webseite?</summary>
    public static bool IsHtml(string start) => start.StartsWith("<!doctype html", StringComparison.Ordinal) || start.StartsWith("<html", StringComparison.Ordinal);

    /// <summary>Kodierung, Steuerzeichen und Zeichen zum Umdrehen der Leserichtung.</summary>
    public static void Characters(FileContent content, TextKind kind, string path, FindingList findings, bool strict, CancellationToken ct)
    {
        if (!kind.Known) findings.Add(FindingIds.TextEncoding, Verdict.Notice, path);
        using var reader = TextProbe.Open(content, kind.Encoding);
        var buffer = new char[32 * 1024];
        var (control, bidi) = (false, false);
        int read;
        while (!(control && bidi) && (read = reader.Read(buffer)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var rest = buffer.AsSpan(0, read);
            for (int at; !(control && bidi) && (at = rest.IndexOfAny(Suspicious)) >= 0; rest = rest[(at + 1)..])
            {
                if (NameRules.IsBidi(rest[at])) bidi = true;
                else control = true;
            }
        }
        if (control) findings.Add(FindingIds.TextControl, strict ? Verdict.Blocked : Verdict.Notice, path);
        if (bidi) findings.Add(FindingIds.TextBidi, Verdict.Notice, path);
    }

    /// <summary>Tabelle.</summary>
    public static void Csv(FileContent content, TextKind kind, string path, FindingList findings, Verdict active, CancellationToken ct)
    {
        using var reader = TextProbe.Open(content, kind.Encoding);
        new CsvCheck(findings, path, active).Run(reader, ct);
    }

    /// <summary>JSON, Stück für Stück gelesen.</summary>
    public static void Json(FileContent content, TextKind kind, string path, FindingList findings, CancellationToken ct)
    {
        // Utf8JsonReader kennt nur UTF-8. Andere Kodierungen sind für JSON nicht vorgesehen
        if (kind is not { Known: true, Encoding: UTF8Encoding } || !JsonIsValid(content, ct)) findings.Add(FindingIds.JsonDamaged, Verdict.Blocked, path);
    }

    private static bool JsonIsValid(FileContent content, CancellationToken ct)
    {
        var buffer = new byte[64 * 1024];
        var state = new JsonReaderState(new JsonReaderOptions { MaxDepth = 256 });
        Span<byte> mark = stackalloc byte[3];
        long at = content.TryRead(0, mark) && mark.SequenceEqual((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]) ? 3 : 0;
        var kept = 0;
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var read = content.ReadUpTo(at, buffer.AsSpan(kept));
                at += read;
                var last = at >= content.Length;
                var reader = new Utf8JsonReader(buffer.AsSpan(0, kept + read), last, state);
                while (reader.Read()) { }
                if (last) return true;
                state = reader.CurrentState;
                var used = (int)reader.BytesConsumed;
                kept = kept + read - used;
                buffer.AsSpan(used, kept).CopyTo(buffer);
                // Ein einzelner Wert ist länger als der Puffer
                if (kept == buffer.Length) Array.Resize(ref buffer, buffer.Length * 2);
            }
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Sucht in HTML nach allem, was Programmcode ausführt oder nachlädt. Arbeitet überlappend in Stücken, damit nichts an einer Grenze durchrutscht.
    /// </summary>
    public static bool HasActiveMarkup(FileContent content, TextKind kind, CancellationToken ct)
    {
        const int Overlap = 256;
        using var reader = TextProbe.Open(content, kind.Encoding);
        var buffer = new char[32 * 1024];
        var kept = 0;
        int read;
        while ((read = reader.ReadBlock(buffer, kept, buffer.Length - kept)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            var part = buffer.AsSpan(0, kept + read);
            // „java&#115;cript:“ liest der Browser wie im Klartext
            if (HasActiveMarkup(part) || part.Contains('&') && HasActiveMarkup(WebUtility.HtmlDecode(new string(part)))) return true;
            kept = Math.Min(Overlap, part.Length);
            part[^kept..].CopyTo(buffer);
        }
        return false;
    }

    private static bool HasActiveMarkup(ReadOnlySpan<char> text)
    {
        foreach (var word in (ReadOnlySpan<string>)["<script", "<iframe", "<object", "<embed", "<applet", "<frame", "<base", "javascript:", "vbscript:", "http-equiv=\"refresh", "http-equiv='refresh", "http-equiv=refresh", "data:text/html", "srcdoc"])
            if (text.Contains(word, StringComparison.OrdinalIgnoreCase)) return true;
        // Ereignisse wie onload= innerhalb eines Tags
        for (int at; (at = text.IndexOf("on", StringComparison.OrdinalIgnoreCase)) >= 0; text = text[(at + 2)..])
        {
            if (at == 0 || !(char.IsWhiteSpace(text[at - 1]) || text[at - 1] is '/' or '"' or '\'')) continue;
            var rest = text[(at + 2)..];
            var letters = 0;
            while (letters < rest.Length && char.IsAsciiLetter(rest[letters])) letters++;
            if (letters >= 3 && rest[letters..].TrimStart().StartsWith("=")) return true;
        }
        return false;
    }

    /// <summary>Intel HEX oder Motorola S-Record: Aufbau und Prüfsumme jeder Zeile. <c>null</c>: kein solches Format.</summary>
    public static bool? Firmware(string type, FileContent content, TextKind kind, string path, FindingList findings, CancellationToken ct)
    {
        using var reader = TextProbe.Open(content, kind.Encoding);
        var line = new char[1024];
        Span<byte> bytes = stackalloc byte[512];
        var length = 0;
        var number = 1;
        var records = 0;
        while (true)
        {
            var next = reader.Read();
            if (next >= 0 && next is not ('\r' or '\n'))
            {
                // Zeilen beider Formate sind höchstens rund 530 Zeichen lang
                if (length == line.Length) return records == 0 ? null : Broken(number);
                line[length++] = (char)next;
                continue;
            }
            var text = line.AsSpan(0, length).Trim();
            length = 0;
            if (text.Length > 0)
            {
                var ok = Record(type, text, bytes);
                if (ok is null && records == 0) return null;
                if (ok is not true) return Broken(number);
                records++;
            }
            if (next < 0) return records > 0 ? true : null;
            if (next == '\n') number++;
            if (number % 4096 == 0) ct.ThrowIfCancellationRequested();
        }

        bool Broken(int at)
        {
            findings.Add(FindingIds.FirmwareChecksum, Verdict.Blocked, path, ("line", at));
            return false;
        }
    }

    private static bool? Record(string type, ReadOnlySpan<char> text, Span<byte> bytes)
    {
        var hex = type == "intelhex" ? text[0] == ':' ? text[1..] : default : text[0] == 'S' && text.Length > 2 && char.IsAsciiDigit(text[1]) ? text[2..] : default;
        if (hex.Length < 6 || hex.Length % 2 != 0 || hex.Length / 2 > bytes.Length) return null;
        if (Convert.FromHexString(hex, bytes, out _, out var written) != OperationStatus.Done) return null;
        var data = bytes[..written];
        byte sum = 0;
        foreach (var b in data) sum += b;
        return type == "intelhex" ? data.Length == data[0] + 5 && sum == 0 : data.Length == data[0] + 1 && sum == 0xFF;
    }
}
