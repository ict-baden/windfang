// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using IctBaden.Inspection;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;

namespace Windfang.Core.Demo;

/// <summary>Strecke des Beispielwerks.</summary>
/// <param name="Key">Fester Schlüssel; Name und Zweck stehen unter <c>demo.route.&lt;Key&gt;</c>.</param>
/// <param name="From">Seite, auf der abgegeben wird.</param>
/// <param name="Approval">Wann eine Freigabe nötig ist.</param>
internal sealed record DemoRoute(string Key, Side From, RouteApproval Approval)
{
    public IReadOnlyList<string> Types { get; init; } = [];
    public int MaxMegabytes { get; init; } = 500;
    public int AvailableDays { get; init; } = 14;
    public bool AllowUnchecked { get; init; }
    public bool AllowEmergency { get; init; }

    /// <summary>Rechte der mitgelieferten Rollen nach ihrer festen Kennung.</summary>
    public required IReadOnlyDictionary<string, IReadOnlyList<RouteRight>> Rights { get; init; }
}

/// <summary>
/// Drei Monate im Beispielwerk: vier Strecken und rund sechzig Sendungen, jede zu ihrer Zeit. Alles geht durch die echten Dienste, mit denselben Rechten und Prüfungen wie sonst; die Geschichte
/// stellt nur die Uhr und sagt, wer was tut. Was es dafür nicht im Vertrag der Module gibt, steht als abstrakte Methode darunter.
/// </summary>
internal abstract class PlantStory
{
    private const string Recipes = "recipes", Firmware = "firmware", Documents = "documents", Measurements = "measurements";

    /// <summary>Themen der Unterlagen, Woche für Woche: <c>demo.doc.&lt;thema&gt;</c>.</summary>
    private static readonly string[] Topics = ["maintenance", "manual", "cleaning", "report", "wiring", "training", "safety", "spares", "shifts", "acceptance", "energy", "noise", "calibration"];

    /// <summary>Geräte mit Firmware: Kennung, Datei, Version.</summary>
    private static readonly (string Key, string File, string Version)[] Devices =
        [("controller1", "controller-l1", "4.6.0"), ("drive", "drive-m4", "3.2"), ("panel", "panel-l2", "17.4"), ("scale", "scale-7", "2.11"), ("camera", "camera-l2", "5.0.3"), ("gateway", "gateway-hall2", "1.8"), ("controller1", "controller-l1", "4.6.2")];

    private readonly PriorityQueue<Func<Task>, (DateTimeOffset, int)> _plan = new();
    private readonly Dictionary<string, string> _routes = new(StringComparer.Ordinal);
    private DemoContext _context = null!;
    private CancellationToken _ct;
    private DateTimeOffset _now;
    private int _seed = 100;
    private int _order;

    /// <summary>Legt eine Strecke an und nimmt sie in Betrieb; liefert ihre Kennung.</summary>
    protected abstract Task<string> CreateRouteAsync(DemoContext context, DemoRoute route, CancellationToken ct);

    /// <summary>Prüft alles, was jetzt ansteht, und kehrt danach zurück.</summary>
    protected abstract Task InspectAsync(DemoContext context, CancellationToken ct);

    /// <summary>Entscheidet als dieser Mensch.</summary>
    protected abstract Task DecideAsync(DemoContext context, DecisionKind kind, IAccess access, string shipmentId, string? reason, CancellationToken ct);

    /// <summary>Hält die Fristen ein, wie es der Server jede Viertelstunde tut.</summary>
    protected abstract Task KeepDeadlinesAsync(DemoContext context, CancellationToken ct);

    /// <summary>Erzählt die Geschichte.</summary>
    public async Task SeedAsync(DemoContext context, CancellationToken ct)
    {
        (_context, _ct, _now) = (context, ct, context.Time.Present);
        foreach (var route in Routes()) _routes[route.Key] = await CreateRouteAsync(context, route, ct);
        Everyday();
        Special();
        Today();
        var day = DateTime.MinValue;
        while (_plan.TryDequeue(out var step, out var due))
        {
            ct.ThrowIfCancellationRequested();
            // Nie zurück: Der Systemverlauf ist eine Kette, und während des Anlegens läuft die Uhr weiter
            if (due.Item1 > context.Time.GetUtcNow()) context.Time.TravelTo(due.Item1);
            if (due.Item1.Date != day)
            {
                day = due.Item1.Date;
                await KeepDeadlinesAsync(context, ct);
            }
            await step();
        }
        context.Time.TravelTo(context.Time.Present);
    }

