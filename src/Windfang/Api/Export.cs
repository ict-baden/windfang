// SPDX-License-Identifier: MIT
using System.Buffers;
using System.Text;
using Microsoft.Net.Http.Headers;
using Windfang.Core;
using Windfang.Core.Operations;

namespace Windfang.Api;

/// <summary>
/// Schreibt eine Datei zum Herunterladen fortlaufend in die Antwort. Bis zum ersten <see cref="FlushAsync"/> lässt sich noch ein Fehler
/// melden; danach bricht die Verbindung ab, damit niemand eine halbe Datei für vollständig hält.
/// </summary>
public sealed class ExportStream
{
    private const int FlushAt = 64 * 1024;
    private readonly HttpContext _context;
    private readonly ArrayBufferWriter<byte> _buffer = new(FlushAt * 2);

    private ExportStream(HttpContext context) => _context = context;

    /// <summary>Beginnt die Datei; der Browser speichert sie und zeigt sie nie an.</summary>
    public static ExportStream Start(HttpContext context, string fileName, string contentType)
    {
        SetAttachment(context, fileName);
        context.Response.ContentType = contentType;
        return new ExportStream(context);
    }

    /// <summary>Kennzeichnet die Antwort als Datei zum Speichern.</summary>
    public static void SetAttachment(HttpContext context, string fileName)
    {
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(fileName);
        context.Response.Headers.ContentDisposition = disposition.ToString();
        context.Response.Headers.CacheControl = "no-store";
    }

    /// <summary>Sprache einer Datei: Angabe <c>?language=</c>, sonst die des Browsers, sonst die Vorgabe des Servers.</summary>
    public static async Task<string> LanguageAsync(HttpContext context, ISettings settings)
    {
        if (context.Request.Query["language"] is [{ Length: > 0 } wanted, ..]) return ProductInfo.MatchLanguage(wanted) ?? throw ListRequest.BadParameter("language");
        return RequestLanguage(context) ?? (await settings.GetAsync<GeneralSettings>(context.RequestAborted)).DefaultLanguage;
    }

    /// <summary>Beste unterstützte Sprache aus <c>Accept-Language</c>.</summary>
    public static string? RequestLanguage(HttpContext context) =>
        context.Request.GetTypedHeaders().AcceptLanguage.OrderByDescending(l => l.Quality ?? 1).Select(l => ProductInfo.MatchLanguage(l.Value.Value)).FirstOrDefault(l => l is not null);

    /// <summary>Schreibt Text in UTF-8.</summary>
    public async ValueTask WriteAsync(string text)
    {
        Encoding.UTF8.GetBytes(text, _buffer);
        if (_buffer.WrittenCount >= FlushAt) await FlushAsync();
    }

    /// <summary>Sendet, was bisher geschrieben ist.</summary>
    public async ValueTask FlushAsync()
    {
        await _context.Response.Body.WriteAsync(_buffer.WrittenMemory, _context.RequestAborted);
        await _context.Response.Body.FlushAsync(_context.RequestAborted);
        _buffer.ResetWrittenCount();
    }
}
