// SPDX-License-Identifier: MIT
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Windfang.Api;
using Windfang.Core;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Tests.Operations;

/// <summary>Ereignisse im Prozess, an Browser und zwischen Knoten.</summary>
public sealed class EventTests
{
    [DbTheory]
    public async Task A_stream_carries_only_allowed_topics(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var admin = await server.SignInAsync();
        var viewer = await server.SignInWithAsync(Permissions.RoutesView);
        using var all = await admin.EventsAsync("users,settings,gibtesnicht");
        using var few = await viewer.EventsAsync("users,settings");
        var ready = await all.NextAsync("ready");
        Assert.Equal(["users", "settings"], ready["topics"]!.AsArray().Select(t => (string)t!));
        Assert.Equal(["gibtesnicht"], ready["denied"]!.AsArray().Select(t => (string)t!));
        Assert.Equal(["users"], (await few.NextAsync("ready"))["denied"]!.AsArray().Select(t => (string)t!));
        Assert.Equal("text/event-stream", all.Response.Content.Headers.ContentType!.MediaType);

        var created = await admin.PostAsync("/groups", new { name = "Lager" }).Ok();
        var change = await all.NextAsync("users");
        Assert.Equal(("group", (string)created["id"]!, "created"), ((string)change["type"]!, (string)change["id"]!, (string)change["change"]!));
        await admin.PutAsync("/settings/operations.general", new { version = 1, value = new { instanceName = "Neu" } }).Ok();
        Assert.Equal("settings", (await few.NextAsync())!.Value.Name); // von der Gruppe kam hier nichts an
        await admin.GetAsync("/events").Fails(CommonErrors.BadRequest);
        await server.Anonymous().GetAsync("/events?topics=me").Fails(SecurityErrors.SignInRequired);
    }

    [DbTheory]
    public async Task A_stream_ends_with_its_session_and_follows_the_rights(DatabaseKind kind)
    {
        await using var server = await WindfangFixture.StartAsync(kind);
        var user = await server.CreateUserAsync("lena", Permissions.UsersView);
        var client = await server.SignInAsync("lena");
        using var stream = await client.EventsAsync("me,users");
        await stream.NextAsync("ready");
        var roles = server.Get<RoleService>();
        var role = await roles.GetAsync(server.System, user.Roles[0].Id);
        await roles.UpdateAsync(server.System, role.Id, new RoleInput { Permissions = new Optional<IReadOnlyList<string>>([], true) }, role.Version);
        Assert.Equal("rights", (string)(await stream.NextAsync("end"))["reason"]!);
        Assert.Null(await stream.NextAsync());

        using var again = await client.EventsAsync("me");
        await again.NextAsync("ready");
        await server.Get<SessionService>().EndAllAsync(server.System, user.Id, null);
        Assert.Equal("session", (string)(await again.NextAsync("end"))["reason"]!);
    }

    [Fact]
    public async Task Streams_stay_alive_are_limited_and_end_with_the_server()
    {
        await using var server = await WindfangFixture.StartAsync(services: s => s.AddSingleton(new EventStreamTimes { KeepAlive = TimeSpan.FromMilliseconds(50) }));
        var admin = await server.SignInAsync();
        var streams = new List<EventReader>();
        for (var i = 0; i < 20; i++) streams.Add(await admin.EventsAsync("me"));
        await admin.GetAsync("/events?topics=me").Fails(OperationsErrors.TooManyStreams);
        foreach (var stream in streams) await stream.NextAsync("ready");
        await Task.Delay(200);
        var stopping = server.StopAsync();
        Assert.Equal("shutdown", (string)(await streams[0].NextAsync("end"))["reason"]!);
        await stopping.WaitAsync(TimeSpan.FromSeconds(15));
        foreach (var stream in streams) stream.Dispose();
    }

    [Fact]
    public async Task A_slow_listener_gets_a_refresh_instead_of_everything()
    {
        var hub = new EventHub(NullLogger<EventHub>.Instance, [new EventTopic("jobs", null)]);
        using var subscription = hub.Subscribe(new HashSet<string> { "jobs" }, capacity: 5);
        for (var i = 0; i < 50; i++) hub.Publish("jobs", new { i });
        hub.Publish("andere", new { });
        Assert.True(await subscription.WaitAsync(default));
        var got = new List<EventMessage>();
        while (subscription.TryRead(out var message)) got.Add(message);
        Assert.InRange(got.Count, 1, 6);
        Assert.Contains(got, m => m.Data.TryGetProperty("refresh", out _));
        hub.Publish("jobs", new { i = 51 });
        Assert.True(subscription.TryRead(out var next));
        Assert.Equal(51, next.Data.GetProperty("i").GetInt32());
    }

    [Fact]
    public void A_failing_listener_does_not_stop_the_others()
    {
        var hub = new EventHub(NullLogger<EventHub>.Instance, []);
        var seen = 0;
        using var one = hub.Listen("x", _ => throw new InvalidOperationException("Absicht"));
        var two = hub.Listen("x", _ => seen++);
        hub.Publish("x", new { });
        two.Dispose();
        hub.Publish("x", new { });
        Assert.Equal(1, seen);
    }

    [DbTheory]
    public async Task Two_nodes_share_events_settings_sessions_and_tasks(DatabaseKind kind)
    {
        if (kind == DatabaseKind.Sqlite) return; // SQLite bedient genau einen Knoten
        await using var one = await WindfangFixture.StartAsync(kind);
        await using var two = await one.StartNodeAsync();
        var admin = await two.SignInAsync();
        using var stream = await admin.EventsAsync("users,settings");
        await stream.NextAsync("ready");

        // Bis die Verbindung zwischen den Knoten steht, wiederholen.
        var names = 0;
        var arrived = stream.NextAsync("users");
        while (!arrived.IsCompleted && names < 50)
        {
            await one.Get<GroupService>().CreateAsync(one.System, new GroupInput { Name = $"Gruppe {names++}" });
            await Task.WhenAny(arrived, Task.Delay(100));
        }
        Assert.Equal("group", (string)(await arrived)["type"]!);

        await one.Db.WriteAsync(tx => one.Get<ISettings>().UpdateAsync<GeneralSettings>(tx, Actor.System(), s => s with { InstanceName = "Verbund" }));
        await stream.NextAsync("settings");
        Assert.Equal("Verbund", (await two.Get<ISettings>().GetAsync<GeneralSettings>()).InstanceName);
        Assert.Equal(2, (await admin.GetAsync("/system").Ok())["nodes"]!.AsArray().Count);

        await one.Get<UserService>().ListAsync(one.System, new ListQuery());
        var key = admin.SessionKey!;
        await one.Anonymous().GetAsync("/me", ("Cookie", $"{Windfang.Hosting.SessionCookie.Name(Side.Management)}={key}")).Ok();
        await admin.DeleteAsync("/session").Ok(HttpStatusCode.NoContent);
        await one.Anonymous().GetAsync("/me", ("Cookie", $"{Windfang.Hosting.SessionCookie.Name(Side.Management)}={key}")).Fails(SecurityErrors.SignInRequired);
    }
}
