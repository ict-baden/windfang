// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using NpgsqlTypes;
using Windfang.Core.Data;

namespace Windfang.Core.Operations;

/// <summary>Verteiler für Meldungen innerhalb dieses Knotens; mit PostgreSQL reicht <see cref="EventBridge"/> sie an die anderen weiter.</summary>
internal sealed class EventHub(ILogger<EventHub> log, IEnumerable<EventTopic> topics) : IEventHub
{
    private static readonly JsonElement RefreshData = JsonSerializer.SerializeToElement(new { refresh = true });
    private readonly ConcurrentDictionary<long, Listener> _listeners = new();
    private readonly Dictionary<string, EventTopic> _topics = topics.ToDictionary(t => t.Name, StringComparer.Ordinal);
    private long _next;

    /// <summary>Themen für Oberflächen.</summary>
    public IReadOnlyDictionary<string, EventTopic> Topics => _topics;

    /// <summary>Wird mit jeder eigenen Meldung aufgerufen (Weitergabe an andere Knoten).</summary>
    public Action<EventMessage>? Forward { get; set; }

    public void Publish(string topic, object data, EventScope? scope = null)
    {
        var message = new EventMessage(topic, JsonSerializer.SerializeToElement(data, WindfangJson.Column), scope);
        Deliver(message);
        Forward?.Invoke(message);
    }

    public void PublishAfter(DbTx tx, string topic, object data, EventScope? scope = null) => tx.AfterCommit(() => Publish(topic, data, scope));

    public IDisposable Listen(string topic, Action<EventMessage> handler) => Add(new Listener(t => t == topic, handler));

    /// <summary>
    /// Abonniert Themen mit Puffer. Kommt der Empfänger nicht nach, gehen Meldungen verloren; er bekommt dann je Thema <c>{"refresh":true}</c>.
    /// </summary>
    public EventSubscription Subscribe(IReadOnlySet<string> subscribed, int capacity = 500)
    {
        var subscription = new EventSubscription(capacity);
        subscription.Registration = Add(new Listener(subscribed.Contains, subscription.Offer));
        return subscription;
    }

    /// <summary>Stellt eine Meldung nur auf diesem Knoten zu.</summary>
    public void Deliver(EventMessage message)
    {
        foreach (var listener in _listeners.Values)
        {
            if (!listener.Wants(message.Topic)) continue;
            try
            {
                listener.Handler(message);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Empfänger einer Meldung zum Thema {Topic} ist gescheitert.", message.Topic);
            }
        }
    }

    /// <summary>Alle Themen auf „neu laden“ setzen, z. B. nach einer Unterbrechung zwischen den Knoten.</summary>
    public void RefreshAll(IEnumerable<string> extraTopics)
    {
        foreach (var topic in _topics.Keys.Concat(extraTopics).Distinct()) Deliver(new EventMessage(topic, RefreshData, null));
    }

    internal static EventMessage RefreshMessage(string topic) => new(topic, RefreshData, null);

    private Registration Add(Listener listener)
    {
        var id = Interlocked.Increment(ref _next);
        _listeners[id] = listener;
        return new Registration(() => _listeners.TryRemove(id, out _));
    }

    private sealed record Listener(Func<string, bool> Wants, Action<EventMessage> Handler);

    private sealed class Registration(Action remove) : IDisposable
    {
        public void Dispose() => remove();
    }
}

/// <summary>Gepufferter Empfang für eine Verbindung.</summary>
internal sealed class EventSubscription : IDisposable
{
    private readonly Channel<EventMessage> _channel;
    private readonly ConcurrentDictionary<string, bool> _lost = new(StringComparer.Ordinal);

    public EventSubscription(int capacity) =>
        _channel = Channel.CreateBounded<EventMessage>(new BoundedChannelOptions(capacity) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true }, dropped => _lost[dropped.Topic] = true);

    internal IDisposable? Registration { get; set; }

    public void Offer(EventMessage message) => _channel.Writer.TryWrite(message);

    /// <summary>Wartet auf die nächste Meldung.</summary>
    public ValueTask<bool> WaitAsync(CancellationToken ct) => _channel.Reader.WaitToReadAsync(ct);

    /// <summary>Nächste Meldung; nach einem Überlauf zuerst der Rest des Puffers, dann „neu laden“ je betroffenem Thema.</summary>
    public bool TryRead(out EventMessage message)
    {
        if (_channel.Reader.TryRead(out message!)) return true;
        foreach (var topic in _lost.Keys)
        {
            if (!_lost.TryRemove(topic, out _)) continue;
            message = EventHub.RefreshMessage(topic);
            return true;
        }
        return false;
    }

    public void Dispose() => Registration?.Dispose();
}

