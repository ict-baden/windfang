// SPDX-License-Identifier: MIT
using Microsoft.Extensions.Logging;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Security;

namespace Windfang.Core.Operations;

/// <summary>Mitteilung des Verwalters an alle.</summary>
public sealed record Announcement
{
    /// <summary>Kennung.</summary>
    public required string Id { get; init; }

    /// <summary>Text ohne Formatierung.</summary>
    public required string Text { get; init; }

    /// <summary>Schweregrad.</summary>
    public required NoticeSeverity Severity { get; init; }

    /// <summary>Sichtbar ab.</summary>
    public DateTimeOffset? StartsAt { get; init; }

    /// <summary>Sichtbar bis.</summary>
    public DateTimeOffset? EndsAt { get; init; }

    /// <summary>Zurzeit sichtbar.</summary>
    public required bool Active { get; init; }

    /// <summary>Angelegt.</summary>
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Angelegt von.</summary>
    public PrincipalRef? CreatedBy { get; init; }

    /// <summary>Fassung.</summary>
    public required int Version { get; init; }
}

/// <summary>Neue oder geänderte Mitteilung.</summary>
public sealed record AnnouncementInput
{
    /// <summary>Text.</summary>
    public Optional<string> Text { get; init; }

    /// <summary>Schweregrad.</summary>
    public Optional<NoticeSeverity> Severity { get; init; }

    /// <summary>Sichtbar ab.</summary>
    public Optional<DateTimeOffset?> StartsAt { get; init; }

    /// <summary>Sichtbar bis.</summary>
    public Optional<DateTimeOffset?> EndsAt { get; init; }

    /// <summary>Fassung beim Ändern (oder Kopf <c>If-Match</c>).</summary>
    public int? Version { get; init; }
}

