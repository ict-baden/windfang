// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Windfang.Commands;
using Windfang.Core;
using Windfang.Core.Shipments;

namespace Windfang.Tests.Commands;

/// <summary>
/// Die Seite eines Windfang-Servers, wie <c>send</c> und <c>fetch</c> sie sehen, auf einem echten Port von <c>127.0.0.1</c> und mit Störungen auf Wunsch. Das Zusammenspiel mit dem echten Server
/// prüft <c>tests/e2e/transfer.test.mjs</c>.
/// </summary>
internal sealed class FakeServer : IAsyncDisposable
{
    public const string Key = "wfg_abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQ";

    private readonly WebApplication _app;
    private int _number = 2040;

    private FakeServer(WebApplication app) => _app = app;

    /// <summary>Datei im Speicher.</summary>
    internal sealed class StoredFile(string id, int position, string name, long size)
    {
        public string Id { get; } = id;
        public int Position { get; } = position;
        public string Name { get; } = name;
        public long Size { get; } = size;
        public MemoryStream Content { get; } = new();
        public string? VendorSha256 { get; init; }
        public string? Sha256 { get; set; }
        public object View => new { Id, Position, Name, Size, received = Content.Length, Sha256, VendorSha256 };
    }

    /// <summary>Sendung im Speicher.</summary>
    internal sealed class Stored
    {
        public required string Id { get; init; }
        public required string Number { get; init; }
        public string RouteId { get; init; } = "r1";
        public string Subject { get; init; } = "";
        public string Purpose { get; init; } = "";
        public string State { get; set; } = "draft";
        public ShipmentReason? Reason { get; set; }
        public List<StoredFile> Files { get; } = [];
        public object View => new { Id, Number, RouteId, Subject, Purpose, State, stateReason = Reason, files = Files.Select(f => f.View) };
    }

    public ConcurrentDictionary<string, Stored> Shipments { get; } = new();

    /// <summary>Bestätigte Dateien: Kennung und Prüfsumme.</summary>
    public ConcurrentBag<(string Pickup, string FileId, string Sha256)> Confirmed { get; } = [];

    /// <summary>Greift vor jeder Anfrage ein; <c>true</c> heißt, die Antwort ist schon da.</summary>
    public Func<HttpContext, Task<bool>> Disturb { get; set; } = _ => Task.FromResult(false);

    /// <summary>Greift ein, nachdem ein Stück gespeichert ist und bevor die Antwort hinausgeht.</summary>
    public Action<HttpContext> AfterAppend { get; set; } = _ => { };

    /// <summary>Ändert, was beim Abholen hinausgeht.</summary>
    public Func<StoredFile, byte[]> Serve { get; set; } = f => f.Content.ToArray();

    /// <summary>Zustand nach dem Abschicken.</summary>
    public (string State, ShipmentReason? Reason) Outcome { get; set; } = ("available", null);

    /// <summary>Größte Sendung auf der Strecke <c>r1</c>.</summary>
    public long? MaxBytes { get; set; }

    public string Side { get; set; } = "office";

    public string Address { get; private set; } = "";

