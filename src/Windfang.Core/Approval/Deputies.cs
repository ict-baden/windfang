// SPDX-License-Identifier: MIT
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>Eine Vertretung beim Freigeben: ab <paramref name="StartsAt"/> bis vor <paramref name="EndsAt"/>.</summary>
/// <param name="Id">Kennung.</param>
/// <param name="Person">Wer vertreten wird.</param>
/// <param name="Deputy">Wer vertritt.</param>
/// <param name="StartsAt">Beginn.</param>
/// <param name="EndsAt">Ende.</param>
/// <param name="Active">Gilt gerade.</param>
public sealed record DeputyInfo(string Id, PrincipalRef Person, PrincipalRef Deputy, DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool Active);

/// <summary>Neue Vertretung für sich selbst.</summary>
/// <param name="DeputyId">Wer vertritt.</param>
/// <param name="StartsAt">Beginn; ohne Angabe sofort.</param>
/// <param name="EndsAt">Ende.</param>
public sealed record DeputyInput(string? DeputyId, DateTimeOffset? StartsAt, DateTimeOffset? EndsAt);

/// <summary>
/// Vertretungen. Jeder trägt nur seine eigene ein, und nur, wer selbst freigeben darf: Eine Vertretung lässt sich nicht weiterreichen. Was sie gibt, rechnet das Modul <c>security</c> aus.
/// </summary>
public sealed class DeputyService
{
    /// <summary>Länger vertritt niemand am Stück; danach gehört das Recht in eine Rolle.</summary>
    public const int MaxDays = 366;

    private const int MaxOpen = 50;
    private const int MaxFound = 20;

    private readonly Db _db;
    private readonly IRouteRights _rights;
    private readonly IMailQueue _mails;
    private readonly ISettings _settings;
    private readonly IAuditLog _audit;
    private readonly Clock _clock;

    internal DeputyService(Db db, IRouteRights rights, IMailQueue mails, ISettings settings, IAuditLog audit, Clock clock) => (_db, _rights, _mails, _settings, _audit, _clock) = (db, rights, mails, settings, audit, clock);

