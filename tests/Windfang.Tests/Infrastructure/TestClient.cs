// SPDX-License-Identifier: MIT
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Windfang.Core;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Tests;

/// <summary>Browser oder API-Zugang gegen den Testserver, mit den Köpfen der echten Oberfläche.</summary>
public sealed class TestClient
{
    private readonly WindfangFixture _server;
    private readonly string? _address;
    private readonly HttpClient _http;
    private readonly CookieContainer _cookies;

    internal TestClient(WindfangFixture server, string? address, Side side, CookieContainer? cookies = null)
    {
        (_server, _address, Side, _cookies) = (server, address, side, cookies ?? new CookieContainer());
        _http = new HttpClient(new CookieHandler(server.App.GetTestServer().CreateHandler(context => context.Features.Set(ListenerSide.Mark(side))), _cookies)) { BaseAddress = new Uri("http://localhost/") };
        if (address is not null) _http.DefaultRequestHeaders.Add("X-Test-Address", address);
    }

    /// <summary>Seite, an deren Anschluss der Browser spricht.</summary>
    public Side Side { get; }

    /// <summary>Derselbe Browser an einem anderen Anschluss. Er schickt dieselben Cookies mit, denn Browser trennen sie nicht nach Port.</summary>
    public TestClient At(Side side) => new(_server, _address, side, _cookies) { Bearer = Bearer, SendsMarker = SendsMarker };

    /// <summary>API-Schlüssel statt Cookie.</summary>
    public string? Bearer { get; set; }

    /// <summary>Schickt den Kopf <c>X-Windfang</c> mit.</summary>
    public bool SendsMarker { get; set; } = true;

    /// <summary>Wert des Sitzungscookies.</summary>
    public string? SessionKey => _cookies.GetCookies(new Uri("http://localhost/"))[SessionCookie.Name(Side)]?.Value;

    public Task<Answer> GetAsync(string path, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Get, path, null, headers);

    public Task<Answer> PostAsync(string path, object? body = null, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Post, path, body, headers);

    public Task<Answer> PutAsync(string path, object? body, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Put, path, body, headers);

    public Task<Answer> PatchAsync(string path, object? body, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Patch, path, body, headers);

    public Task<Answer> DeleteAsync(string path, params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Delete, path, null, headers);

    /// <summary>Schickt eine Anfrage; Pfade ohne <c>/api</c> am Anfang gelten ab <c>/api/v1</c>, mit <c>~</c> davor ab der Wurzel.</summary>
    public async Task<Answer> SendAsync(HttpMethod method, string path, object? body = null, params (string Name, string Value)[] headers)
    {
        using var request = Request(method, path, body, headers);
        using var response = await _http.SendAsync(request);
        return await Answer.ReadAsync(response);
    }

    /// <summary>Beginnt einen Abruf und liest erst nur die Köpfe; der Rest kommt, während der Aufrufer liest.</summary>
    public async Task<HttpResponseMessage> OpenAsync(string path)
    {
        using var request = Request(HttpMethod.Get, path, null, []);
        return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    /// <summary>Öffnet eine Ereignisverbindung.</summary>
    public async Task<EventReader> EventsAsync(string topics)
    {
        using var request = Request(HttpMethod.Get, $"/events?topics={topics}", null, []);
        var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new EventReader(response, await response.Content.ReadAsStreamAsync());
    }

    private HttpRequestMessage Request(HttpMethod method, string path, object? body, (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path.StartsWith('~') ? path[1..] : "/api/v1" + path);
        if (Bearer is not null) request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {Bearer}");
        else if (SendsMarker) request.Headers.Add("X-Windfang", "1");
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        request.Content = body switch
        {
            null => null,
            string text => new StringContent(text, Encoding.UTF8, "application/json"),
            HttpContent content => content,
            _ => new StringContent(WindfangJson.Write(body), Encoding.UTF8, "application/json"), // mit Länge, wie ein Browser
        };
        return request;
    }

    private sealed class CookieHandler(HttpMessageHandler inner, CookieContainer cookies) : DelegatingHandler(inner)
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is null && cookies.GetCookieHeader(request.RequestUri!) is { Length: > 0 } header) request.Headers.Add("Cookie", header);
            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Set-Cookie", out var set))
            {
                // Das Ablaufdatum folgt der Uhr des Servers, der Behälter der echten. Nur Löschen (leerer Wert) braucht es hier.
                foreach (var cookie in set) cookies.SetCookies(request.RequestUri!, cookie.Contains("=;") ? cookie : Regex.Replace(cookie, "; *expires=[^;]*", "", RegexOptions.IgnoreCase));
            }
            return response;
        }
    }
}