    // ---------- Strecken ----------

    private static IEnumerable<DemoRoute> Routes()
    {
        var usual = RouteRights.Suggested;
        // In der Nacht ist nur der Anlagenfahrer da: An dieser Strecke darf er im Notfall ohne Freigabe holen
        var night = usual.ToDictionary(r => r.Key, r => r.Key == BuiltInRoles.Collector ? [.. r.Value, RouteRight.Emergency] : r.Value, StringComparer.Ordinal);
        yield return new DemoRoute(Recipes, Side.Office, RouteApproval.Always) { Types = ["csv", "json", "xml", "zip"], MaxMegabytes = 50, Rights = usual };
        yield return new DemoRoute(Firmware, Side.Office, RouteApproval.Always) { MaxMegabytes = 2000, AvailableDays = 30, AllowUnchecked = true, AllowEmergency = true, Rights = night };
        yield return new DemoRoute(Documents, Side.Office, RouteApproval.WhenNotice) { Types = ["pdf", "docx", "xlsx", "png", "text"], MaxMegabytes = 200, Rights = usual };
        yield return new DemoRoute(Measurements, Side.Plant, RouteApproval.WhenNotice) { Types = ["csv", "zip"], Rights = usual };
    }

    // ---------- Was jede Woche geschieht ----------

    private void Everyday()
    {
        var (first, last) = (_now.Date - DemoContext.History + TimeSpan.FromDays(1), _now.Date.AddDays(-2));
        var (topic, device) = (0, 0);
        for (var date = first; date <= last; date = date.AddDays(1))
        {
            var day = new DateTimeOffset(date, TimeSpan.Zero);
            var week = WeekOf(date);
            var even = ISOWeek.GetWeekOfYear(date) % 2 == 0;
            switch (date.DayOfWeek)
            {
                case DayOfWeek.Monday:
                    Send(day.AddHours(7.2), Recipes, T("recipes", ("week", week)), T("recipes.purpose", ("week", week)), even ? [Recipe(week)] : [Recipe(week), Parameters(week)], Approved(TimeSpan.FromMinutes(even ? 25 : 48), TimeSpan.FromHours(2)));
                    break;
                case DayOfWeek.Tuesday when even && device < Devices.Length:
                    var (key, file, version) = Devices[device++];
                    Send(day.AddHours(9.5), Firmware, T("fw." + key, ("version", version)), T("fw." + key + ".purpose"), Update(file, version, key), Approved(TimeSpan.FromHours(3), TimeSpan.FromHours(device % 3 == 0 ? 30 : 5), device % 3 == 0 ? PickupForm.Package : PickupForm.Files));
                    break;
                case DayOfWeek.Wednesday when topic < Topics.Length:
                    var name = Topics[topic++];
                    Send(day.AddHours(10.4), Documents, T("doc." + name), T("doc." + name + ".purpose"), [Document(name)], Automatic(TimeSpan.FromHours(topic % 2 == 0 ? 1 : 22)));
                    break;
                case DayOfWeek.Friday:
                    Send(day.AddHours(13.1), Measurements, T("measurements", ("week", week)), T("measurements.purpose"), [Series(week, day)], Automatic(TimeSpan.FromHours(1.5)));
                    break;
            }
        }
    }

    // ---------- Was nicht glattging ----------

