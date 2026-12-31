// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Windfang.Core;
using Windfang.Core.Data;

namespace Windfang.Commands;

/// <summary>Fehler, den der Server gemeldet hat, mit seinem Text und Code.</summary>
internal sealed class RemoteException(HttpStatusCode status, string code, string message, IReadOnlyDictionary<string, JsonElement> args, TimeSpan? retryAfter) : Exception(message)
{
    /// <summary>HTTP-Status.</summary>
    public HttpStatusCode Status { get; } = status;

    /// <summary>Code, z. B. <c>WFG-3002</c>; leer, wenn etwas anderes als Windfang geantwortet hat.</summary>
    public string Code { get; } = code;

    /// <summary>Werte zum Fehler.</summary>
    public IReadOnlyDictionary<string, JsonElement> Args { get; } = args;

    /// <summary>So lange soll man warten.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>Später noch einmal versuchen hilft: Server startet neu, ist überlastet oder ein Proxy davor erreicht ihn gerade nicht.</summary>
    public bool Transient => (int)Status is 408 or 425 or 429 or 502 or 503 or 504;
}

/// <summary>Strecke, wie ein API-Zugang sie sieht.</summary>
internal sealed record RemoteRoute
{
    /// <summary>Kennung.</summary>
    public string Id { get; init; } = "";

    /// <summary>Name.</summary>
    public string Name { get; init; } = "";

    /// <summary>Zustand, <c>active</c> nimmt an.</summary>
    public string State { get; init; } = "";

    /// <summary>Größte Sendung in Byte; <c>null</c>: keine Grenze.</summary>
    public long? MaxBytes { get; init; }

    /// <summary>Rechte an ihr, z. B. <c>send</c>.</summary>
    public IReadOnlyList<string> Rights { get; init; } = [];
}

/// <summary>Datei einer Sendung auf dem Server.</summary>
internal sealed record RemoteFile
{
    /// <summary>Kennung.</summary>
    public string Id { get; init; } = "";

    /// <summary>Stelle, ab 1.</summary>
    public int Position { get; init; }

    /// <summary>Name, wie der Absender ihn angab. Nur Text: Erst <see cref="LocalName"/> macht daraus einen Dateinamen.</summary>
    public string Name { get; init; } = "";

    /// <summary>Größe.</summary>
    public long Size { get; init; }

    /// <summary>Prüfsumme (hexadezimal).</summary>
    public string? Sha256 { get; init; }
}

/// <summary>Sendung auf dem Server.</summary>
internal sealed record RemoteShipment
{
    /// <summary>Kennung.</summary>
    public string Id { get; init; } = "";

    /// <summary>Nummer, z. B. <c>W-2041</c>.</summary>
    public string Number { get; init; } = "";

    /// <summary>Strecke.</summary>
    public string RouteId { get; init; } = "";

    /// <summary>Betreff.</summary>
    public string Subject { get; init; } = "";

    /// <summary>Zustand, z. B. <c>awaitingApproval</c>.</summary>
    public string State { get; init; } = "";

    /// <summary>Grund des Zustands.</summary>
    public Core.Shipments.ShipmentReason? StateReason { get; init; }

    /// <summary>Wie sie durchgekommen ist, z. B. <c>exception</c>; ältere Server nennen es nicht.</summary>
    public string? Release { get; init; }

    /// <summary>Dateien.</summary>
    public IReadOnlyList<RemoteFile> Files { get; init; } = [];

    /// <summary>Liest eine Antwort. Die Einzelansicht darf die Sendung unter <c>shipment</c> führen und die Dateien daneben.</summary>
    public static RemoteShipment Of(JsonElement json)
    {
        if (!json.TryGetProperty("shipment", out var inner) || inner.ValueKind != JsonValueKind.Object) return json.Deserialize<RemoteShipment>(WindfangJson.Column)!;
        var shipment = inner.Deserialize<RemoteShipment>(WindfangJson.Column)!;
        return json.TryGetProperty("files", out var files) ? shipment with { Files = files.Deserialize<RemoteFile[]>(WindfangJson.Column) ?? [] } : shipment;
    }
}