/// <summary>Sammelt Hinweise aller Quellen und verwaltet Mitteilungen.</summary>
internal sealed class NoticeService(Db db, IAuditLog audit, IEventHub events, Clock clock, IEnumerable<INoticeSource> sources, ILogger<NoticeService> log)
{
    private const int MaxText = 1000;

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct = default)
    {
        var notices = await CollectAsync(context, ct);
        if (context.Access.Actor.Id is { } id)
        {
            var dismissed = (await db.ReadAsync(r => r.QueryAsync<string>("SELECT notice_id FROM notice_dismissals WHERE user_id = @id", new { id }), ct)).ToHashSet(StringComparer.Ordinal);
            notices = [.. notices.Where(n => !n.Dismissible || !dismissed.Contains(n.Id))];
        }
        return [.. notices.OrderByDescending(n => n.Severity).ThenByDescending(n => n.Since)];
    }

    public async Task DismissAsync(NoticeContext context, string noticeId, CancellationToken ct = default)
    {
        var id = context.Access.Actor.Id ?? throw SecurityErrors.SignInRequired.Error();
        var notice = (await CollectAsync(context, ct)).FirstOrDefault(n => n.Id == noticeId) ?? throw CommonErrors.NotFound.Error();
        if (!notice.Dismissible) throw OperationsErrors.NoticeNotDismissible.Error();
        // Eigene Ansicht, keine Änderung am Server: kein Eintrag im Systemverlauf.
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync("INSERT INTO notice_dismissals (user_id, notice_id, dismissed_at) VALUES (@id, @noticeId, @now) ON CONFLICT (user_id, notice_id) DO NOTHING", new { id, noticeId, now = clock.UnixMs });
            events.PublishAfter(tx, "notices", new { refresh = true }, new EventScope { PrincipalId = id });
        }, ct);
    }

    public async Task<IReadOnlyList<Announcement>> ListAsync(IAccess access, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsNotices);
        return [.. (await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM announcements ORDER BY created_at DESC, id"), ct)).Select(Map)];
    }

    public async Task<Announcement> CreateAsync(IAccess access, AnnouncementInput input, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsNotices);
        var row = Apply(new Row { Id = Ids.New(), Severity = EnumText.Of(NoticeSeverity.Info), CreatedAt = clock.Now, CreatedBy = access.Actor.ToRef().ToColumn(), Version = 1 }, input, clock.Now);
        await db.WriteAsync(async tx =>
        {
            await tx.ExecuteAsync(
                """
                INSERT INTO announcements (id, text, severity, starts_at, ends_at, created_at, created_by, updated_at, updated_by, version)
                VALUES (@Id, @Text, @Severity, @StartsAt, @EndsAt, @CreatedAt, @CreatedBy, @CreatedAt, @CreatedBy, 1)
                """, row);
            await AuditAsync(tx, access, "announcement.created", row, new AuditChanges().Add("text", null, row.Text).Add("severity", null, row.Severity));
        }, ct);
        return Map(row);
    }

    public async Task<Announcement> UpdateAsync(IAccess access, string id, AnnouncementInput input, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsNotices);
        return await db.WriteAsync(async tx =>
        {
            var old = await FindAsync(tx, id, version);
            var row = Apply(old, input, clock.Now);
            var changes = new AuditChanges().Add("text", old.Text, row.Text).Add("severity", old.Severity, row.Severity).Add("startsAt", old.StartsAt, row.StartsAt).Add("endsAt", old.EndsAt, row.EndsAt);
            if (!changes.Any) return Map(old);
            await tx.ExecuteOneAsync(
                "UPDATE announcements SET text = @Text, severity = @Severity, starts_at = @StartsAt, ends_at = @EndsAt, updated_at = @now, updated_by = @by, version = version + 1 WHERE id = @Id AND version = @version",
                new { row.Text, row.Severity, row.StartsAt, row.EndsAt, row.Id, now = clock.UnixMs, by = access.Actor.ToRef().ToColumn(), version });
            await AuditAsync(tx, access, "announcement.updated", row, changes);
            return Map(row with { Version = version + 1 });
        }, ct);
    }

    public async Task DeleteAsync(IAccess access, string id, int version, CancellationToken ct = default)
    {
        access.Require(Permissions.OperationsNotices);
        await db.WriteAsync(async tx =>
        {
            var row = await FindAsync(tx, id, version);
            await tx.ExecuteOneAsync("DELETE FROM announcements WHERE id = @id AND version = @version", new { id, version });
            await AuditAsync(tx, access, "announcement.deleted", row, new AuditChanges());
        }, ct);
    }

    private static async Task<Row> FindAsync(DbTx tx, string id, int version)
    {
        var row = await tx.FirstAsync<Row>("SELECT * FROM announcements WHERE id = @id", new { id }) ?? throw CommonErrors.NotFound.Error();
        return row.Version == version ? row : throw CommonErrors.Changed.With(("version", row.Version));
    }

    private async Task AuditAsync(DbTx tx, IAccess access, string action, Row row, AuditChanges changes)
    {
        var name = row.Text.Length > 80 ? row.Text[..80] + "…" : row.Text;
        await audit.AppendAsync(tx, access.Actor, new AuditEntry("operations", action) { Target = new AuditTarget("announcement", row.Id, name), Changes = changes.Items });
        events.PublishAfter(tx, "notices", new { refresh = true });
    }

    private async Task<IReadOnlyList<Notice>> CollectAsync(NoticeContext context, CancellationToken ct)
    {
        var notices = new List<Notice>();
        foreach (var source in sources)
        {
            try
            {
                notices.AddRange(await source.GetAsync(context, ct));
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !db.IsUnavailable(ex))
            {
                log.LogError(ex, "Hinweise von {Source} sind nicht lesbar.", source.GetType().Name);
            }
        }
        var now = clock.UnixMs;
        var rows = await db.ReadAsync(r => r.QueryAsync<Row>("SELECT * FROM announcements WHERE COALESCE(starts_at, 0) <= @now AND (ends_at IS NULL OR ends_at > @now)", new { now }), ct);
        // Fassung in der Kennung: Eine geänderte Mitteilung erscheint auch denen wieder, die sie ausgeblendet hatten.
        notices.AddRange(rows.Select(r => new Notice($"announcement.{r.Id}.{r.Version}", EnumText.Parse<NoticeSeverity>(r.Severity), null) { Text = r.Text, Since = r.StartsAt ?? r.CreatedAt }));
        return notices;
    }

    private static Row Apply(Row row, AnnouncementInput input, DateTimeOffset now)
    {
        var validation = new Validation();
        validation.Required("text", input.Text.Or(row.Text), MaxText);
        var next = row with
        {
            Text = input.Text.Or(row.Text)?.Trim() ?? "",
            Severity = input.Severity.HasValue ? EnumText.Of(input.Severity.Value) : row.Severity,
            StartsAt = input.StartsAt.Or(row.StartsAt),
            EndsAt = input.EndsAt.Or(row.EndsAt),
        };
        if (next.StartsAt is { } start && next.EndsAt is { } end && end <= start) validation.Add("endsAt", "common.endBeforeStart");
        else if (next.EndsAt != row.EndsAt && next.EndsAt <= now) validation.Add("endsAt", "common.notInFuture");
        validation.ThrowIfInvalid();
        return next;
    }

    private Announcement Map(Row row) => new()
    {
        Id = row.Id,
        Text = row.Text,
        Severity = EnumText.Parse<NoticeSeverity>(row.Severity),
        StartsAt = row.StartsAt,
        EndsAt = row.EndsAt,
        Active = (row.StartsAt is null || row.StartsAt <= clock.Now) && (row.EndsAt is null || row.EndsAt > clock.Now),
        CreatedAt = row.CreatedAt,
        CreatedBy = PrincipalRef.FromColumn(row.CreatedBy),
        Version = row.Version,
    };

    private sealed record Row
    {
        public string Id { get; set; } = "";
        public string Text { get; set; } = "";
        public string Severity { get; set; } = "";
        public DateTimeOffset? StartsAt { get; set; }
        public DateTimeOffset? EndsAt { get; set; }
        public DateTimeOffset CreatedAt { get; set; }
        public string? CreatedBy { get; set; }
        public int Version { get; set; }
    }
}