    /// <summary>Laufende und kommende Vertretungen, die den Handelnden betreffen: seine eigenen und die, in denen er andere vertritt.</summary>
    public async Task<IReadOnlyList<DeputyInfo>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        var id = Person(access);
        return await _db.ReadAsync(async r => (IReadOnlyList<DeputyInfo>)[.. (await r.QueryAsync<Row>(Select + " WHERE (d.person_id = @id OR d.deputy_id = @id) AND d.ends_at > @now ORDER BY d.starts_at, d.id", new { id, now = _clock.Now })).Select(Map)], ct);
    }

    /// <summary>
    /// Wen der Handelnde einsetzen kann: aktive Personen, die sich auf dieser Seite anmelden dürfen, gesucht nach Namen. Nur Name und Anmeldename, und erst ab zwei Zeichen: Niemand soll hier das
    /// Verzeichnis durchblättern.
    /// </summary>
    public async Task<IReadOnlyList<PrincipalInfo>> CandidatesAsync(IAccess access, string? text, CancellationToken ct = default)
    {
        var id = Approver(access);
        var wanted = NameKey.Of(text);
        if (wanted.Length < 2) return [];
        var pattern = "%" + wanted.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
        return await _db.ReadAsync(async r => (IReadOnlyList<PrincipalInfo>)[.. (await r.QueryAsync<PersonRow>(
            $"""
            SELECT u.id, u.display_name, u.user_name FROM security_users u
            WHERE u.status = 'active' AND u.id <> @id AND (u.display_key LIKE @pattern ESCAPE '\' OR u.name_key LIKE @pattern ESCAPE '\') AND {Sides.Contains(AccountStore.SidesColumn, access.Side!.Value)}
            ORDER BY u.display_key, u.id LIMIT @limit
            """, new { id, pattern, limit = MaxFound })).Select(p => new PrincipalInfo(p.Id, ActorKind.User, p.DisplayName, p.UserName, null, true))], ct);
    }

    /// <summary>Trägt eine Vertretung für den Handelnden selbst ein; sie gilt ab ihrem Beginn sofort, ohne neue Anmeldung.</summary>
    public async Task<DeputyInfo> CreateAsync(IAccess access, DeputyInput input, CancellationToken ct = default)
    {
        var id = Approver(access);
        var now = _clock.Now;
        var start = input.StartsAt is { } wanted && wanted > now ? wanted : now;
        var validation = new Validation();
        if (string.IsNullOrEmpty(input.DeputyId)) validation.Add("deputyId", "common.required");
        else if (input.DeputyId == id) validation.Add("deputyId", "approval.deputy.notYourself");
        if (input.EndsAt is not { } end) validation.Add("endsAt", "common.required");
        else if (end <= now) validation.Add("endsAt", "common.notInFuture");
        else if (end <= start) validation.Add("endsAt", "common.endBeforeStart");
        else if (end - start > TimeSpan.FromDays(MaxDays)) validation.Add("endsAt", "approval.deputy.tooLong", ("max", MaxDays));
        validation.ThrowIfInvalid();
        return await _db.WriteAsync(async tx =>
        {
            var deputy = await tx.FirstAsync<PersonRow>("SELECT u.id, u.display_name, " + AccountStore.SidesColumn + " AS sides FROM security_users u WHERE u.id = @DeputyId AND u.status = 'active'", new { input.DeputyId });
            // Wer sich hier gar nicht anmelden darf, könnte auch nicht vertreten.
            if (deputy is null || !Sides.Read(deputy.Sides).Contains(access.Side!.Value)) throw new Validation().Add("deputyId", "common.unknownReference").ToException();
            if (await tx.ScalarAsync<long>("SELECT COUNT(*) FROM approval_deputies WHERE person_id = @id AND ends_at > @now", new { id, now }) >= MaxOpen) throw new Validation().Add("deputyId", "common.tooMany", ("max", MaxOpen)).ToException();
            var row = new { id = Ids.New(now), person = id, deputy = deputy.Id, start, end = input.EndsAt!.Value, now, by = access.Actor.ToRef().ToColumn() };
            await tx.ExecuteAsync("INSERT INTO approval_deputies (id, person_id, deputy_id, starts_at, ends_at, created_at, created_by) VALUES (@id, @person, @deputy, @start, @end, @now, @by)", row);
            await _rights.ChangedAsync(tx);
            await TellAsync(tx, access, deputy.Id, start, row.end);
            await _audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "deputy.created") { Target = new AuditTarget("user", deputy.Id, deputy.DisplayName), Details = new { start, until = row.end } });
            return new DeputyInfo(row.id, access.Actor.ToRef(), new PrincipalRef(deputy.Id, deputy.DisplayName, ActorKind.User), start, row.end, start <= now);
        }, ct);
    }

    /// <summary>Beendet eine Vertretung sofort; das kann, wer vertreten wird, und wer vertritt.</summary>
    public async Task EndAsync(IAccess access, string deputyId, CancellationToken ct = default)
    {
        var id = Person(access);
        await _db.WriteAsync(async tx =>
        {
            var now = _clock.Now;
            var row = await tx.FirstAsync<Row>(Select + " WHERE d.id = @deputyId AND (d.person_id = @id OR d.deputy_id = @id) AND d.ends_at > @now", new { deputyId, id, now }) ?? throw CommonErrors.NotFound.Error();
            if (row.StartsAt < now) await tx.ExecuteOneAsync("UPDATE approval_deputies SET ends_at = @now WHERE id = @deputyId", new { deputyId, now });
            else await tx.ExecuteOneAsync("DELETE FROM approval_deputies WHERE id = @deputyId", new { deputyId });
            await _rights.ChangedAsync(tx);
            await _audit.AppendAsync(tx, access.Actor, new AuditEntry("approval", "deputy.ended") { Target = new AuditTarget("user", row.DeputyId, row.DeputyName), Details = new { onBehalfOf = row.PersonName } });
        }, ct);
    }

    /// <summary>Die vertretende Person erfährt, von wann bis wann.</summary>
    private async Task TellAsync(DbTx tx, IAccess access, string deputyId, DateTimeOffset from, DateTimeOffset until)
    {
        if (!(await _settings.GetAsync<MailSettings>(tx)).IsConfigured) return;
        await _mails.EnqueueAsync(tx, new MailMessage
        {
            Kind = "deputy", To = [new MailRecipient { UserId = deputyId }], SubjectKey = "approval.mail.deputy.subject", BodyKey = "approval.mail.deputy.body",
            Args = new Dictionary<string, object?> { ["person"] = access.Actor.DisplayName, ["from"] = new { time = Times.Format(from) }, ["until"] = new { time = Times.Format(until) } }, Link = "#/freigeben", LinkSide = access.Side!.Value,
        });
    }

    private const string Select =
        """
        SELECT d.id, d.person_id, p.display_name AS person_name, d.deputy_id, u.display_name AS deputy_name, d.starts_at, d.ends_at
        FROM approval_deputies d JOIN security_users p ON p.id = d.person_id JOIN security_users u ON u.id = d.deputy_id
        """;

    private DeputyInfo Map(Row row) => new(row.Id, new PrincipalRef(row.PersonId, row.PersonName, ActorKind.User), new PrincipalRef(row.DeputyId, row.DeputyName, ActorKind.User), row.StartsAt, row.EndsAt, row.StartsAt <= _clock.Now && _clock.Now < row.EndsAt);

    private static string Person(IAccess access)
    {
        access.RequireSide(Side.Office, Side.Plant);
        return access.Actor is { Kind: ActorKind.User, UserId: { } id } ? id : throw CommonErrors.Forbidden.With(("permission", "route.approve"));
    }

    /// <summary>Hat selbst das Recht freizugeben, nicht nur durch eine Vertretung.</summary>
    private static string Approver(IAccess access)
    {
        var id = Person(access);
        return access.RoutesWith(RouteRight.Approve).Any(route => access.DeputyFor(route).Count == 0) ? id : throw CommonErrors.Forbidden.With(("permission", "route.approve"));
    }

    private sealed class Row
    {
        public string Id { get; set; } = "";
        public string PersonId { get; set; } = "";
        public string PersonName { get; set; } = "";
        public string DeputyId { get; set; } = "";
        public string DeputyName { get; set; } = "";
        public DateTimeOffset StartsAt { get; set; }
        public DateTimeOffset EndsAt { get; set; }
    }

    private sealed class PersonRow
    {
        public string Id { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string UserName { get; set; } = "";
        public string? Sides { get; set; }
    }
}
