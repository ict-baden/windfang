// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using Windfang.Core;
using Windfang.Core.Approval;
using Windfang.Core.Inspection;
using Windfang.Core.Routes;
using Windfang.Core.Security;
using Windfang.Core.Shipments;

namespace Windfang.Tests.Approval;

/// <summary>Die Regeln der Entscheidungen über alle Zustände, Rechte und Personen, ohne Server (Abnahme 7).</summary>
public sealed class DecisionRulesTests
{
    private static readonly RouteInfo Route = new() { Id = "r", Name = "Rezepte", From = Side.Office, To = Side.Plant, State = RouteState.Active, AllowUnchecked = true, EmergencyAllowed = true };
    private static readonly PrincipalRef Lena = new("lena", "Lena", ActorKind.User), Frank = new("frank", "Frank", ActorKind.User), Greta = new("greta", "Greta", ActorKind.User);

    private static readonly IReadOnlyList<Func<ApprovalCase, IAccess, ApiException?>> Passing = [DecisionRules.Approve, DecisionRules.Exception, DecisionRules.Emergency];

    [Fact]
    public void Each_decision_exists_in_exactly_the_states_it_is_meant_for()
    {
        var all = Person("frank", [.. Enum.GetValues<RouteRight>()]);
        foreach (var state in Enum.GetValues<ShipmentState>())
        {
            var c = Case(state, state == ShipmentState.Held ? Verdict.Unchecked : Verdict.Notice);
            Assert.Equal(state == ShipmentState.AwaitingApproval, DecisionRules.Approve(c, all) is null);
            Assert.Equal(state == ShipmentState.AwaitingApproval, DecisionRules.Emergency(c, all) is null);
            Assert.Equal(state == ShipmentState.Held, DecisionRules.Exception(c, all) is null);
            Assert.Equal(state is ShipmentState.Held or ShipmentState.AwaitingApproval, DecisionRules.Decline(c, all) is null);
            Assert.Equal(state is ShipmentState.Held or ShipmentState.AwaitingApproval or ShipmentState.Rejected, DecisionRules.Recheck(c, all) is null);
        }
    }

    [Fact]
    public void Each_right_allows_only_its_own_decision_and_only_people_on_office_or_plant_decide()
    {
        var (waiting, held) = (Case(ShipmentState.AwaitingApproval, Verdict.Allowed), Case(ShipmentState.Held, Verdict.Unchecked));
        foreach (var right in Enum.GetValues<RouteRight>())
        {
            var access = Person("frank", right);
            Assert.Equal(right == RouteRight.Approve, DecisionRules.Approve(waiting, access) is null);
            Assert.Equal(right == RouteRight.Emergency, DecisionRules.Emergency(waiting, access) is null);
            Assert.Equal(right == RouteRight.Inspect, DecisionRules.Exception(held, access) is null);
            Assert.Equal(right == RouteRight.Approve, DecisionRules.Decline(waiting, access) is null);
            Assert.Equal(right is RouteRight.Approve or RouteRight.Inspect, DecisionRules.Decline(held, access) is null);
        }
        // Selbst ein Zugang, der alles behauptet: Programme, der Server und die Verwaltung entscheiden nie.
        foreach (var access in new[]
        {
            new Claims(new Actor(null, "Programm", ActorKind.ApiClient, null, "api"), Side.Plant), new Claims(Actor.System(), Side.Plant), new Claims(Actor.System(), null), new Claims(Actor.Anonymous(null), Side.Plant),
            new Claims(new Actor("admin", "Anna", ActorKind.User, null, null), Side.Management),
        })
        {
            foreach (var rule in Passing) Assert.Equal(CommonErrors.Forbidden.Code, rule(waiting, access)?.Code);
            Assert.Equal(CommonErrors.Forbidden.Code, DecisionRules.Acknowledge(Emergency(), access)?.Code);
        }
    }

    [Fact]
    public void Nobody_lets_their_own_shipment_through_unless_the_route_says_so()
    {
        var all = Person("lena", [.. Enum.GetValues<RouteRight>()]);
        var (waiting, held) = (Case(ShipmentState.AwaitingApproval, Verdict.Allowed), Case(ShipmentState.Held, Verdict.Unchecked));
        Assert.Equal(ApprovalErrors.OwnShipment.Code, DecisionRules.Approve(waiting, all)?.Code);
        Assert.Equal(ApprovalErrors.OwnShipment.Code, DecisionRules.Emergency(waiting, all)?.Code);
        Assert.Equal(ApprovalErrors.OwnShipment.Code, DecisionRules.Exception(held, all)?.Code);
        Assert.Null(DecisionRules.Decline(waiting, all)); // aufhalten darf man auch das Eigene

        // Auch nicht über eine Vertretung des Absenders; vertritt jemand noch eine andere Person, gilt deren Recht.
        Assert.Equal(ApprovalErrors.OwnShipment.Code, DecisionRules.Approve(waiting, Deputy("frank", Lena))?.Code);
        Assert.Null(DecisionRules.Approve(waiting, Deputy("frank", Lena, Greta)));
        Assert.Equal("greta", DecisionRules.OnBehalfOf(waiting, Deputy("frank", Lena, Greta))?.Id);

        var free = Route with { OwnAllowed = true };
        Assert.Null(DecisionRules.Approve(waiting with { Route = free }, all));
        Assert.True(DecisionRules.IsOwn(waiting, all, forOthers: true));
        Assert.True(DecisionRules.IsOwn(waiting, Deputy("frank", Lena), forOthers: true));
        Assert.False(DecisionRules.IsOwn(waiting, Person("frank", RouteRight.Approve), forOthers: true));
    }