    private void Special()
    {
        Send(Ago(60, 11), Recipes, T("expired"), T("expired.purpose"), [Recipe(Week(-53))], async (id, at) =>
        {
            await Task.CompletedTask;
            Approve(id, at.AddHours(1)); // und dann vergisst es jeder
        });
        Send(Ago(38, 13), Firmware, T("locked.old"), T("locked.old.purpose"), [(Local("palletizer-project.zip"), DemoFiles.LockedZip(Ago(38, 12), "palletizer/project.bin", 180_000, Seed()), false)], async (id, at) =>
        {
            await Task.CompletedTask;
            At(at.AddHours(2), async () => await DecideAsync(_context, DecisionKind.Exception, await As(DemoAccounts.Inspector, Side.Plant), id, T("locked.old.reason"), _ct));
            Approve(id, at.AddHours(3), T("locked.old.approval"));
            Collect(id, at.AddHours(6), Side.Plant);
        });
        Send(Ago(27, 15), Firmware, T("threat"), T("threat.purpose"), [(Local("scale-tool-readme.txt"), DemoFiles.Marked(T("threat.text")), false)], Nothing);
        Send(Ago(17, 1).AddMinutes(20), Firmware, T("emergency"), T("emergency.purpose"), Update("cooler-l2", "2.4.1", "cooler"), async (id, at) =>
        {
            await Task.CompletedTask;
            At(at.AddMinutes(12), async () => await DecideAsync(_context, DecisionKind.Emergency, await As(DemoAccounts.Collector, Side.Plant), id, T("emergency.reason"), _ct));
            Collect(id, at.AddMinutes(15), Side.Plant);
            At(at.AddHours(4.1), async () => await DecideAsync(_context, DecisionKind.Acknowledged, await As(DemoAccounts.Approver, Side.Plant), id, T("emergency.acknowledged"), _ct));
        });
        Send(Ago(12, 9), Documents, T("recalled"), T("recalled.purpose"), [Document("shifts")], async (id, at) =>
        {
            await Task.CompletedTask;
            At(at.AddMinutes(9), async () => await _context.Get<IShipments>().RecallAsync(await As(DemoAccounts.Sender, Side.Office), id, T("recalled.reason"), _ct));
        });
        Send(Ago(6, 14), Recipes, T("declined"), T("declined.purpose"), [Recipe(Week(-35))], async (id, at) =>
        {
            await Task.CompletedTask;
            At(at.AddHours(1.3), async () => await DecideAsync(_context, DecisionKind.Declined, await As(DemoAccounts.Approver, Side.Plant), id, T("declined.reason"), _ct));
        });
        Send(Ago(3, 16), Documents, T("wrongType"), T("wrongType.purpose"), [(T("wrongType.file") + ".pdf", DemoFiles.ProgramHeader(), false)], Nothing);
    }

    // ---------- Heute ----------

    private void Today()
    {
        Send(_now.AddHours(-26), Firmware, T("locked"), T("locked.purpose"), [(Local("drive-m4-parameters.zip"), DemoFiles.LockedZip(_now.AddHours(-27), "m4/parameters.bin", 64_000, Seed()), false)], Nothing);
        Send(_now.AddHours(-20), Recipes, T("cleaning"), T("cleaning.purpose"), [("cip-4.xml", DemoFiles.Program(Seed()), false)], async (id, at) =>
        {
            await Task.CompletedTask;
            Approve(id, at.AddHours(1));
        });
        Send(_now.AddHours(-5), Firmware, T("fw.controller2", ("version", "4.7.0")), T("fw.controller2.purpose"), Update("controller-l2", "4.7.0", "controller2"), async (id, at) =>
        {
            await Task.CompletedTask;
            Approve(id, at.AddMinutes(50));
        });
        Send(_now.AddHours(-3), Measurements, T("torque"), T("torque.purpose"), [Series(Local("torque"), _now.AddHours(-12))], Nothing);
        At(_now.AddMinutes(-90), DraftAsync);
        Send(_now.AddMinutes(-70), Recipes, T("sample"), T("sample.purpose"), [(T("file.recipes", ("week", Week(0))) + ".csv", DemoFiles.RecipeWithFormulas(Words("columns.recipe"), Words("products"), Words("ingredients"), Seed()), false)], Nothing);
        Send(_now.AddMinutes(-22), Recipes, T("orange"), T("orange.purpose"), [Recipe(Week(7)), Parameters(Week(7))], Nothing);
        // Steht beim Start noch an: Wer gleich hinsieht, erlebt die Prüfung mit
        Send(_now.AddMinutes(-1), Firmware, T("fw.scanner", ("version", "6.1")), T("fw.scanner.purpose"), Update("label-scanner", "6.1", "scanner"), Nothing, inspect: false);
    }

