// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.RegularExpressions;
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Data;
using Windfang.Core.Inspection;
using Windfang.Core.Package;
using Windfang.Core.Reports;
using Windfang.Core.Security;
using Windfang.Core.Shipments;
using Windfang.Core.Vault;
using Windfang.Hosting;
using Windfang.Tests.Fakes;

namespace Windfang.Tests.Hosting;

/// <summary>Was zwischen den Modulen gilt, und dass die Nachbauten sich daran halten.</summary>
public sealed partial class ContractTests
{
    [Fact]
    public void Every_module_exists_in_its_order()
    {
        Assert.Equal(["data", "security", "audit", "operations", "routes", "vault", "shipments", "inspection", "approval", "package", "reports"], ServerHost.Modules.Modules.Select(m => m.Name).Where(n => n != "demo"));
        // package_identity und Verweise auf Rollen brauchen, was vorher entsteht
        Assert.Equal(ServerHost.Modules.Migrations.Select(m => m.Module), ServerHost.Modules.Migrations.OrderBy(m => ModuleCatalog.Order.ToList().IndexOf(m.Module)).Select(m => m.Module));
    }

    /// <summary>Der Konstruktor ist intern, aber intern ist das ganze Programm. Deshalb sieht dieser Test in den Quelltext.</summary>
    [Fact]
    public void Only_the_release_gate_issues_tickets_and_only_the_inspection_reads_unreleased_content()
    {
        var source = Path.Combine(RepositoryFolder(), "src");
        var files = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .Select(f => (Name: Path.GetRelativePath(source, f).Replace('\\', '/'), Text: File.ReadAllText(f))).ToList();
        Assert.True(files.Count > 100);
        Assert.Empty(files.Where(f => NewTicket().IsMatch(f.Text) && !f.Name.StartsWith("Windfang.Core/Approval/", StringComparison.Ordinal)).Select(f => f.Name));
        Assert.Empty(files.Where(f => f.Text.Contains("OpenForInspectionAsync(", StringComparison.Ordinal) && !f.Name.StartsWith("Windfang.Core/Inspection/", StringComparison.Ordinal) && !f.Name.StartsWith("Windfang.Core/Vault/", StringComparison.Ordinal)).Select(f => f.Name));
        Assert.Empty(files.Where(f => f.Text.Contains("ExtractToDirectory", StringComparison.Ordinal) || f.Text.Contains("WriteToDirectory", StringComparison.Ordinal)).Select(f => f.Name));
        // Den Zustand ändert nur IShipmentFlow.
        Assert.Empty(files.Where(f => StateChange().IsMatch(f.Text) && !f.Name.StartsWith("Windfang.Core/Shipments/", StringComparison.Ordinal)).Select(f => f.Name));
    }

    [Fact]
    public void Transitions_never_lead_past_inspection_and_approval()
    {
        var states = Enum.GetValues<ShipmentState>();
        Assert.Equal([ShipmentState.AwaitingApproval], states.Where(s => ShipmentTransitions.Allows(s, ShipmentState.Available)));
        Assert.Equal([ShipmentState.Available], states.Where(s => ShipmentTransitions.Allows(s, ShipmentState.Collected)));
        Assert.Equal([ShipmentState.Checking, ShipmentState.Held, ShipmentState.Available], states.Where(s => ShipmentTransitions.Allows(s, ShipmentState.AwaitingApproval)));
        Assert.Equal([ShipmentState.Checking], ShipmentTransitions.After(ShipmentState.Rejected)); // was gesperrt ist, kommt nur über eine neue Prüfung weiter
        Assert.Equal([ShipmentState.Checking], ShipmentTransitions.After(ShipmentState.Draft));
        foreach (var end in new[] { ShipmentState.Declined, ShipmentState.Expired, ShipmentState.Recalled }) Assert.Empty(ShipmentTransitions.After(end));
        Assert.All(states, s => Assert.False(ShipmentTransitions.Allows(s, s)));
    }