    [Fact]
    public void Technical_holds_blocked_files_and_changed_contents_stop_everybody()
    {
        var all = Person("frank", [.. Enum.GetValues<RouteRight>()]);
        var held = Case(ShipmentState.Held, Verdict.Unchecked);
        Assert.Equal(ApprovalErrors.TechnicalHold.Code, DecisionRules.Exception(held with { Shipment = held.Shipment with { StateReason = new ShipmentReason("x") { Hold = HoldKind.Technical } } }, all)?.Code);
        Assert.Equal(ApprovalErrors.TechnicalHold.Code, DecisionRules.Exception(held with { Shipment = held.Shipment with { StateReason = null } }, all)?.Code); // ohne Angabe technisch
        Assert.Equal(ApprovalErrors.TechnicalHold.Code, DecisionRules.Exception(held with { Runs = [held.Runs[0] with { State = InspectionState.Failed }] }, all)?.Code);
        Assert.Equal(ApprovalErrors.TechnicalHold.Code, DecisionRules.Exception(held with { Runs = [] }, all)?.Code);
        Assert.Equal(ApprovalErrors.ExceptionNotAllowed.Code, DecisionRules.Exception(held with { Route = Route with { AllowUnchecked = false } }, all)?.Code);
        Assert.Equal(ApprovalErrors.EmergencyNotAllowed.Code, DecisionRules.Emergency(Case(ShipmentState.AwaitingApproval, Verdict.Allowed) with { Route = Route with { EmergencyAllowed = false } }, all)?.Code);

        foreach (var verdict in new Verdict?[] { Verdict.Blocked, Verdict.Unchecked, null })
        {
            foreach (var rule in new[] { DecisionRules.Approve, DecisionRules.Emergency }) Assert.Equal(ApprovalErrors.Outdated.Code, rule(Case(ShipmentState.AwaitingApproval, verdict), all)?.Code);
        }
        var waiting = Case(ShipmentState.AwaitingApproval, Verdict.Allowed);
        foreach (var changed in new[] { waiting with { Files = [waiting.Files[0] with { Size = 2 }] }, waiting with { Files = [waiting.Files[0] with { Name = "b.csv" }] }, waiting with { Files = [] }, waiting with { Shipment = waiting.Shipment with { ManifestSha256 = null } } })
        {
            foreach (var rule in new[] { DecisionRules.Approve, DecisionRules.Emergency }) Assert.Equal(ApprovalErrors.Outdated.Code, rule(changed, all)?.Code);
        }
    }

    /// <summary>Eine Ausnahme deckt die Datei und den Befund, über die entschieden wurde, sonst nichts; der Schein der Freigabestelle hängt an derselben Regel.</summary>
    [Fact]
    public void An_exception_covers_one_file_and_one_finding()
    {
        var c = Case(ShipmentState.AwaitingApproval, Verdict.Unchecked);
        var run = c.Runs[0] with { Report = Report("archive.encrypted") };
        ApprovalCase With(PrincipalRef person, string file, string of, params InspectionInfo[] later) =>
            c with { Runs = [run, .. later], Decisions = [Decision(DecisionKind.Exception, person, c) with { Covers = [new CoveredFile(file, of)] }] };
        InspectionInfo Later(string finding, InspectionState state = InspectionState.Done) => run with { Id = "later", Run = 2, State = state, Report = Report(finding) };

        Assert.True(With(Frank, "f", "i").IsJudged);
        Assert.False(With(Frank, "g", "i").IsJudged);
        Assert.False(With(Frank, "f", "x").IsJudged);
        Assert.False(With(Lena, "f", "i").IsJudged); // vom Absender selbst
        Assert.False((c with { Runs = [run], Decisions = [Decision(DecisionKind.Exception, Frank, c)] }).IsJudged); // ohne Angabe gilt sie für nichts
        Assert.False(With(Frank, "f", "i", Later("type.unknown")).IsJudged);
        Assert.True(With(Frank, "f", "i", Later("archive.encrypted")).IsJudged);
        Assert.True(With(Frank, "f", "i", Later("type.unknown", InspectionState.Queued)).IsJudged); // noch kein Ergebnis

        // Was ein Scanner Neues über die Datei sagt, zählt; dass einer gerade ausfällt, zurückkommt oder nichts mehr beanstandet, nicht.
        ScanInfo[] none = [], clean = [Scan(ScanOutcome.Clean)], away = [Scan(ScanOutcome.Unchecked, "unreachable")], large = [Scan(ScanOutcome.Unchecked, "too-large")], locked = [Scan(ScanOutcome.Unchecked, "encrypted")], silent = [Scan(ScanOutcome.Unchecked)];
        foreach (var then in new[] { none, clean, away, large })
        {
            foreach (var now in new[] { none, clean, away, large, locked, silent })
            {
                var again = c with { Runs = [run with { Scans = then }, Later("archive.encrypted") with { Scans = now }], Decisions = [Decision(DecisionKind.Exception, Frank, c) with { Covers = [new CoveredFile("f", "i")] }] };
                Assert.Equal(now == none || now == clean || now == away || now == then, again.IsJudged);
            }
        }

        static ScanInfo Scan(ScanOutcome outcome, string? reason = null) => new("s", "Scanner", outcome, null, reason is null ? null : "scanners.reason." + reason, null, null);
        static InspectionReport Report(string finding) => new(Verdict.Unchecked, "zip", [new Finding(finding, Verdict.Unchecked, "", new Dictionary<string, string>())], true, "1");
    }