    /// <summary>Angefangen und unterbrochen: Die zweite Datei ist erst zur Hälfte da.</summary>
    private async Task DraftAsync()
    {
        var access = await As(DemoAccounts.Sender, Side.Office);
        var shipments = _context.Get<IShipments>();
        var draft = await shipments.CreateAsync(access, new ShipmentDraft { RouteId = _routes[Firmware], Subject = T("draft"), Purpose = T("draft.purpose") }, _ct);
        await UploadAsync(access, draft.Id, (T("draft.file") + ".pdf", DemoFiles.Pdf(PdfText("draft"), [PdfText("draft.purpose")]), false));
        var project = DemoFiles.Firmware(64, Seed());
        await UploadAsync(access, draft.Id, ("panel-3-project.hex", project, false), project.Length / 2);
    }

    // ---------- Schritte ----------

    /// <summary>Gibt zu dieser Zeit ab; <paramref name="then"/> plant, was danach geschieht.</summary>
    private void Send(DateTimeOffset at, string route, string subject, string purpose, (string Name, byte[] Content, bool Vendor)[] files, Func<string, DateTimeOffset, Task> then, bool inspect = true) => At(at, async () =>
    {
        var access = await As(DemoAccounts.Sender, route == Measurements ? Side.Plant : Side.Office);
        var shipments = _context.Get<IShipments>();
        var draft = await shipments.CreateAsync(access, new ShipmentDraft { RouteId = _routes[route], Subject = subject, Purpose = purpose }, _ct);
        foreach (var file in files) await UploadAsync(access, draft.Id, file);
        await shipments.SubmitAsync(access, draft.Id, _ct);
        if (inspect) await InspectAsync(_context, _ct);
        await then(draft.Id, at);
    });

    private async Task UploadAsync(IAccess access, string shipmentId, (string Name, byte[] Content, bool Vendor) file, int? only = null)
    {
        var shipments = _context.Get<IShipments>();
        var known = await shipments.AddFileAsync(access, shipmentId, new ShipmentFileInput(file.Name, file.Content.Length, file.Vendor ? Convert.ToHexStringLower(SHA256.HashData(file.Content)) : null), _ct);
        var part = file.Content.AsMemory(0, only ?? file.Content.Length);
        await shipments.AppendAsync(access, shipmentId, known.Position, 0, part, Convert.ToHexStringLower(SHA256.HashData(part.Span)), _ct);
    }

    private static Task Nothing(string shipmentId, DateTimeOffset at) => Task.CompletedTask;

    /// <summary>Freigeben, dann abholen.</summary>
    private Func<string, DateTimeOffset, Task> Approved(TimeSpan decide, TimeSpan collect, PickupForm form = PickupForm.Files) => (id, at) =>
    {
        Approve(id, at + decide);
        Collect(id, at + decide + collect, Side.Plant, form);
        return Task.CompletedTask;
    };

    /// <summary>Liegt ohne Freigabe bereit, sobald nichts auffällt.</summary>
    private Func<string, DateTimeOffset, Task> Automatic(TimeSpan collect) => async (id, at) =>
    {
        var shipment = (await ReadAsync(r => _context.Get<IShipments>().GetAsync(r, id)))!;
        Collect(id, at + collect, shipment.RouteId == _routes[Measurements] ? Side.Office : Side.Plant);
    };

    private void Approve(string id, DateTimeOffset at, string? reason = null) => At(at, async () => await DecideAsync(_context, DecisionKind.Approved, await As(DemoAccounts.Approver, Side.Plant), id, reason, _ct));