    [Fact]
    public void The_manifest_covers_everything_a_decision_is_about()
    {
        var shipment = new ShipmentInfo { Id = "1", Number = "W-1", RouteId = "r", Sender = new PrincipalRef("u", "Lena", ActorKind.User), Subject = "S", Purpose = "Z", State = ShipmentState.Draft, StateSince = default, Version = 1 };
        var files = new List<ShipmentFileInfo>
        {
            new() { Id = "a", ShipmentId = "1", Position = 1, BlobId = "x", Name = "a.csv", Size = 1, Sha256 = "aa" }, new() { Id = "b", ShipmentId = "1", Position = 2, BlobId = "y", Name = "b.csv", Size = 2, Sha256 = "bb" },
        };
        Assert.Equal("""{"format":1,"route":"r","sender":"user:u","subject":"S","purpose":"Z","files":[{"name":"a.csv","size":1,"sha256":"aa"},{"name":"b.csv","size":2,"sha256":"bb"}]}""", Encoding.UTF8.GetString(ShipmentManifest.Bytes(shipment, files)));
        var usual = ShipmentManifest.Sha256(shipment, files);
        Assert.Equal(usual, ShipmentManifest.Sha256(shipment with { State = ShipmentState.Available, Version = 9 }, [files[1], files[0]]));
        foreach (var other in new[] { shipment with { RouteId = "q" }, shipment with { Sender = new PrincipalRef("v", "Lena", ActorKind.User) }, shipment with { Subject = "T" }, shipment with { Purpose = "Y" } }) Assert.NotEqual(usual, ShipmentManifest.Sha256(other, files));
        foreach (var other in new[] { files[0] with { Name = "c" }, files[0] with { Size = 3 }, files[0] with { Sha256 = "cc" } }) Assert.NotEqual(usual, ShipmentManifest.Sha256(shipment, [other, files[1]]));
        Assert.Throws<InvalidOperationException>(() => ShipmentManifest.Sha256(shipment, [files[0] with { Sha256 = null }]));
    }

    [DbTheory]
    public async Task A_shipment_travels_through_the_replicas_from_office_to_plant(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind, services: s => s.AddFakeModules());
        var route = await server.Get<FakeRoutes>().AddAsync(server);
        async Task<IAccess> PersonAsync(string role, Side side) => (await server.Get<IAccessFactory>().ForUserAsync((await server.CreatePersonAsync(role + side, [side], await server.BuiltInRoleAsync(role))).Id, side))!;
        var (sender, approver, collector) = (await PersonAsync(BuiltInRoles.Sender, Side.Office), await PersonAsync(BuiltInRoles.Approver, Side.Plant), await PersonAsync(BuiltInRoles.Collector, Side.Plant));
        var (shipments, gate) = (server.Get<IShipments>(), server.Get<IReleaseGate>());
        Task<ReleaseResult> CheckAsync(IAccess access, string id) => server.Db.ReadAsync(r => gate.CheckAsync(r, access, id));

