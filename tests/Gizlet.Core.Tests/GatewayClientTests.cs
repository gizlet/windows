using System.Net;
using System.Text.Json.Nodes;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;

namespace Gizlet.Core.Tests;

/// <summary>The Virtual LAN page's gizlet.io calls: the same gateway API the website's /account#gateways uses, with the account's token.</summary>
public class GatewayClientTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    const string Summary = """
        {"id":"gw_aaaaaaaaaaaa","name":"Weekend","owner_user_id":"u_me","owner_handle":"idy","owner_name":"Yan","role":"admin","status":"active",
         "join_code":"GW-7KQ2-M8XD","accept_applies":true,"max_devices":32,"rev":4,"shared":true,"member_count":3,"pending_count":1,
         "online":true,"host_seen_at":"2026-12-17T08:00:00.000Z","created_at":"2026-12-01T08:00:00.000Z","updated_at":"2026-12-17T08:00:00.000Z"}
        """;

    [Fact]
    public async Task ReadsTheAccountsLansInvitesAndRequestsWithItsToken()
    {
        var server = new PublishServer(asked => asked.Path == "/api/v1/me/gateways"
            ? PublishServer.Json($$"""
                {"gateways":[{{Summary}},
                  {"id":"gw_bbbbbbbbbbbb","name":"Ming's Room","owner_user_id":"u_2","owner_handle":null,"owner_name":"Ming","role":"member","status":"active",
                   "join_code":null,"accept_applies":true,"max_devices":32,"rev":1,"shared":true,"member_count":4,"pending_count":0,"online":false,"host_seen_at":null,
                   "created_at":"2026-12-01T08:00:00.000Z","updated_at":"2026-12-01T08:00:00.000Z"}],
                 "invites":[{"gateway_id":"gw_cccccccccccc","gateway_name":"Party","owner_user_id":"u_3","owner_handle":"lily","owner_name":"Lily",
                   "invited_by_handle":null,"invited_by_name":null,"online":true,"created_at":"2026-12-16T08:00:00.000Z"}],
                 "applications":[{"gateway_id":"gw_dddddddddddd","gateway_name":"Blocks","owner_user_id":"u_4","owner_handle":"laowang","owner_name":"Wang","created_at":"2026-12-16T08:00:00.000Z"}]}
                """)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        var list = await server.Client("secret-token").GatewaysAsync(Ct);

        var mine = list.Gateways[0];
        Assert.True(mine.IsAdmin);
        Assert.Equal(("gw_aaaaaaaaaaaa", "Weekend", (string?)"GW-7KQ2-M8XD", true, 32, 3, 1, true), (mine.Id, mine.Name, mine.JoinCode, mine.AcceptApplies, mine.MaxDevices, mine.MemberCount, mine.PendingCount, mine.Online));
        Assert.Equal(new DateTimeOffset(2026, 12, 17, 8, 0, 0, TimeSpan.Zero), mine.HostSeenAt);
        var theirs = list.Gateways[1];
        Assert.False(theirs.IsAdmin);
        Assert.Null(theirs.JoinCode);
        Assert.Equal("Ming", theirs.Owner);
        Assert.Equal(("gw_cccccccccccc", "lily"), (Assert.Single(list.Invites).GatewayId, list.Invites[0].From));
        Assert.Equal(("Blocks", "laowang"), (Assert.Single(list.Applications).GatewayName, list.Applications[0].Owner));
        var asked = Assert.Single(server.Requests);
        Assert.Equal(((string?)"Bearer secret-token", (string?)"windows"), (asked.Authorization, asked.Client));
    }

    [Fact]
    public async Task ManagesLansWithTheWebsitesCalls()
    {
        var server = new PublishServer(asked => $"{asked.Method} {asked.Path}" switch
        {
            "POST /api/v1/gateways" => PublishServer.Json(Summary, HttpStatusCode.Created),
            "POST /api/v1/gateways/apply" => PublishServer.Json("""{"gateway_id":"gw_eeeeeeeeeeee","gateway_name":"Board Games","status":"pending_admin"}""", HttpStatusCode.Created),
            "PATCH /api/v1/gateways/gw_aaaaaaaaaaaa" => PublishServer.Json(Summary),
            "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa" => new HttpResponseMessage(HttpStatusCode.NoContent),
            "GET /api/v1/gateways/gw_aaaaaaaaaaaa/members" => PublishServer.Json("""
                {"gateway_id":"gw_aaaaaaaaaaaa","rev":4,"members":[
                  {"user_id":"u_2","handle":"kevin","name":"Kevin","role":"member","status":"pending_admin","invited_by":null,"invited_by_handle":null,"kicked_at":null,"created_at":"2026-12-16T08:00:00.000Z","updated_at":"2026-12-16T08:00:00.000Z"},
                  {"user_id":"u_me","handle":"idy","name":"Yan","role":"admin","status":"active","invited_by":null,"invited_by_handle":null,"kicked_at":null,"created_at":"2026-12-01T08:00:00.000Z","updated_at":"2026-12-01T08:00:00.000Z"},
                  {"user_id":"u_5","handle":"spam42","name":"Spam","role":"member","status":"kicked","invited_by":null,"invited_by_handle":null,"kicked_at":"2026-12-10T08:00:00.000Z","created_at":"2026-12-02T08:00:00.000Z","updated_at":"2026-12-10T08:00:00.000Z"}]}
                """),
            "POST /api/v1/gateways/gw_aaaaaaaaaaaa/invite" => PublishServer.Json("""{"gateway_id":"gw_aaaaaaaaaaaa","user_id":"u_6","handle":"mei","name":"Mei","role":"member","status":"pending_user","rev":4}""", HttpStatusCode.Created),
            "POST /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_2/approve" => PublishServer.Json("""{"gateway_id":"gw_aaaaaaaaaaaa","user_id":"u_2","role":"member","status":"active"}"""),
            "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_5" => PublishServer.Json("""{"action":"kicked","rev":5}"""),
            _ => PublishServer.Error(HttpStatusCode.NotFound, "not_found"),
        });
        var client = server.Client();
        const string Id = "gw_aaaaaaaaaaaa";

        Assert.Equal("Weekend", (await client.CreateGatewayAsync("Weekend", Ct)).Name);
        var join = await client.ApplyToGatewayAsync("GW-7KQ2-M8XD", Ct);
        Assert.Equal(("Board Games", false), (join.GatewayName, join.Joined));
        await client.UpdateGatewayAsync(Id, new GatewayChange { Name = "Home", MaxDevices = 40 }, Ct);
        await client.UpdateGatewayAsync(Id, new GatewayChange { ResetJoinCode = true }, Ct);
        await client.UpdateGatewayAsync(Id, new GatewayChange { AcceptApplies = false }, Ct);
        var members = await client.GatewayMembersAsync(Id, Ct);
        Assert.Equal(["kevin", "idy", "spam42"], members.Members.Select(member => member.Handle));
        Assert.Equal((GatewayMember.Kicked, new DateTimeOffset(2026, 12, 10, 8, 0, 0, TimeSpan.Zero)), (members.Members[2].Status, members.Members[2].KickedAt!.Value));
        Assert.Equal(GatewayMember.PendingUser, (await client.InviteToGatewayAsync(Id, "mei", Ct)).Status);
        await client.ApproveGatewayMemberAsync(Id, "u_2", Ct);
        Assert.Equal("kicked", (await client.RemoveGatewayMemberAsync(Id, "u_5", Ct)).Action);
        await client.DeleteGatewayAsync(Id, Ct);

        string Body(int index) => server.Requests[index].Text;
        Assert.Equal("""{"name":"Weekend"}""", Body(0));
        Assert.Equal("""{"join_code":"GW-7KQ2-M8XD"}""", Body(1));
        // Only what changes is sent.
        Assert.Equal("""{"name":"Home","max_devices":40}""", Body(2));
        Assert.Equal("""{"reset_join_code":true}""", Body(3));
        Assert.Equal("""{"accept_applies":false}""", Body(4));
        Assert.Equal("""{"handle":"mei"}""", Body(6));
        Assert.Equal("{}", Body(7));
        Assert.Equal(
            ["POST /api/v1/gateways", "POST /api/v1/gateways/apply", "PATCH /api/v1/gateways/gw_aaaaaaaaaaaa", "PATCH /api/v1/gateways/gw_aaaaaaaaaaaa",
             "PATCH /api/v1/gateways/gw_aaaaaaaaaaaa", "GET /api/v1/gateways/gw_aaaaaaaaaaaa/members", "POST /api/v1/gateways/gw_aaaaaaaaaaaa/invite",
             "POST /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_2/approve", "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_5", "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa"],
            server.Requests.Select(request => request.ToString()));
        Assert.All(server.Requests, request => Assert.Equal("Bearer tok", request.Authorization));
    }

    [Fact]
    public async Task GatewayErrorsKeepTheirCodes()
    {
        var server = new PublishServer(asked => $"{asked.Method} {asked.Path}" switch
        {
            "POST /api/v1/gateways" => PublishServer.Error(HttpStatusCode.Conflict, GatewayErrors.TooManyGateways),
            "POST /api/v1/gateways/apply" => PublishServer.Error(HttpStatusCode.Forbidden, GatewayErrors.AppliesClosed),
            "POST /api/v1/gateways/gw_aaaaaaaaaaaa/invite" => PublishServer.Error(HttpStatusCode.Conflict, GatewayErrors.AlreadyInvited),
            "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_me" => PublishServer.Error(HttpStatusCode.BadRequest, GatewayErrors.OwnerCannotLeave),
            "DELETE /api/v1/gateways/gw_aaaaaaaaaaaa/members/u_2" => PublishServer.Error(HttpStatusCode.Conflict, GatewayErrors.StatusChanged, ",\"status\":\"active\""),
            _ => new HttpResponseMessage(HttpStatusCode.Unauthorized),
        });
        var client = server.Client();
        Assert.Equal(GatewayErrors.TooManyGateways, (await Assert.ThrowsAsync<PublishException>(() => client.CreateGatewayAsync("Weekend", Ct))).Code);
        Assert.Equal(GatewayErrors.AppliesClosed, (await Assert.ThrowsAsync<PublishException>(() => client.ApplyToGatewayAsync("GW-7KQ2-M8XD", Ct))).Code);
        Assert.Equal(GatewayErrors.AlreadyInvited, (await Assert.ThrowsAsync<PublishException>(() => client.InviteToGatewayAsync("gw_aaaaaaaaaaaa", "mei", Ct))).Code);
        Assert.Equal(GatewayErrors.OwnerCannotLeave, (await Assert.ThrowsAsync<PublishException>(() => client.RemoveGatewayMemberAsync("gw_aaaaaaaaaaaa", "u_me", Ct))).Code);
        // A removal names the status the caller saw; one that changed meanwhile removes nobody.
        Assert.Equal(GatewayErrors.StatusChanged,
            (await Assert.ThrowsAsync<PublishException>(() => client.RemoveGatewayMemberAsync("gw_aaaaaaaaaaaa", "u_2", GatewayMember.PendingAdmin, Ct))).Code);
        Assert.Equal("?status=pending_admin", server.Requests[^1].Query);
        // A token no longer good is said as such, so the Launcher signs out.
        Assert.Equal(PublishErrors.Unauthorized, (await Assert.ThrowsAsync<PublishException>(() => client.GatewaysAsync(Ct))).Code);
        // Ids go in the path escaped.
        await Assert.ThrowsAsync<PublishException>(() => client.GatewayMembersAsync("gw/../../me", Ct));
        Assert.Equal("/api/v1/gateways/gw%2F..%2F..%2Fme/members", server.Requests[^1].Path);
    }

    [Fact]
    public void GatewayInput_ChecksNamesJoinCodesAndHandlesAsGizletIoDoes()
    {
        Assert.Equal("Weekend Squad", GatewayInput.CleanName("  Weekend\t\n Squad "));
        Assert.True(GatewayInput.IsName("周末开黑服"));
        Assert.True(GatewayInput.IsName(new string('a', 48)));
        Assert.False(GatewayInput.IsName(new string('a', 49)));
        Assert.False(GatewayInput.IsName(" \t "));
        // Characters, not UTF-16 units: 48 emoji are a name.
        Assert.True(GatewayInput.IsName(string.Concat(Enumerable.Repeat("🎮", 48))));
        Assert.Equal("GW-7KQ2-M8XD", GatewayInput.JoinCode(" gw-7kq2-m8xd "));
        Assert.Null(GatewayInput.JoinCode("GW 7KQ2"));
        Assert.Null(GatewayInput.JoinCode("GW"));
        Assert.Equal("mei", GatewayInput.Handle(" @mei "));
        Assert.Null(GatewayInput.Handle("@"));
        Assert.Null(GatewayInput.Handle(new string('a', 40)));
        Assert.True(GatewayInput.IsMaxDevices(2));
        Assert.True(GatewayInput.IsMaxDevices(253));
        Assert.False(GatewayInput.IsMaxDevices(254));
    }

    [Fact]
    public async Task DemoLan_AnswersTheGatewayApiAndHostsInMemory()
    {
        var demo = new DemoLan();
        using var http = new HttpClient(demo.CreateServer());
        var client = new PublishClient(http, GizletSite.OfficialDefault, "demo");
        var list = await client.GatewaysAsync(Ct);
        Assert.Equal([DemoLan.HostedHere, DemoLan.HostedBefore, DemoLan.HostedElsewhere], LanView.Owned(list).Select(gateway => gateway.Id));
        Assert.Equal(3, LanView.Joined(list).Count);
        var members = new Dictionary<string, GatewayMembers>();
        foreach (var id in LanView.WithRequests(list)) members[id] = await client.GatewayMembersAsync(id, Ct);
        Assert.Equal([LanWaitingKind.Invite, LanWaitingKind.Request], LanView.Waiting(list, members).Select(waiting => waiting.Kind));

        // Management changes what is listed next.
        var created = await client.CreateGatewayAsync("  Friday   Night ", Ct);
        Assert.Equal("Friday Night", created.Name);
        Assert.False((await client.ApplyToGatewayAsync("GW-ABCD-1234", Ct)).Joined);
        Assert.Equal(GatewayErrors.BadJoinCode, (await Assert.ThrowsAsync<PublishException>(() => client.ApplyToGatewayAsync("?", Ct))).Code);
        await client.ApproveGatewayMemberAsync(DemoLan.HostedHere, "u_demo_kevin", Ct);
        Assert.Equal("kicked", (await client.RemoveGatewayMemberAsync(DemoLan.HostedHere, "u_demo_mei", Ct)).Action);
        Assert.Equal(GatewayMember.PendingUser, (await client.InviteToGatewayAsync(DemoLan.HostedHere, "@mei", Ct)).Status);
        Assert.Equal(GatewayErrors.AlreadyInvited, (await Assert.ThrowsAsync<PublishException>(() => client.InviteToGatewayAsync(DemoLan.HostedHere, "tom", Ct))).Code);
        await client.ApproveGatewayMemberAsync("gw_demo_party", DemoLan.MyUserId, Ct);
        await client.RemoveGatewayMemberAsync("gw_demo_racing", DemoLan.MyUserId, Ct);
        var after = await client.GatewaysAsync(Ct);
        Assert.Contains(after.Gateways, gateway => gateway.Id == created.Id && gateway.IsAdmin);
        Assert.Contains(after.Gateways, gateway => gateway.Id == "gw_demo_party" && !gateway.IsAdmin);
        Assert.DoesNotContain(after.Gateways, gateway => gateway.Id == "gw_demo_racing");
        Assert.Empty(after.Invites);
        Assert.Equal(2, after.Applications.Count);
        Assert.Equal(0, after.Gateways.Single(gateway => gateway.Id == DemoLan.HostedHere).PendingCount);

        // One LAN is hosted here from the start, with its devices and one of the account's handhelds.
        var kept = new LanSettingsStore(null);
        foreach (var (id, n) in DemoLan.Nets) kept.Keep(id, n);
        using var hosting = new LanHosting(demo.Daemon, kept, () => new LocalNetworkUse(), demo.StatusAsync);
        await hosting.ConnectAsync(Ct);
        Assert.Equal(LanHost.Running, hosting.Hosts[DemoLan.HostedHere].State);
        await hosting.PollAsync(Ct);
        Assert.Equal(3, hosting.Statuses[DemoLan.HostedHere].Peers.Count);
        Assert.Single(hosting.HandheldAddresses());

        // The LAN another computer hosts: started without taking over, it meets that computer.
        var conflicts = new List<string>();
        hosting.Conflict += (_, id) =>
        {
            lock (conflicts) conflicts.Add(id);
        };
        Assert.True(await hosting.StartAsync(DemoLan.HostedElsewhere, "demo", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.Equal(3, kept.NetFor(DemoLan.HostedElsewhere));
        await WaitUntil(() => conflicts.Count == 1);
        Assert.True(await hosting.StartAsync(DemoLan.HostedElsewhere, "demo", "https://gizlet.io", "Desk", takeover: true, cancellationToken: Ct));
        await WaitUntil(() => hosting.Hosts.TryGetValue(DemoLan.HostedElsewhere, out var host) && host.State == LanHost.Running);
        Assert.True((await client.GatewaysAsync(Ct)).Gateways.Single(gateway => gateway.Id == DemoLan.HostedElsewhere).Online);
        await hosting.StopAsync(DemoLan.HostedElsewhere, Ct);
        await WaitUntil(() => !hosting.Hosts.ContainsKey(DemoLan.HostedElsewhere));
        Assert.False((await client.GatewaysAsync(Ct)).Gateways.Single(gateway => gateway.Id == DemoLan.HostedElsewhere).Online);

        // A subnet number another host has is refused, and said on the row.
        using var unkept = new LanHosting(demo.Daemon, new LanSettingsStore(null), () => new LocalNetworkUse(), demo.StatusAsync);
        await unkept.ConnectAsync(Ct);
        Assert.False(await unkept.StartAsync(DemoLan.HostedBefore, "demo", "https://gizlet.io", "Desk", takeover: false, cancellationToken: Ct));
        Assert.Equal(LanDaemonException.NetInUse, unkept.Failures[DemoLan.HostedBefore].Code);
    }

    static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("the condition never held");
            await Task.Delay(20, Ct);
        }
    }
}