/// <summary>Antwort des Servers.</summary>
public sealed record Answer(HttpStatusCode Status, string Text, IReadOnlyDictionary<string, string> Headers)
{
    /// <summary>Rumpf, wie er ankam.</summary>
    public byte[] Bytes { get; init; } = [];

    /// <summary>Rumpf als JSON.</summary>
    public JsonNode Json => JsonNode.Parse(Text) ?? throw new InvalidOperationException("Leere Antwort");

    /// <summary>Fehlercode.</summary>
    public string? Code => (string?)Json["error"]?["code"];

    /// <summary>Feld des Rumpfs.</summary>
    public JsonNode? this[string name] => Json[name];

    /// <summary>Prüft einen Fehler.</summary>
    public Answer Is(ErrorCode error)
    {
        Assert.True((int)Status == error.Status && Text.Contains($"\"{error.Code}\"", StringComparison.Ordinal), $"Erwartet {error.Status} {error.Code}, bekommen {(int)Status}: {Text}");
        return this;
    }

    /// <summary>Prüft auf Erfolg.</summary>
    public Answer IsOk(HttpStatusCode? status = null)
    {
        Assert.True(status is null ? (int)Status is >= 200 and < 300 : Status == status, $"Erwartet {status?.ToString() ?? "Erfolg"}, bekommen {(int)Status}: {Text}");
        return this;
    }

    /// <summary>Schlüssel der Fehler an einem Feld.</summary>
    public IReadOnlyList<string> FieldErrors(string field) => [.. (Json["error"]?["fields"]?[field]?.AsArray() ?? []).Select(e => (string)e!["key"]!)];

    internal static async Task<Answer> ReadAsync(HttpResponseMessage response) => new(response.StatusCode, await response.Content.ReadAsStringAsync(),
        response.Headers.Concat(response.Content.Headers).ToDictionary(h => h.Key, h => string.Join(", ", h.Value), StringComparer.OrdinalIgnoreCase)) { Bytes = await response.Content.ReadAsByteArrayAsync() };
}

/// <summary>Kurzformen für wartende Antworten.</summary>
public static class AnswerTasks
{
    /// <summary>Erwartet Erfolg.</summary>
    public static async Task<Answer> Ok(this Task<Answer> answer, HttpStatusCode? status = null) => (await answer).IsOk(status);

    /// <summary>Erwartet einen Fehler.</summary>
    public static async Task<Answer> Fails(this Task<Answer> answer, ErrorCode error) => (await answer).Is(error);

    /// <summary>Erwartet eine Ausnahme mit diesem Fehlercode.</summary>
    public static async Task<ApiException> Throws(this Task task, ErrorCode error)
    {
        var exception = await Assert.ThrowsAsync<ApiException>(() => task);
        Assert.Equal(error.Code, exception.Code);
        return exception;
    }
}

/// <summary>Liest eine Ereignisverbindung.</summary>
public sealed class EventReader(HttpResponseMessage response, Stream stream) : IDisposable
{
    private readonly StreamReader _reader = new(stream);

    /// <summary>Kopfzeilen der Antwort.</summary>
    public HttpResponseMessage Response => response;

    /// <summary>Nächstes Ereignis; <c>null</c>, wenn der Server die Verbindung beendet.</summary>
    public async Task<(string Name, JsonNode Data)?> NextAsync(int seconds = 15)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        string? name = null;
        while (await _reader.ReadLineAsync(limit.Token) is { } line)
        {
            if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
            else if (line.StartsWith("data: ", StringComparison.Ordinal)) return (name!, JsonNode.Parse(line[6..])!);
        }
        return null;
    }

    /// <summary>Nächstes Ereignis eines Themas; andere werden übergangen.</summary>
    public async Task<JsonNode> NextAsync(string name)
    {
        while (await NextAsync() is { } next)
        {
            if (next.Name == name) return next.Data;
        }
        throw new InvalidOperationException($"Verbindung endete ohne „{name}“.");
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _reader.Dispose();
        response.Dispose();
    }
}