/// <summary>Verbindet die Knoten über LISTEN/NOTIFY von PostgreSQL.</summary>
internal sealed class EventBridge(Dialect dialect, EventHub hub, NodeInfo node, ILogger<EventBridge> log) : BackgroundService
{
    private const int MaxPayload = 7900; // PostgreSQL nimmt höchstens 8000 Byte an
    private static readonly string[] InternalTopics = [Security.SecurityTopics.Rights, Security.SecurityTopics.SessionsEnded];
    private readonly Channel<EventMessage> _outgoing = Channel.CreateBounded<EventMessage>(new BoundedChannelOptions(10_000) { FullMode = BoundedChannelFullMode.DropOldest });

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var postgres = (PostgresDialect)dialect;
        hub.Forward = message => _outgoing.Writer.TryWrite(message);
        await Task.WhenAll(ReceiveAsync(postgres, stoppingToken), SendAsync(postgres, stoppingToken));
    }

    private async Task ReceiveAsync(PostgresDialect postgres, CancellationToken ct)
    {
        var first = true;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var connection = await postgres.Source.OpenConnectionAsync(ct);
                connection.Notification += (_, e) => Received(e.Payload);
                await using (var command = new NpgsqlCommand($"LISTEN {await ChannelAsync(connection, ct)}", connection)) await command.ExecuteNonQueryAsync(ct);
                if (!first) hub.RefreshAll(InternalTopics); // während der Unterbrechung kann etwas verloren gegangen sein
                first = false;
                while (true)
                {
                    if (await connection.WaitAsync(TimeSpan.FromMinutes(1), ct)) continue;
                    await using var ping = new NpgsqlCommand("SELECT 1", connection); // erkennt still abgerissene Verbindungen
                    await ping.ExecuteNonQueryAsync(ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                first = false;
                log.LogWarning("Verbindung für Meldungen zwischen den Knoten ist unterbrochen: {Message}", ex.Message);
                await DelayAsync(TimeSpan.FromSeconds(3), ct);
            }
        }
    }

    private async Task SendAsync(PostgresDialect postgres, CancellationToken ct)
    {
        string? channel = null;
        try
        {
            while (await _outgoing.Reader.WaitToReadAsync(ct))
            {
                var batch = new List<string>();
                while (batch.Count < 200 && _outgoing.Reader.TryRead(out var message)) batch.Add(Payload(message));
                try
                {
                    await using var connection = await postgres.Source.OpenConnectionAsync(ct);
                    channel ??= await ChannelAsync(connection, ct);
                    await using var command = new NpgsqlCommand("SELECT pg_notify($1, p) FROM unnest($2) AS p", connection);
                    command.Parameters.Add(new NpgsqlParameter { Value = channel });
                    command.Parameters.Add(new NpgsqlParameter { Value = batch.ToArray(), NpgsqlDbType = NpgsqlDbType.Array | NpgsqlDbType.Text });
                    await command.ExecuteNonQueryAsync(ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("{Count} Meldungen an andere Knoten gingen verloren: {Message}", batch.Count, ex.Message);
                    await DelayAsync(TimeSpan.FromSeconds(1), ct);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Server wird beendet
        }
    }

    private string Payload(EventMessage message)
    {
        var text = WindfangJson.Write(new Envelope(node.Id, message.Topic, message.Data, message.Scope));
        return System.Text.Encoding.UTF8.GetByteCount(text) <= MaxPayload
            ? text
            : WindfangJson.Write(new Envelope(node.Id, message.Topic, EventHub.RefreshMessage(message.Topic).Data, null));
    }

    private void Received(string payload)
    {
        try
        {
            if (WindfangJson.Read<Envelope>(payload) is { } envelope && envelope.Node != node.Id) hub.Deliver(new EventMessage(envelope.Topic, envelope.Data, envelope.Scope));
        }
        catch (JsonException ex)
        {
            log.LogWarning("Unlesbare Meldung eines anderen Knotens: {Message}", ex.Message);
        }
    }

    /// <summary>Kanalname je Schema, damit sich mehrere Installationen in einer Datenbank nicht stören.</summary>
    private static async Task<string> ChannelAsync(NpgsqlConnection connection, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT 'windfang_' || md5(current_schema())", connection);
        return (string)(await command.ExecuteScalarAsync(ct))!;
    }

    private static async Task DelayAsync(TimeSpan time, CancellationToken ct)
    {
        try
        {
            await Task.Delay(time, ct);
        }
        catch (OperationCanceledException)
        {
            // Aufrufer prüft ct selbst
        }
    }

    private sealed record Envelope(string Node, string Topic, JsonElement Data, EventScope? Scope);
}