        await shipments.CreateAsync(collector, new ShipmentDraft { RouteId = route.Id, Subject = "x", Purpose = "y" }).Throws(CommonErrors.Forbidden);
        var draft = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = route.Id, Subject = "Rezept 12", Purpose = "Neue Sorte" });
        await shipments.SubmitAsync(sender, draft.Id).Throws(ShipmentsErrors.Empty);
        var content = Encoding.UTF8.GetBytes("Menge;Zutat\n5;Hefe\n");
        var file = await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput("rezept.csv", content.Length));
        await shipments.AppendAsync(sender, draft.Id, 1, 0, content.AsMemory(0, 5), FakeVault.Sha(content.AsSpan(0, 5)));
        await shipments.SubmitAsync(sender, draft.Id).Throws(ShipmentsErrors.UploadPending);
        var mismatch = await shipments.AppendAsync(sender, draft.Id, 1, 0, content, FakeVault.Sha(content)).Throws(VaultErrors.OffsetMismatch);
        Assert.Equal(5L, mismatch.Args["expected"]);
        await shipments.AppendAsync(sender, draft.Id, 1, 5, content.AsMemory(5), FakeVault.Sha(content.AsSpan(5)));
        var sent = await shipments.SubmitAsync(sender, draft.Id);
        Assert.Equal(ShipmentState.AwaitingApproval, sent.State);
        await shipments.AddFileAsync(sender, draft.Id, new ShipmentFileInput("spaet.csv", 1)).Throws(ShipmentsErrors.Frozen);

        Assert.Equal(ReleaseRefusal.NotAvailable, (await CheckAsync(collector, sent.Id)).Refusal);
        await server.Get<FakeApprovals>().ApproveAsync(sent.Id, approver.Actor);
        Assert.Equal(ReleaseRefusal.NotFound, (await CheckAsync(sender, sent.Id)).Refusal);
        Assert.Equal(ReleaseRefusal.NotFound, (await CheckAsync((await server.Get<IAccessFactory>().ForUserAsync(server.AdminId, Side.Management))!, sent.Id)).Refusal);
        Assert.Equal(ReleaseRefusal.NotFound, (await CheckAsync(server.System, sent.Id)).Refusal);
        server.Get<FakeInspections>().Current = false;
        Assert.Equal(ApprovalErrors.Reinspecting.Code, Assert.Throws<ApiException>(() => CheckAsync(collector, sent.Id).Result.Require()).Code);
        server.Get<FakeInspections>().Current = true;

        var ticket = (await CheckAsync(collector, sent.Id)).Require();
        await using (var stored = await server.Get<IVault>().OpenForPickupAsync(ticket, file.Id))
        {
            var read = new byte[stored.Length];
            Assert.Equal(content.Length, await stored.ReadAsync(0, read, default));
            Assert.Equal(content, read);
        }
        await server.Get<IVault>().OpenForPickupAsync(ticket, "andere").Throws(ApprovalErrors.NotReleased);
        using var package = new MemoryStream();
        await server.Get<IPackages>().WriteAsync(ticket, package);
        Assert.Equal(package.Length, await server.Get<IPackages>().SizeAsync(ticket));
        var pickup = await server.Db.WriteAsync(tx => server.Get<IPickups>().BeginAsync(tx, ticket, PickupForm.Files));
        await server.Get<IPickups>().ServedAsync(pickup, file.Id, content.Length, complete: true);
        await server.Get<IPickups>().ConfirmAsync(collector, pickup, file.Id, "falsch").Throws(ShipmentsErrors.ConfirmMismatch);
        await server.Get<IPickups>().ConfirmAsync(collector, pickup, file.Id, ticket.Files[0].Sha256);
        server.Time.Advance(ReleaseTicket.Validity);
        await server.Get<IVault>().OpenForPickupAsync(ticket, file.Id).Throws(ApprovalErrors.NotReleased); // der Schein ist abgelaufen

        var evidence = await server.Get<IEvidence>().ShipmentAsync(approver, sent.Id);
        Assert.Equal((ShipmentState.Collected, 1, DecisionKind.Approved), (evidence.Shipment.State, evidence.Pickups.Single().Confirmed, evidence.Decisions.Single().Kind));
        Assert.Equal(["checking", "awaitingApproval", "available", "collected"], evidence.Events.Select(e => e.Kind));

        // Ein Fund kommt nie weiter, und was der Scanner nicht prüfen konnte, wartet.
        var inspections = server.Get<FakeInspections>();
        async Task<ShipmentInfo> SendAsync()
        {
            var next = await shipments.CreateAsync(sender, new ShipmentDraft { RouteId = route.Id, Subject = "x", Purpose = "y" });
            await shipments.AddFileAsync(sender, next.Id, new ShipmentFileInput("x.csv", content.Length));
            await shipments.AppendAsync(sender, next.Id, 1, 0, content, FakeVault.Sha(content));
            return await shipments.SubmitAsync(sender, next.Id);
        }
        inspections.Judge = _ => Verdict.Blocked;
        Assert.Equal(ShipmentState.Rejected, (await SendAsync()).State);
        inspections.ScannerMissing = true;
        Assert.Equal((ShipmentState.Held, HoldKind.Technical), (await SendAsync()) is var held ? (held.State, held.StateReason!.Hold!.Value) : default);
        (inspections.Judge, inspections.ScannerMissing) = (_ => Verdict.Allowed, false);
        server.Get<FakeRoutes>().Change(route.Id, r => r with { Approval = Core.Routes.RouteApproval.WhenNotice });
        Assert.Equal(ShipmentState.Available, (await SendAsync()).State);
    }

    private static string RepositoryFolder()
    {
        var folder = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(folder, "Windfang.slnx"))) folder = Path.GetDirectoryName(folder.TrimEnd(Path.DirectorySeparatorChar))!;
        return folder;
    }

    [GeneratedRegex(@"new\s+ReleaseTicket\s*\(")]
    private static partial Regex NewTicket();

    [GeneratedRegex(@"UPDATE\s+shipments\s+SET[^""]*\bstate\s*=", RegexOptions.IgnoreCase)]
    private static partial Regex StateChange();
}