    /// <summary>Holt alles ab, wie es die Oberfläche tut: Schein holen, Abholung eintragen, jede Datei ganz lesen.</summary>
    private void Collect(string id, DateTimeOffset at, Side side, PickupForm form = PickupForm.Files) => At(at, async () =>
    {
        var access = await As(DemoAccounts.Collector, side);
        var (gate, vault, pickups) = (_context.Get<IReleaseGate>(), _context.Get<IVault>(), _context.Get<IPickups>());
        var answer = await ReadAsync(r => gate.CheckAsync(r, access, id));
        if (answer.Refusal == ReleaseRefusal.Outdated)
        {
            // Seit der Prüfung gibt es neue Signaturen: erst noch einmal ansehen
            await _context.Get<Db>().WriteAsync(tx => _context.Get<IInspections>().EnqueueAsync(tx, id, InspectionCause.NewSignatures), _ct);
            await InspectAsync(_context, _ct);
            answer = await ReadAsync(r => gate.CheckAsync(r, access, id));
        }
        var ticket = answer.Require();
        var pickup = await _context.Get<Db>().WriteAsync(tx => pickups.BeginAsync(tx, ticket, form), _ct);
        foreach (var file in ticket.Files)
        {
            await using var content = await vault.OpenForPickupAsync(ticket, file.FileId, _ct);
            var buffer = new byte[64 * 1024];
            var offset = 0L;
            for (int read; (read = await content.ReadAsync(offset, buffer, _ct)) > 0;) offset += read;
            await pickups.ServedAsync(pickup, file.FileId, offset, offset == file.Size, _ct);
        }
    });

    private void At(DateTimeOffset at, Func<Task> step) => _plan.Enqueue(step, (at, _order++));

    private Task<T> ReadAsync<T>(Func<DbSession, Task<T>> read) => _context.Get<Db>().ReadAsync(read, _ct);

    private Task<IAccess> As(string account, Side side) => _context.AsAsync(account, side, _ct);

    private DateTimeOffset Ago(int days, double hour) => new DateTimeOffset(_now.Date, TimeSpan.Zero).AddDays(-days).AddHours(hour);

    /// <summary>Kalenderwoche, so viele Tage von heute aus.</summary>
    private string Week(int days) => WeekOf(_now.Date.AddDays(days));

    private static string WeekOf(DateTime date) => ISOWeek.GetWeekOfYear(date).ToString(CultureInfo.InvariantCulture);

    // ---------- Dateien ----------

    private int Seed() => _seed++;

    /// <summary>Name einer Beispieldatei in der Sprache der Demo; die Endung bleibt.</summary>
    private string Local(string name)
    {
        var dot = name.LastIndexOf('.');
        return dot < 0 ? T("name." + name) : T("name." + name[..dot]) + name[dot..];
    }

    private string T(string key, params (string Name, string Value)[] args) => _context.Texts.Get(key, args);

    private string[] Words(string key) => T(key).Split('|');

    private (string, byte[], bool) Recipe(string week) => (T("file.recipes", ("week", week)) + ".csv", DemoFiles.Recipe(Words("columns.recipe"), Words("products"), Words("ingredients"), Seed()), false);

    private (string, byte[], bool) Parameters(string week) => (T("file.parameters", ("week", week)) + ".json", DemoFiles.Parameters(Seed()), false);

    private (string, byte[], bool) Series(string week, DateTimeOffset start) => (T("file.measurements", ("week", week)) + ".zip",
        DemoFiles.Zip(start, [.. Enumerable.Range(1, 3).Select(n => ($"{start.AddDays(n - 3):yyyy-MM-dd}.csv", DemoFiles.Measurements(Words("columns.measurements"), start.AddDays(n - 3), 480, Seed())))]), false);

    private (string, byte[], bool) Document(string topic) => (T("doc." + topic + ".file") + ".pdf", DemoFiles.Pdf(PdfText("doc." + topic), [PdfText("doc." + topic + ".purpose"), "", PdfText("doc.note")]), false);

    /// <summary>Firmware mit der Prüfsumme des Herstellers und seinen Hinweisen dazu.</summary>
    private (string, byte[], bool)[] Update(string file, string version, string key) =>
    [
        ($"{Local(file)}-{version}.hex", DemoFiles.Firmware(24 + Seed() % 40, Seed()), true),
        ($"{Local(file)}-{version}-{T("file.notes")}.pdf", DemoFiles.Pdf(PdfText("fw." + key, ("version", version)), [PdfText("fw." + key + ".purpose"), "", PdfText("doc.note")]), false),
    ];

    /// <summary>Text für ein PDF; die eingebaute Schrift kann kein Chinesisch, dann steht er auf Englisch da.</summary>
    private string PdfText(string key, params (string Name, string Value)[] args)
    {
        var text = T(key, args);
        return DemoFiles.FitsPdf(text) ? text : new DemoTexts(_context.Get<ITexts>(), "en").Get(key, args);
    }
}
