// SPDX-License-Identifier: MIT
using System.Collections.Concurrent;
using System.Text;
using Microsoft.AspNetCore.Http.Features;
using Windfang.Core;
using Windfang.Core.Operations;
using Windfang.Core.Security;
using Windfang.Hosting;

namespace Windfang.Api;

/// <summary>Zeitabstände der Ereignisverbindungen; Tests verkürzen sie.</summary>
internal sealed record EventStreamTimes
{
    /// <summary>Lebenszeichen, wenn nichts geschieht.</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Spätestens so oft wird die Anmeldung nachgeprüft (Ablauf der Sitzung).</summary>
    public TimeSpan Recheck { get; init; } = TimeSpan.FromSeconds(60);
}

/// <summary>
/// Ereignisverbindung (Server-Sent Events). Rechte gelten auch während der Verbindung: Nach einer Änderung an Rechten oder Sitzungen und
/// im Takt meldet sie sich neu an und endet, wenn die Sitzung vorbei ist oder andere Themen erlaubt sind.
/// </summary>
internal sealed class EventStream(
    EventHub hub, RequestAuthentication authentication, RequestMetrics metrics, IHostApplicationLifetime lifetime, Clock clock, EventStreamTimes times)
{
    public const string ContentType = "text/event-stream";
    private const int MaxPerSession = 20;
    private const int MaxTopics = 50;
    private readonly EventHub _hub = hub;
    private readonly RequestAuthentication _authentication = authentication;
    private readonly Clock _clock = clock;
    private readonly EventStreamTimes _times = times;
    private readonly ConcurrentDictionary<string, int> _open = new(StringComparer.Ordinal);

    public async Task RunAsync(HttpContext context, RequestIdentity identity, string? topics)
    {
        var requested = (topics ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.Ordinal).ToList();
        if (requested.Count is 0 or > MaxTopics) throw ListRequest.BadParameter("topics");
        var owner = identity.SessionId ?? identity.Access.Actor.Id!;
        if (_open.AddOrUpdate(owner, 1, (_, count) => count + 1) > MaxPerSession)
        {
            Leave(owner);
            throw OperationsErrors.TooManyStreams.With(("max", MaxPerSession));
        }
        metrics.StreamOpened();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
            await new Connection(this, context, (Access)identity.Access, requested).RunAsync(stop.Token);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Browser hat die Verbindung geschlossen
        }
        finally
        {
            metrics.StreamClosed();
            Leave(owner);
        }
    }

    private void Leave(string owner)
    {
        while (_open.TryGetValue(owner, out var count))
        {
            if (count <= 1 ? _open.TryRemove(new KeyValuePair<string, int>(owner, count)) : _open.TryUpdate(owner, count - 1, count)) return;
        }
    }

    private HashSet<string> Allowed(Access access, IEnumerable<string> requested) =>
        [.. requested.Where(t => _hub.Topics.TryGetValue(t, out var topic) && (topic.Permission is null || access.Has(topic.Permission)))];

    private sealed class Connection(EventStream owner, HttpContext context, Access access, IReadOnlyList<string> requested)
    {
        private Access _access = access;

        public async Task RunAsync(CancellationToken ct)
        {
            var response = context.Response;
            response.ContentType = ContentType;
            response.Headers.CacheControl = "no-cache, no-transform";
            response.Headers["X-Accel-Buffering"] = "no"; // sonst hält nginx die Meldungen zurück
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            var allowed = owner.Allowed(_access, requested);
            // Erst anhören, dann prüfen: Eine Änderung zwischen Anmeldung und Abonnement ginge sonst verloren.
            using var subscription = owner._hub.Subscribe(allowed.Concat([SecurityTopics.Rights, SecurityTopics.SessionsEnded]).ToHashSet(StringComparer.Ordinal));
            var checkedAt = owner._clock.Now;
            if (!await StillValidAsync(allowed)) return;
            await SendAsync("ready", WindfangJson.Write(new { topics = requested.Where(allowed.Contains), denied = requested.Where(t => !allowed.Contains(t)) }));

            while (true)
            {
                bool any;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(owner._times.KeepAlive);
                    try
                    {
                        any = await subscription.WaitAsync(wait.Token);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        any = false;
                    }
                    catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                    {
                        await EndAsync("shutdown");
                        return;
                    }
                }
                if (!any) await WriteAsync(": \n\n");

                var recheck = owner._clock.Now - checkedAt >= owner._times.Recheck;
                var messages = new List<EventMessage>();
                while (messages.Count < 500 && subscription.TryRead(out var message))
                {
                    if (message.Topic == SecurityTopics.Rights) recheck = true;
                    else if (message.Topic == SecurityTopics.SessionsEnded) recheck |= !message.Data.TryGetProperty("userId", out var user) || user.GetString() == _access.Actor.UserId;
                    else messages.Add(message);
                }
                if (recheck)
                {
                    checkedAt = owner._clock.Now;
                    if (!await StillValidAsync(allowed)) return;
                }
                foreach (var message in messages.Where(m => m.Scope?.Allows(_access) != false)) await SendAsync(message.Topic, message.Data.GetRawText());
            }
        }

        /// <summary>Meldet sich erneut an; beendet die Verbindung, wenn die Sitzung vorbei ist oder nun andere Themen erlaubt sind.</summary>
        private async Task<bool> StillValidAsync(HashSet<string> allowed)
        {
            SignedIn? signedIn;
            try
            {
                signedIn = await owner._authentication.CheckAsync(context, background: true, context.RequestAborted, recheck: true);
            }
            catch (ApiException ex) when (ex.Status == 429)
            {
                return true; // Zu viele Versuche von dieser Adresse sagen nichts über diese Anmeldung; die nächste Prüfung kommt bestimmt.
            }
            catch (ApiException ex) when (ex.Status == 401)
            {
                signedIn = null;
            }
            if (signedIn is null || signedIn.PasswordChangeRequired)
            {
                await EndAsync("session");
                return false;
            }
            var before = _access;
            _access = signedIn.Access;
            if (SameRights(before, _access)) return true;
            if (allowed.Contains(SecurityTopics.Me)) await SendAsync(SecurityTopics.Me, """{"change":"rights"}""");
            if (owner.Allowed(_access, requested).SetEquals(allowed)) return true;
            await EndAsync("rights");
            return false;
        }

        private static bool SameRights(Access one, Access two) =>
            ReferenceEquals(one.Rights, two.Rights)
            || (one.RoleIds.SequenceEqual(two.RoleIds) && one.GroupIds.SequenceEqual(two.GroupIds) && one.Rights.Missing(two.Rights).Count == 0 && two.Rights.Missing(one.Rights).Count == 0);

        private Task EndAsync(string reason) => SendAsync("end", WindfangJson.Write(new { reason }));

        private Task SendAsync(string name, string data) => WriteAsync($"event: {name}\ndata: {data}\n\n");

        private async Task WriteAsync(string text)
        {
            await context.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(text), context.RequestAborted);
            await context.Response.Body.FlushAsync(context.RequestAborted);
        }
    }
}