/// <summary>
/// Ein Windfang-Server von der Büro- oder Anlagenseite aus gesehen, für die Befehle <c>send</c> und <c>fetch</c>. Verbindet sich nur verschlüsselt, außer auf dem eigenen Rechner, und folgt keinen
/// Weiterleitungen: Der Schlüssel geht nur an die genannte Adresse.
/// </summary>
internal sealed class RemoteServer : IDisposable
{
    /// <summary>Umgebungsvariable mit dem Schlüssel, falls es keine Datei gibt.</summary>
    public const string KeyVariable = "WINDFANG_API_KEY";

    private const int MaxAnswer = 32 * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly string _address;

    private RemoteServer(string address, HttpClient http) => (_address, _http) = (address, http);

    /// <summary>So lange versucht ein Befehl es bei Störungen weiter, solange nichts vorangeht.</summary>
    public required TimeSpan Patience { get; init; }

    /// <summary>So lange darf eine Übertragung stillstehen.</summary>
    public TimeSpan Stall { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Bereitet die Verbindung vor. Der Schlüssel kommt aus der Datei, sonst aus <see cref="KeyVariable"/>; als Argument stünde er in der Prozessliste.</summary>
    /// <param name="address">Adresse der Büro- oder Anlagenseite.</param>
    /// <param name="keyFile">Datei mit dem Schlüssel.</param>
    /// <param name="authorityFile">Zertifikat der Stelle, die das Zertifikat des Servers ausgestellt hat (<c>windfang-ca.crt</c>); sonst gilt, was der Rechner kennt.</param>
    /// <param name="patience">Andere <see cref="Patience"/>.</param>
    public static RemoteServer Open(string address, string? keyFile, string? authorityFile, TimeSpan? patience = null)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/" || uri.Query.Length > 0 || uri.UserInfo.Length > 0)
        {
            throw new UsageException($"--server: „{address}“ ist keine Adresse der Form https://schleuse.example.com:9341.");
        }
        if (uri.Scheme == "http" && !uri.IsLoopback) throw new ConfigurationException("--server: Unverschlüsselt geht es nur zum eigenen Rechner. Bitte https:// verwenden, sonst könnte jeder im Netz den Schlüssel mitlesen.");
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15), PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30) };
        if (authorityFile is not null) handler.SslOptions = new SslClientAuthenticationOptions { CertificateChainPolicy = Trusting(authorityFile) };
        var http = new HttpClient(handler) { BaseAddress = new Uri(uri.GetLeftPart(UriPartial.Authority) + "/api/v1/"), Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReadKey(keyFile));
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue(ProductInfo.Name, ProductInfo.Version));
        http.DefaultRequestHeaders.AcceptLanguage.Add(new StringWithQualityHeaderValue("de")); // wie alle Meldungen der Konsole
        return new RemoteServer(uri.GetLeftPart(UriPartial.Authority), http) { Patience = patience ?? TimeSpan.FromMinutes(10) };
    }

    /// <summary>Stellt fest, dass dort eine Büro- oder Anlagenseite von Windfang antwortet. Gibt bei Störungen früher auf als eine laufende Übertragung.</summary>
    public async Task CheckAsync(CancellationToken ct)
    {
        var info = await RetryAsync(() => GetAsync("info", ct), Patience < TimeSpan.FromSeconds(30) ? Patience : TimeSpan.FromSeconds(30), ct);
        var side = info.ValueKind == JsonValueKind.Object && info.TryGetProperty("side", out var given) && given.ValueKind == JsonValueKind.String ? given.GetString() : null;
        if (side is null) throw new ConfigurationException($"Unter {_address} antwortet kein Windfang.");
        if (side == "management") throw new ConfigurationException($"{_address} ist die Verwaltung. Abgeben und abholen geht auf der Büroseite (meist Port 9341) oder der Anlagenseite (meist Port 9342).");
    }

    /// <summary>Findet eine Strecke nach Name oder Kennung, an der der Zugang dieses Recht hat.</summary>
    public async Task<RemoteRoute> RouteAsync(string wanted, string right, CancellationToken ct)
    {
        var routes = ItemsOf<RemoteRoute>(await RetryAsync(() => GetAsync("routes/mine", ct), ct)).Where(r => r.Rights.Contains(right)).ToList();
        var found = routes.Where(r => r.Id == wanted).ToList();
        if (found.Count == 0) found = [.. routes.Where(r => r.Name.Equals(wanted.Trim(), StringComparison.OrdinalIgnoreCase))];
        if (found.Count == 1) return found[0];
        var deed = right == "send" ? "abgeben" : "abholen";
        throw new ConfigurationException(routes.Count == 0
            ? $"Dieser Zugang darf auf dieser Seite an keiner Strecke {deed}. In der Verwaltung braucht seine Rolle das Recht an der Strecke."
            : $"Eine Strecke „{wanted}“, an der dieser Zugang hier {deed} darf, gibt es nicht. Möglich: {string.Join(", ", routes.Select(r => r.Name))}");
    }

    /// <summary>Alle Einträge einer Liste, auch über mehrere Seiten.</summary>
    public async Task<IReadOnlyList<JsonElement>> ListAsync(string path, CancellationToken ct)
    {
        var all = new List<JsonElement>();
        string? cursor = null;
        do
        {
            var at = cursor is null ? path : $"{path}{(path.Contains('?') ? '&' : '?')}cursor={Uri.EscapeDataString(cursor)}";
            var page = await RetryAsync(() => GetAsync(at, ct), ct);
            all.AddRange(page.GetProperty("items").EnumerateArray());
            cursor = page.TryGetProperty("next", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
        }
        while (cursor is not null && all.Count < 100_000);
        return all;
    }

    /// <summary>Eine Sendung.</summary>
    public async Task<RemoteShipment> ShipmentAsync(string id, CancellationToken ct) => RemoteShipment.Of(await GetAsync($"shipments/{Uri.EscapeDataString(id)}", ct));

    /// <summary>Liest JSON.</summary>
    public Task<JsonElement> GetAsync(string path, CancellationToken ct) => JsonAsync(new HttpRequestMessage(HttpMethod.Get, path), ct);

    /// <summary>Schickt JSON und liest die Antwort; <c>default</c>, wenn sie leer ist.</summary>
    public Task<JsonElement> PostAsync(string path, object? body, CancellationToken ct) =>
        JsonAsync(new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : new StringContent(WindfangJson.Write(body), Encoding.UTF8, "application/json") }, ct);

    /// <summary>Löscht etwas.</summary>
    public Task DeleteAsync(string path, CancellationToken ct) => JsonAsync(new HttpRequestMessage(HttpMethod.Delete, path), ct, TimeSpan.FromSeconds(15));

    /// <summary>Schickt ein Stück einer Datei; liefert, wie viel der Server jetzt hat.</summary>
    public async Task<long> AppendAsync(string shipmentId, int position, long offset, ReadOnlyMemory<byte> chunk, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Patch, $"{ContentPath(shipmentId, position)}?offset={offset}") { Content = new ReadOnlyMemoryContent(chunk) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Headers.Add("X-Content-SHA256", Convert.ToHexStringLower(SHA256.HashData(chunk.Span)));
        return Received(await JsonAsync(request, ct, TimeSpan.FromMinutes(10)));
    }

    /// <summary>So viel hat der Server schon von einer Datei.</summary>
    public async Task<long> ReceivedAsync(string shipmentId, int position, CancellationToken ct) => Received(await GetAsync(ContentPath(shipmentId, position), ct));

    /// <summary>Öffnet einen Abruf ab einer Stelle. Der Aufrufer schließt die Antwort.</summary>
    public async Task<HttpResponseMessage> DownloadAsync(string path, long offset, string? sha256, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (offset > 0)
        {
            request.Headers.Range = new RangeHeaderValue(offset, null);
            if (sha256 is not null) request.Headers.IfRange = new RangeConditionHeaderValue($"\"{sha256}\""); // hat der Server inzwischen etwas anderes, beginnt er von vorn
        }
        var response = await SendAsync(request, ct, TimeSpan.FromSeconds(100));
        if (response.IsSuccessStatusCode) return response;
        using (response) throw await ErrorAsync(response, ct);
    }

    /// <summary>Wiederholt bei Störungen, bis es gelingt oder <see cref="Patience"/> um ist.</summary>
    public Task<T> RetryAsync<T>(Func<Task<T>> action, CancellationToken ct) => RetryAsync(action, Patience, ct);

    /// <summary>Nach einer Störung: wartet erst kurz, dann länger. <c>false</c>, wenn die Geduld zu Ende ist; <paramref name="since"/> beginnt neu, sobald etwas vorangeht.</summary>
    public async Task<bool> PauseAsync(Exception problem, int attempt, Stopwatch since, TimeSpan? patience = null, CancellationToken ct = default)
    {
        var wait = (problem as RemoteException)?.RetryAfter ?? TimeSpan.FromSeconds(Math.Min(20, Math.Pow(2, attempt)));
        if (since.Elapsed + wait > (patience ?? Patience)) return false;
        await Task.Delay(wait, ct);
        return true;
    }

    /// <summary>Eine Störung, nach der es sich lohnt, weiterzumachen.</summary>
    public static bool IsTransient(Exception exception) => exception switch
    {
        RemoteException remote => remote.Transient,
        HttpRequestException http => !IsCertificate(http),
        IOException or TimeoutException => true,
        _ => false,
    };

    /// <summary>Verständlicher Text für alles, was bei einer Verbindung schiefgeht.</summary>
    public string Explain(Exception exception) => exception switch
    {
        RemoteException { Status: HttpStatusCode.Unauthorized } remote => $"Der Server nimmt den Schlüssel nicht an ({remote.Code}). Er gilt nur auf der Seite, für die der API-Zugang angelegt ist, und nur von den dort erlaubten Adressen.",
        RemoteException { Code.Length: 0 } remote => $"{_address} antwortet mit {(int)remote.Status}, aber nicht wie Windfang. Ist ein Proxy dazwischen?",
        RemoteException remote => $"{remote.Message} ({remote.Code})",
        HttpRequestException http when IsCertificate(http) => $"Dem Zertifikat von {_address} vertraut dieser Rechner nicht. Hat Windfang es selbst ausgestellt, mit --ca die Datei windfang-ca.crt angeben (Verwaltung › Zugänge) und den Server mit einem Namen ansprechen, der im Zertifikat steht.",
        HttpRequestException http => $"{_address} ist nicht erreichbar: {http.InnerException?.Message ?? http.Message}",
        TimeoutException => $"{_address} antwortet nicht mehr.",
        _ => exception.Message,
    };

    /// <inheritdoc/>
    public void Dispose() => _http.Dispose();

    /// <summary>Einträge einer Antwort.</summary>
    public static IReadOnlyList<T> ItemsOf<T>(JsonElement json) => json.GetProperty("items").Deserialize<T[]>(WindfangJson.Column) ?? [];

    private static string ContentPath(string shipmentId, int position) => $"shipments/{Uri.EscapeDataString(shipmentId)}/files/{position}/content";

    private static long Received(JsonElement json) => json.GetProperty("received").GetInt64();

    private static bool IsCertificate(HttpRequestException exception) => exception.HttpRequestError == HttpRequestError.SecureConnectionError && exception.InnerException is AuthenticationException;

    private async Task<T> RetryAsync<T>(Func<Task<T>> action, TimeSpan patience, CancellationToken ct)
    {
        var since = Stopwatch.StartNew();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await action();
            }
            catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
            {
                if (!await PauseAsync(ex, attempt, since, patience, ct)) throw;
            }
        }
    }

    private async Task<JsonElement> JsonAsync(HttpRequestMessage request, CancellationToken ct, TimeSpan? limit = null)
    {
        using (request)
        using (var response = await SendAsync(request, ct, limit ?? TimeSpan.FromSeconds(100)))
        {
            if (!response.IsSuccessStatusCode) throw await ErrorAsync(response, ct);
            var body = await BodyAsync(response, ct);
            if (body.Length == 0) return default;
            try
            {
                return JsonSerializer.Deserialize<JsonElement>(body);
            }
            catch (JsonException)
            {
                throw new RemoteException(response.StatusCode, "", "", new Dictionary<string, JsonElement>(), null);
            }
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct, TimeSpan limit)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(limit);
        try
        {
            return await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timer.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private async Task<byte[]> BodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(Stall);
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(timer.Token);
            using var buffer = new MemoryStream();
            var part = new byte[64 * 1024];
            while (await stream.ReadAsync(part, timer.Token) is > 0 and var read)
            {
                if (buffer.Length + read > MaxAnswer) throw new ConfigurationException($"Die Antwort von {_address} ist zu groß.");
                buffer.Write(part, 0, read);
            }
            return buffer.ToArray();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException();
        }
    }

    private async Task<RemoteException> ErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var (code, message, args) = ("", "", new Dictionary<string, JsonElement>());
        try
        {
            var error = JsonSerializer.Deserialize<JsonElement>(await BodyAsync(response, ct)).GetProperty("error");
            code = error.GetProperty("code").GetString() ?? "";
            message = error.GetProperty("message").GetString() ?? "";
            if (error.TryGetProperty("args", out var given) && given.ValueKind == JsonValueKind.Object) args = given.EnumerateObject().ToDictionary(a => a.Name, a => a.Value);
            // Bei falschen Angaben steht das Wichtige an den Feldern
            if (error.TryGetProperty("fields", out var fields) && fields.ValueKind == JsonValueKind.Object)
            {
                foreach (var field in fields.EnumerateObject()) message += $" {field.Name}: {string.Join(" ", field.Value.EnumerateArray().Select(e => e.TryGetProperty("message", out var text) ? text.GetString() : null))}";
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            code = ""; // die Antwort kommt nicht von Windfang
        }
        return new RemoteException(response.StatusCode, code, message, args, response.Headers.RetryAfter?.Delta is { } delta && delta < TimeSpan.FromMinutes(5) ? delta : null);
    }

    private static string ReadKey(string? file)
    {
        if (file is null)
        {
            return Environment.GetEnvironmentVariable(KeyVariable) is { } given && !string.IsNullOrWhiteSpace(given) ? Checked(given.Trim(), KeyVariable)
                : throw new UsageException($"Der Schlüssel des API-Zugangs fehlt: mit --key-file die Datei nennen oder {KeyVariable} setzen.");
        }
        var info = new FileInfo(file);
        if (!info.Exists) throw new ConfigurationException($"--key-file: Die Datei {file} gibt es nicht.");
        if (info.Length > 4096) throw new ConfigurationException($"--key-file: {file} enthält keinen Schlüssel.");
        if (!OperatingSystem.IsWindows() && (info.UnixFileMode & (UnixFileMode.GroupRead | UnixFileMode.OtherRead)) != 0) Console.Error.WriteLine($"Warnung: Den Schlüssel in {file} können auch andere Konten lesen. Besser: chmod 600");
        return Checked(File.ReadLines(file).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "", file);
    }

    private static string Checked(string key, string source) => key.Length > 0 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '~' or '+' or '/' or '=') ? key
        : throw new ConfigurationException($"{source} enthält keinen Schlüssel eines API-Zugangs.");

    private static X509ChainPolicy Trusting(string file)
    {
        try
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = X509RevocationMode.NoCheck };
            var text = File.ReadAllText(file);
            if (text.Contains("-----BEGIN", StringComparison.Ordinal)) policy.CustomTrustStore.ImportFromPem(text);
            else policy.CustomTrustStore.Add(X509CertificateLoader.LoadCertificateFromFile(file));
            return policy.CustomTrustStore.Count > 0 ? policy : throw new CryptographicException();
        }
        catch (CryptographicException)
        {
            throw new ConfigurationException($"--ca: {file} enthält kein Zertifikat.");
        }
    }
}