/// <summary>Vergisst Ausblendungen nach einem halben Jahr; dann erscheint ein immer noch gültiger Hinweis wieder.</summary>
internal sealed class NoticeCleanupTask(Db db, Clock clock) : IScheduledTask
{
    public string Name => "operations.notices.cleanup";

    public TimeSpan Interval => TimeSpan.FromDays(1);

    public Task RunAsync(CancellationToken ct) =>
        db.WriteAsync(tx => tx.ExecuteAsync("DELETE FROM notice_dismissals WHERE dismissed_at < @old", new { old = clock.Now.AddDays(-180) }), ct);
}

/// <summary>Hinweise des Fundaments: unverschlüsselter Zugriff, Rechte am Datenordner, wenig Platz, gescheiterte Aufgaben, unlesbare Geheimnisse, Demobetrieb.</summary>
internal sealed class FoundationNotices(Db db, WindfangOptions options, DataFolder folder, SettingsService settings, ISecretProtector secrets, IEnumerable<SecretColumn> columns) : INoticeSource
{
    private const long LowBytes = 2L * 1024 * 1024 * 1024;
    private const long CriticalBytes = 256L * 1024 * 1024;
    private bool? _foldsUnicode;

    public async Task<IReadOnlyList<Notice>> GetAsync(NoticeContext context, CancellationToken ct)
    {
        var notices = new List<Notice>();
        if (options.Demo) notices.Add(new Notice("demo", NoticeSeverity.Info, "operations.notice.demo"));
        if (context.InsecureTransport) notices.Add(new Notice("transport.insecure", NoticeSeverity.Critical, "operations.notice.insecure"));
        if (context.Access.Has(Permissions.OperationsSystem))
        {
            var access = folder.Access;
            if (access.Open.Count > 0) notices.Add(new Notice("folder.open", NoticeSeverity.Critical, "operations.notice.folderOpen") { Args = Args(("folder", folder.Root), ("groups", string.Join(", ", access.Open))) });
            else if (access.ForeignOwner) notices.Add(new Notice("folder.owner", NoticeSeverity.Warning, "operations.notice.folderOwner") { Args = Args(("folder", folder.Root)) });
            if (access.Accounts.Count > 0) notices.Add(new Notice("folder.accounts", NoticeSeverity.Warning, "operations.notice.folderAccounts") { Args = Args(("folder", folder.Root), ("accounts", string.Join(", ", access.Accounts))) });
            _foldsUnicode ??= await db.ReadAsync(r => r.Dialect.FoldsUnicodeAsync(r), ct); // ändert sich im Betrieb nicht
            if (_foldsUnicode == false) notices.Add(new Notice("database.collation", NoticeSeverity.Warning, "operations.notice.collation"));
        }
        if (context.Access.Has(Permissions.OperationsSystem) && FreeBytes(folder.Root) is { } free && free < LowBytes)
        {
            notices.Add(new Notice("disk.low", free < CriticalBytes ? NoticeSeverity.Critical : NoticeSeverity.Warning, "operations.notice.diskLow") { Args = Args(("megabytes", free / 1024 / 1024)) });
        }
        if (context.Access.Has(Permissions.OperationsTasks))
        {
            var failed = await db.ReadAsync(r => r.QueryAsync<FailedTask>("SELECT name, last_finished_at FROM scheduled_tasks WHERE last_success = 0 ORDER BY name"), ct);
            notices.AddRange(failed.Select(f => new Notice($"task.failed.{f.Name}", NoticeSeverity.Warning, "operations.notice.taskFailed")
            {
                Args = Args(("task", f.Name)),
                Since = f.LastFinishedAt,
                Link = "#/verwaltung/aufgaben",
            }));
        }
        if (context.Access.Has(Permissions.OperationsSettings))
        {
            var unreadable = await UnreadableAsync(ct);
            if (unreadable.Count > 0) notices.Add(new Notice("secrets.unreadable", NoticeSeverity.Critical, "operations.notice.secretsUnreadable") { Args = Args(("places", string.Join(", ", unreadable))) });
        }
        return notices;
    }