    public static async Task<FakeServer> StartAsync(X509Certificate2? certificate = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0, l => { if (certificate is not null) l.UseHttps(certificate); }));
        var app = builder.Build();
        var server = new FakeServer(app);
        app.Run(server.AnswerAsync);
        await app.StartAsync();
        server.Address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        return server;
    }

    public RemoteServer Open(string keyFile, TimeSpan? patience = null) => RemoteServer.Open(Address, keyFile, null, patience);

    /// <summary>Legt eine Sendung zum Abholen bereit.</summary>
    public Stored Put(params (string Name, byte[] Content)[] files)
    {
        var shipment = new Stored { Id = Guid.NewGuid().ToString("N"), Number = $"W-{Interlocked.Increment(ref _number)}", State = "available" };
        foreach (var (name, content) in files)
        {
            var file = new StoredFile(Guid.NewGuid().ToString("N"), shipment.Files.Count + 1, name, content.Length) { Sha256 = Sha(content) };
            file.Content.Write(content);
            shipment.Files.Add(file);
        }
        Shipments[shipment.Id] = shipment;
        return shipment;
    }

    public static string Sha(ReadOnlySpan<byte> content) => Convert.ToHexStringLower(SHA256.HashData(content));

    public async ValueTask DisposeAsync() => await _app.DisposeAsync();

    private async Task AnswerAsync(HttpContext context)
    {
        if (await Disturb(context)) return;
        var path = context.Request.Path.Value!["/api/v1/".Length..].Split('/');
        if (context.Request.Headers.Authorization != "Bearer " + Key) await FailAsync(context, 401, "WFG-1106", "Der Schlüssel gilt nicht.");
        else if (path is ["info"]) await WriteAsync(context, new { side = Side });
        else if (path is ["routes", "mine"]) await WriteAsync(context, new { items = new[] { new { id = "r1", name = "Rezepte → Linie 2", state = "active", maxBytes = MaxBytes, rights = new[] { "send", "collect" } }, new { id = "r2", name = "Nur lesen", state = "active", maxBytes = (long?)null, rights = new[] { "view" } } } });
        else if (path is ["pickup"]) await WriteAsync(context, new { items = Shipments.Values.Where(s => s.State is "available" or "collected").Select(s => s.View) });
        else if (path is ["shipments"]) await CreateAsync(context);
        else if (path is ["pickups", var pickup, "confirm"])
        {
            var body = await ReadAsync(context);
            Confirmed.Add((pickup, body.GetProperty("fileId").GetString()!, body.GetProperty("sha256").GetString()!));
            context.Response.StatusCode = 204;
        }
        else if (path is ["shipments", var id, ..] && Shipments.TryGetValue(id, out var shipment)) await ShipmentAsync(context, shipment, path[2..]);
        else await FailAsync(context, 404, "WFG-1004", "Das gibt es nicht.");
    }

    private async Task CreateAsync(HttpContext context)
    {
        var body = await ReadAsync(context);
        var shipment = new Stored { Id = Guid.NewGuid().ToString("N"), Number = $"W-{Interlocked.Increment(ref _number)}", RouteId = body.GetProperty("routeId").GetString()!, Subject = body.GetProperty("subject").GetString()!, Purpose = body.GetProperty("purpose").GetString()! };
        Shipments[shipment.Id] = shipment;
        await WriteAsync(context, shipment.View);
    }

    private async Task ShipmentAsync(HttpContext context, Stored shipment, string[] path)
    {
        switch (path)
        {
            case [] when context.Request.Method == "DELETE" && shipment.State == "draft":
                Shipments.TryRemove(shipment.Id, out _);
                context.Response.StatusCode = 204;
                break;
            case []:
                await WriteAsync(context, shipment.View);
                break;
            case ["files"]:
                var body = await ReadAsync(context);
                var added = new StoredFile(Guid.NewGuid().ToString("N"), shipment.Files.Count + 1, body.GetProperty("name").GetString()!, body.GetProperty("size").GetInt64()) { VendorSha256 = body.GetProperty("vendorSha256").GetString() };
                if (shipment.Files.Sum(f => f.Size) + added.Size > MaxBytes)
                {
                    await FailAsync(context, 413, "WFG-4007", "Die Strecke erlaubt nicht so viel.");
                    break;
                }
                if (added.Size == 0) added.Sha256 = Sha([]);
                shipment.Files.Add(added);
                await WriteAsync(context, added.View);
                break;
            case ["files", var position, "content"]:
                await ContentAsync(context, shipment.Files[int.Parse(position) - 1]);
                break;
            case ["submit"]:
                if (shipment.State != "draft") await FailAsync(context, 409, "WFG-4001", "Schon abgeschickt.");
                else
                {
                    (shipment.State, shipment.Reason) = Outcome;
                    await WriteAsync(context, shipment.View);
                }
                break;
            case ["files", var position, "download"]:
                await DownloadAsync(context, shipment, shipment.Files[int.Parse(position) - 1]);
                break;
            case ["package"]:
                context.Response.Headers[FetchCommand.PickupHeader] = "p-paket";
                context.Response.Headers.ContentDisposition = $"attachment; filename=\"{shipment.Number}.zip\"";
                await context.Response.Body.WriteAsync(shipment.Files.SelectMany(f => f.Content.ToArray()).ToArray());
                break;
        }
    }

    private async Task ContentAsync(HttpContext context, StoredFile file)
    {
        if (context.Request.Method == "PATCH")
        {
            var offset = long.Parse(context.Request.Query["offset"]!);
            using var chunk = new MemoryStream();
            await context.Request.Body.CopyToAsync(chunk);
            if (offset != file.Content.Length)
            {
                await FailAsync(context, 409, "WFG-3002", "Das Stück schließt nicht an.", new { expected = file.Content.Length });
                return;
            }
            if (Sha(chunk.ToArray()) != context.Request.Headers["X-Content-SHA256"])
            {
                await FailAsync(context, 422, "WFG-3003", "Das Stück ist beschädigt.");
                return;
            }
            file.Content.Write(chunk.ToArray());
            if (file.Content.Length == file.Size) file.Sha256 = Sha(file.Content.ToArray());
            AfterAppend(context);
            if (context.RequestAborted.IsCancellationRequested) return;
        }
        await WriteAsync(context, file.View);
    }

    private async Task DownloadAsync(HttpContext context, Stored shipment, StoredFile file)
    {
        var content = Serve(file);
        var from = 0L;
        if (context.Request.GetTypedHeaders().Range is { } range && context.Request.GetTypedHeaders().IfRange?.EntityTag?.Tag == $"\"{file.Sha256}\"")
        {
            from = range.Ranges.Single().From!.Value;
            context.Response.StatusCode = 206;
            context.Response.Headers.ContentRange = $"bytes {from}-{content.Length - 1}/{content.Length}";
        }
        context.Response.Headers[FetchCommand.PickupHeader] = "p-" + file.Position;
        context.Response.ContentLength = content.Length - from;
        await context.Response.Body.WriteAsync(content.AsMemory((int)from));
        if (file == shipment.Files[^1]) shipment.State = "collected";
    }

    private static async Task<JsonElement> ReadAsync(HttpContext context) => (await JsonDocument.ParseAsync(context.Request.Body)).RootElement;

    private static Task WriteAsync(HttpContext context, object value) => context.Response.WriteAsync(WindfangJson.Write(value));

    public static async Task FailAsync(HttpContext context, int status, string code, string message, object? args = null)
    {
        context.Response.StatusCode = status;
        await context.Response.WriteAsync(WindfangJson.Write(new { error = new { code, key = "x", args = args ?? new { }, message } }));
    }
}