    [Fact]
    public void An_emergency_release_is_acknowledged_once_by_somebody_else()
    {
        var c = Emergency();
        Assert.Null(DecisionRules.Acknowledge(c, Person("greta", RouteRight.Approve)));
        Assert.Equal(ApprovalErrors.OwnEmergency.Code, DecisionRules.Acknowledge(c, Person("frank", RouteRight.Approve))?.Code);
        Assert.Equal(ApprovalErrors.OwnEmergency.Code, DecisionRules.Acknowledge(c, Deputy("greta", Frank))?.Code);
        Assert.Equal(ApprovalErrors.OwnShipment.Code, DecisionRules.Acknowledge(c, Person("lena", RouteRight.Approve))?.Code);
        Assert.Equal(CommonErrors.Forbidden.Code, DecisionRules.Acknowledge(c, Person("greta", RouteRight.Emergency))?.Code);
        var done = c with { Decisions = [.. c.Decisions, Decision(DecisionKind.Acknowledged, Greta, c)] };
        Assert.Equal(ApprovalErrors.AlreadyAcknowledged.Code, DecisionRules.Acknowledge(done, Person("greta", RouteRight.Approve))?.Code);
        var again = done with { Decisions = [.. done.Decisions, Decision(DecisionKind.Emergency, Frank, c)] }; // eine zweite verlangt eine zweite Kenntnisnahme
        Assert.Null(DecisionRules.Acknowledge(again, Person("greta", RouteRight.Approve)));
    }

    private static ApprovalCase Emergency()
    {
        var c = Case(ShipmentState.Collected, Verdict.Allowed);
        return c with { Decisions = [Decision(DecisionKind.Emergency, Frank, c)] };
    }

    private static DecisionInfo Decision(DecisionKind kind, PrincipalRef person, ApprovalCase c) => new() { Id = Ids.New(), At = default, Person = person, Kind = kind, ManifestSha256 = c.Shipment.ManifestSha256!, Side = Side.Plant, Own = false };

    private static ApprovalCase Case(ShipmentState state, Verdict? verdict)
    {
        var files = new List<ShipmentFileInfo> { new() { Id = "f", ShipmentId = "s", Position = 1, BlobId = "b", Name = "a.csv", Size = 1, Sha256 = new string('a', 64), Verdict = verdict } };
        var shipment = new ShipmentInfo { Id = "s", Number = "W-1", RouteId = "r", Sender = Lena, Subject = "S", Purpose = "Z", State = state, StateSince = default, Version = 1, StateReason = state == ShipmentState.Held ? new ShipmentReason("x") { Hold = HoldKind.Content } : null };
        return new ApprovalCase(shipment with { ManifestSha256 = ShipmentManifest.Sha256(shipment, files) }, Route, files, [new InspectionInfo { Id = "i", FileId = "f", Run = 1, Cause = InspectionCause.Submitted, State = InspectionState.Done, Verdict = verdict }], []);
    }

    private static Claims Person(string id, params RouteRight[] rights) => new(new Actor(id, id, ActorKind.User, null, null), Side.Plant) { Rights = rights };

    private static Claims Deputy(string id, params PrincipalRef[] represented) => new(new Actor(id, id, ActorKind.User, null, null), Side.Plant) { Rights = [RouteRight.Approve], Represented = represented };

    /// <summary>Rechte, wie sie jemand behauptet; ohne Angabe alle.</summary>
    private sealed class Claims(Actor actor, Side? side) : IAccess
    {
        public IReadOnlyList<RouteRight>? Rights { get; init; }
        public IReadOnlyList<PrincipalRef> Represented { get; init; } = [];
        public Actor Actor => actor;
        public Side? Side => side;
        public bool IsAdministrator => true;
        public IReadOnlyList<string> RoleIds => [];
        public IReadOnlyList<string> GroupIds => [];
        public bool Has(string permission) => true;
        public void Require(string permission) { }
        public void RequireSide(params ReadOnlySpan<Side> sides) { }
        public bool HasOnRoute(string routeId, RouteRight right) => Rights?.Contains(right) != false;
        public IReadOnlyList<string> RoutesWith(RouteRight right) => ["r"];
        public IReadOnlyList<PrincipalRef> DeputyFor(string routeId) => Represented;
    }
}