    /// <summary>Freier Platz am Datenordner; <c>null</c>, wenn das Betriebssystem ihn nicht nennt (Netzlaufwerke).</summary>
    public static long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(path).AvailableFreeSpace;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Orte mit Geheimnissen, die mit einem anderen Hauptschlüssel verschlüsselt sind.</summary>
    private async Task<IReadOnlyList<string>> UnreadableAsync(CancellationToken ct)
    {
        var places = new List<string>(await settings.UnreadableSecretsAsync(ct));
        foreach (var column in columns)
        {
            var ciphers = await db.ReadAsync(r => r.QueryAsync<string>($"SELECT DISTINCT {column.Column} FROM {column.Table} WHERE {column.Column} IS NOT NULL"), ct);
            if (ciphers.Any(c => !secrets.IsCurrent(c))) places.Add(column.Table);
        }
        return places;
    }

    private static Dictionary<string, object?> Args(params (string Name, object? Value)[] args) => args.ToDictionary(a => a.Name, a => a.Value);

    private sealed class FailedTask
    {
        public string Name { get; set; } = "";
        public DateTimeOffset? LastFinishedAt { get; set; }
    }
}

/// <summary>Spalte mit Werten aus <see cref="ISecretProtector.Protect"/>. Anmelden mit <c>services.AddSecretColumn("security_providers", "secret")</c>.</summary>
public sealed record SecretColumn(string Table, string Column);
