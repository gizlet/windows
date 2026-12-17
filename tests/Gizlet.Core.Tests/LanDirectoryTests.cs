using System.Net;
using Gizlet.Core.Lan;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;

namespace Gizlet.Core.Tests;

/// <summary>
/// gizlet.io's gateway API for one account (<c>u_me</c>) and the LANs it owns, in memory. People's status changes when
/// the test says, as their own accepts on gizlet.io, or an approval on the website, would; removals follow gizlet.io's
/// rules: a member is kept as kicked, anyone else's row goes.
/// </summary>
sealed class GatewayServer : HttpMessageHandler
{
    const string Me = "u_me";
    readonly Lock gate = new();
    readonly Dictionary<string, List<Person>> lans = new(StringComparer.Ordinal);
    int membersReads;
    int listReads;

    public List<string> Requests { get; } = [];

    /// <summary>Waited for before a read of members answers, with its answer decided already; given which read it is, from 0.</summary>
    public Func<int, Task>? Hold { get; set; }

    /// <summary>Waited for before a read of the list answers, with its answer decided already; given which read it is, from 0.</summary>
    public Func<int, Task>? HoldList { get; set; }

    /// <summary>Run as a removal reaches the server, before it looks at anyone: a change in the moment since the caller read.</summary>
    public Action? BeforeRemoval { get; set; }

    /// <summary>While set, every read of members answers with this status instead.</summary>
    public HttpStatusCode? MembersFail { get; set; }

    /// <summary>A LAN the account owns, with the people in it or on their way in: user ids and their status.</summary>
    public void Lan(string id, params (string UserId, string Status)[] people)
    {
        lock (gate) lans[id] = [new Person(Me, GatewaySummary.Admin, GatewayMember.Active), .. people.Select(person => new Person(person.UserId, GatewaySummary.Member, person.Status))];
    }

    public void Set(string id, string userId, string status)
    {
        lock (gate) lans[id].Single(person => person.UserId == userId).Status = status;
    }

    public void Remove(string id, string userId)
    {
        lock (gate) lans[id].RemoveAll(person => person.UserId == userId);
    }

    public string? StatusOf(string id, string userId)
    {
        lock (gate) return lans[id].SingleOrDefault(person => person.UserId == userId)?.Status;
    }

    public PublishClient Client() => new(new HttpClient(this), GizletSite.OfficialDefault, "tok");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        // gizlet.io removes someone only while they still have the status a removal names, when it names one.
        var expected = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["status"];
        if (request.Method == HttpMethod.Delete) BeforeRemoval?.Invoke();
        HttpResponseMessage answer;
        var read = -1;
        var listRead = -1;
        lock (gate)
        {
            Requests.Add($"{request.Method} {request.RequestUri.PathAndQuery}");
            if (request.Method == HttpMethod.Get && parts is ["api", "v1", "me", "gateways"])
            {
                listRead = listReads++;
                answer = PublishServer.Json($$"""{"gateways":[{{string.Join(",", lans.Select(lan => Summary(lan.Key, lan.Value)))}}],"invites":[],"applications":[]}""");
            }
            else if (request.Method == HttpMethod.Get && parts is ["api", "v1", "gateways", var id, "members"] && lans.TryGetValue(id, out var people))
            {
                read = membersReads++;
                answer = MembersFail switch
                {
                    HttpStatusCode.Unauthorized => new HttpResponseMessage(HttpStatusCode.Unauthorized),
                    { } failing => PublishServer.Error(failing, "server_error"),
                    null => PublishServer.Json($$"""{"gateway_id":"{{id}}","rev":1,"members":[{{string.Join(",", people.Select(Member))}}]}"""),
                };
            }
            else if (request.Method == HttpMethod.Delete && parts is ["api", "v1", "gateways", var gateway, "members", var userId]
                && lans.TryGetValue(gateway, out var crowd) && crowd.SingleOrDefault(person => person.UserId == userId) is { } removed)
            {
                if (expected is not null && removed.Status != expected)
                {
                    answer = PublishServer.Error(HttpStatusCode.Conflict, GatewayErrors.StatusChanged, $",\"status\":\"{removed.Status}\"");
                }
                else if (removed.Status == GatewayMember.Active)
                {
                    removed.Status = GatewayMember.Kicked;
                    answer = PublishServer.Json("""{"action":"kicked","rev":2}""");
                }
                else
                {
                    crowd.Remove(removed);
                    answer = PublishServer.Json("""{"action":"removed","rev":1}""");
                }
            }
            else
            {
                answer = PublishServer.Error(HttpStatusCode.NotFound, "not_found");
            }
        }
        // A held answer gives up when the request does, as a real server's would.
        if (read >= 0 && Hold is { } hold) await hold(read).WaitAsync(cancellationToken);
        if (listRead >= 0 && HoldList is { } holdList) await holdList(listRead).WaitAsync(cancellationToken);
        answer.RequestMessage ??= request;
        return answer;
    }

    static string Summary(string id, List<Person> people) => $$"""
        {"id":"{{id}}","name":"{{id}}","owner_user_id":"{{Me}}","owner_handle":"me","owner_name":"Me","role":"admin","status":"active",
         "join_code":"GW-7KQ2-M8XD","accept_applies":true,"max_devices":32,"rev":1,"shared":true,
         "member_count":{{people.Count(person => person.Status == GatewayMember.Active)}},"pending_count":{{people.Count(person => person.Status == GatewayMember.PendingAdmin)}},
         "online":false,"host_seen_at":null,"created_at":"2026-12-01T08:00:00.000Z","updated_at":"2026-12-01T08:00:00.000Z"}
        """;

    static string Member(Person person) => $$"""
        {"user_id":"{{person.UserId}}","handle":"{{person.UserId[2..]}}","name":"{{person.UserId[2..]}}","role":"{{person.Role}}","status":"{{person.Status}}",
         "invited_by":null,"invited_by_handle":null,"kicked_at":null,"created_at":"2026-12-01T08:00:00.000Z","updated_at":"2026-12-01T08:00:00.000Z"}
        """;

    sealed class Person(string userId, string role, string status)
    {
        public string UserId { get; } = userId;
        public string Role { get; } = role;
        public string Status { get; set; } = status;
    }
}

/// <summary>
/// The account's LANs and the members the Virtual LAN page shows: an open Members sheet follows what people did
/// meanwhile, and a removal goes only to someone still as their row showed them.
/// </summary>
public sealed class LanDirectoryTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    static GatewayMember Member(GatewayMembers read, string userId) => read.Members.Single(member => member.UserId == userId);

    static IEnumerable<string> Removals(GatewayServer server) => server.Requests.Where(asked => asked.StartsWith("DELETE ", StringComparison.Ordinal));

    [Fact]
    public async Task AnOpenMembersSheetIsReadWithEveryListSoItsRowsFollowAnInviteAccepted()
    {
        var server = new GatewayServer();
        server.Lan("gw_a", ("u_tom", GatewayMember.PendingUser));
        server.Lan("gw_b", ("u_kevin", GatewayMember.PendingAdmin));
        var client = server.Client();
        var lans = new LanDirectory();

        // No sheet open: only the LAN with a request waiting has its members read.
        Assert.True(await lans.RefreshAsync(client, Ct));
        Assert.Equal(["gw_b"], lans.Members.Keys);
        Assert.Equal(["GET /api/v1/me/gateways", "GET /api/v1/gateways/gw_b/members"], server.Requests);

        // The sheet of gw_a opens on @tom's invite: Cancel invite.
        lans.OpenMembers("gw_a");
        Assert.Equal([LanMemberAction.RevokeInvite], LanView.Actions(Member(await lans.MembersAsync(client, "gw_a", Ct), "u_tom"), "u_me"));
        // Tom accepts on gizlet.io. The next list reads the open sheet's members again: his row now offers Remove,
        // which the sheet confirms first.
        server.Set("gw_a", "u_tom", GatewayMember.Active);
        Assert.True(await lans.RefreshAsync(client, Ct));
        Assert.Equal([LanMemberAction.Kick], LanView.Actions(Member(lans.Members["gw_a"], "u_tom"), "u_me"));

        // Cancel invite from a row still showing the invite removes nobody: he is a member now.
        Assert.False(await lans.RemoveIfAsync(client, "gw_a", "u_tom", GatewayMember.PendingUser, Ct));
        Assert.Equal(GatewayMember.Active, server.StatusOf("gw_a", "u_tom"));
        // Nor does Reject on a request approved meanwhile, on the website.
        server.Set("gw_b", "u_kevin", GatewayMember.Active);
        Assert.False(await lans.RemoveIfAsync(client, "gw_b", "u_kevin", GatewayMember.PendingAdmin, Ct));
        Assert.Equal(GatewayMember.Active, server.StatusOf("gw_b", "u_kevin"));
        Assert.Empty(Removals(server));
        // Removing Tom as the member he is, confirmed, does: he is kept as removed, and can be invited again.
        Assert.True(await lans.RemoveIfAsync(client, "gw_a", "u_tom", GatewayMember.Active, Ct));
        Assert.Equal(["DELETE /api/v1/gateways/gw_a/members/u_tom?status=active"], Removals(server));
        Assert.Equal([LanMemberAction.Reinvite], LanView.Actions(Member(await lans.MembersAsync(client, "gw_a", Ct), "u_tom"), "u_me"));

        // A read of the sheet's members that fails keeps what it showed; gw_b, with no request waiting any more and
        // no sheet, is neither read nor kept. A token gizlet.io no longer takes fails the whole read.
        server.MembersFail = HttpStatusCode.InternalServerError;
        Assert.True(await lans.RefreshAsync(client, Ct));
        Assert.Equal(["gw_a"], lans.Members.Keys);
        Assert.Equal(GatewayMember.Kicked, Member(lans.Members["gw_a"], "u_tom").Status);
        server.MembersFail = HttpStatusCode.Unauthorized;
        Assert.Equal(PublishErrors.Unauthorized, (await Assert.ThrowsAsync<PublishException>(() => lans.RefreshAsync(client, Ct))).Code);
        server.MembersFail = null;

        // The sheet closes: its members are no longer read with the list, nor kept.
        lans.CloseMembers("gw_a");
        var before = server.Requests.Count;
        Assert.True(await lans.RefreshAsync(client, Ct));
        Assert.Empty(lans.Members);
        Assert.Equal(["GET /api/v1/me/gateways"], server.Requests.Skip(before));
    }

    [Fact]
    public async Task TheMembersReadAskedForLastStayAndNothingAskedForBeforeASignOut()
    {
        var server = new GatewayServer();
        server.Lan("gw_a", ("u_tom", GatewayMember.PendingUser));
        var held = new[] { 0, 2, 3 }.ToDictionary(read => read, _ =>
            (Asked: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Answer: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        server.Hold = read =>
        {
            if (!held.TryGetValue(read, out var hold)) return Task.CompletedTask;
            hold.Asked.TrySetResult();
            return hold.Answer.Task;
        };
        var client = server.Client();
        var lans = new LanDirectory();
        lans.OpenMembers("gw_a");

        // The list's read of the sheet's members (read 0) is slow: it answers with the invite still open after the
        // sheet, acting meanwhile, has read it accepted (read 1). The read asked for last is the one that stays.
        var refresh = lans.RefreshAsync(client, Ct);
        await held[0].Asked.Task.WaitAsync(Patience, Ct);
        server.Set("gw_a", "u_tom", GatewayMember.Active);
        Assert.Equal(GatewayMember.Active, Member(await lans.MembersAsync(client, "gw_a", Ct), "u_tom").Status);
        held[0].Answer.SetResult();
        Assert.True(await refresh);
        Assert.Equal(GatewayMember.Active, Member(lans.Members["gw_a"], "u_tom").Status);
        Assert.NotNull(lans.List);

        // Signed out while the sheet's members (read 2), then a list (read 3), were on their way: nothing of them is kept.
        var reading = lans.MembersAsync(client, "gw_a", Ct);
        await held[2].Asked.Task.WaitAsync(Patience, Ct);
        lans.Clear();
        Assert.Null(lans.List);
        held[2].Answer.SetResult();
        await reading;
        Assert.Empty(lans.Members);
        var stale = lans.RefreshAsync(client, Ct);
        await held[3].Asked.Task.WaitAsync(Patience, Ct);
        lans.Clear();
        held[3].Answer.SetResult();
        Assert.False(await stale);
        Assert.Null(lans.List);
        Assert.Empty(lans.Members);

        // The next sign-in's list reads them afresh.
        Assert.True(await lans.RefreshAsync(client, Ct));
        Assert.Equal(GatewayMember.Active, Member(lans.Members["gw_a"], "u_tom").Status);
    }

    static string[] Ids(MyGateways? list) => list?.Gateways.Select(lan => lan.Id).Order(StringComparer.Ordinal).ToArray() ?? [];

    static int ListReads(GatewayServer server) => server.Requests.Count(asked => asked == "GET /api/v1/me/gateways");

    static Dictionary<int, (TaskCompletionSource Asked, TaskCompletionSource Answer)> HoldLists(GatewayServer server, params int[] reads)
    {
        var held = reads.ToDictionary(read => read, _ =>
            (Asked: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), Answer: new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)));
        server.HoldList = read =>
        {
            if (!held.TryGetValue(read, out var hold)) return Task.CompletedTask;
            hold.Asked.TrySetResult();
            return hold.Answer.Task;
        };
        return held;
    }

    [Fact]
    public async Task AListReadSlowerThanTheTimerShowsAndTheReadsAskedMeanwhileShareOneMore()
    {
        var server = new GatewayServer();
        server.Lan("gw_a");
        var held = HoldLists(server, 0, 1);
        var lans = new LanDirectory();

        // The page opens and its first list is slow: the timer asks twice before it answers. Neither starts a read of
        // its own, which would make this one's answer stale before it ever shows.
        var opening = lans.RefreshAsync(server.Client, Ct);
        await held[0].Asked.Task.WaitAsync(Patience, Ct);
        var tick = lans.RefreshAsync(server.Client, Ct);
        var nextTick = lans.RefreshAsync(server.Client, Ct);
        Assert.Equal(1, ListReads(server));
        // A LAN made on the website meanwhile is in the read after it.
        server.Lan("gw_b");
        held[0].Answer.SetResult();

        // The slow list shows, and answers the call it was read for, as soon as it answers; one more read, for both
        // ticks, then shows the new LAN.
        await held[1].Asked.Task.WaitAsync(Patience, Ct);
        Assert.Equal(["gw_a"], Ids(lans.List));
        Assert.True(opening.IsCompletedSuccessfully);
        Assert.False(tick.IsCompleted);
        held[1].Answer.SetResult();
        Assert.True(await tick);
        Assert.True(await nextTick);
        Assert.True(await opening);
        Assert.Equal(["gw_a", "gw_b"], Ids(lans.List));
        Assert.Equal(2, ListReads(server));

        // Nothing runs now: the next ask reads at once.
        Assert.True(await lans.RefreshAsync(server.Client, Ct));
        Assert.Equal(3, ListReads(server));
    }

    [Fact]
    public async Task SignedOutDuringAReadTheReadAskedForMeanwhileIsNotMade()
    {
        var server = new GatewayServer();
        server.Lan("gw_a");
        var held = HoldLists(server, 0);
        var lans = new LanDirectory();
        var signedIn = true;
        PublishClient? Client() => signedIn ? server.Client() : null;

        var reading = lans.RefreshAsync(Client, Ct);
        await held[0].Asked.Task.WaitAsync(Patience, Ct);
        var tick = lans.RefreshAsync(Client, Ct);
        signedIn = false;
        lans.Clear();
        held[0].Answer.SetResult();

        // The read on its way is the other sign-in's, and there is no sign-in for the one asked for meanwhile.
        Assert.False(await tick);
        Assert.False(await reading);
        Assert.Null(lans.List);
        Assert.Equal(1, ListReads(server));

        // Signed in again, the list is read afresh.
        signedIn = true;
        Assert.True(await lans.RefreshAsync(Client, Ct));
        Assert.Equal(["gw_a"], Ids(lans.List));
    }

    [Fact]
    public async Task SignedOutBetweenTwoMembersReadsOfAListTheSecondIsNotMade()
    {
        var server = new GatewayServer();
        server.Lan("gw_a", ("u_tom", GatewayMember.PendingAdmin));
        server.Lan("gw_b", ("u_kevin", GatewayMember.PendingAdmin));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.Hold = read =>
        {
            if (read != 0) return Task.CompletedTask;
            asked.TrySetResult();
            return answer.Task;
        };
        var lans = new LanDirectory();

        // Both LANs have requests waiting, so the list reads their members one after the other. Signed out while the
        // first is on its way: the second would be read with the other account's token, so it is not read at all.
        var refresh = lans.RefreshAsync(server.Client(), Ct);
        await asked.Task.WaitAsync(Patience, Ct);
        lans.Clear();
        answer.SetResult();
        Assert.False(await refresh);
        Assert.Null(lans.List);
        Assert.Empty(lans.Members);
        Assert.Equal(["GET /api/v1/gateways/gw_a/members"], server.Requests.Where(request => request.EndsWith("/members", StringComparison.Ordinal)));
    }

    /// <summary>Holds the first answer of one kind for good, saying when it is asked for.</summary>
    static TaskCompletionSource Stall(Action<Func<int, Task>> hold)
    {
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        hold(read =>
        {
            if (read != 0) return Task.CompletedTask;
            asked.TrySetResult();
            return never.Task;
        });
        return asked;
    }

    [Fact]
    public async Task AMembersReadThatStallsHoldsBackNeitherTheListNorTheNextRead()
    {
        var server = new GatewayServer();
        server.Lan("gw_a", ("u_tom", GatewayMember.PendingAdmin));
        var asked = Stall(hold => server.Hold = hold);
        var lans = new LanDirectory(TimeSpan.FromMilliseconds(300));
        var changes = 0;
        lans.Changed += (_, _) => Interlocked.Increment(ref changes);

        // The list shows, and says so, before the members of the LAN with a request waiting are read.
        var refresh = lans.RefreshAsync(server.Client(), Ct);
        await asked.Task.WaitAsync(Patience, Ct);
        Assert.Equal(["gw_a"], Ids(lans.List));
        Assert.Equal(1, Volatile.Read(ref changes));
        // That read never answers: past the time limit it counts as failed, which keeps what was read before.
        Assert.True(await refresh.WaitAsync(Patience, Ct));
        Assert.Empty(lans.Members);

        // The next read is not held behind it, and its members show.
        Assert.True(await lans.RefreshAsync(server.Client(), Ct));
        Assert.Equal(GatewayMember.PendingAdmin, Member(lans.Members["gw_a"], "u_tom").Status);
    }

    [Fact]
    public async Task AListReadThatStallsFailsAsANetworkErrorAndTheNextReadIsNotHeldBehindIt()
    {
        var server = new GatewayServer();
        server.Lan("gw_a");
        var asked = Stall(hold => server.HoldList = hold);
        var lans = new LanDirectory(TimeSpan.FromMilliseconds(300));

        var refresh = lans.RefreshAsync(server.Client(), Ct);
        await asked.Task.WaitAsync(Patience, Ct);
        var failed = await Assert.ThrowsAsync<PublishException>(() => refresh.WaitAsync(Patience, Ct));
        Assert.Equal(PublishErrors.Network, failed.Code);
        Assert.Null(lans.List);

        Assert.True(await lans.RefreshAsync(server.Client(), Ct));
        Assert.Equal(["gw_a"], Ids(lans.List));
    }

    [Fact]
    public async Task AFailedReadFailsItsOwnCallsAtOnceAndTheCallsMadeMeanwhileGetTheReadAfterIt()
    {
        var server = new GatewayServer();
        server.Lan("gw_a");
        var asked = Stall(hold => server.HoldList = hold);
        var lans = new LanDirectory(TimeSpan.FromMilliseconds(300));

        // The list stalls past the time limit while the timer asks twice, as it does whenever the limit is longer than
        // the timer's interval.
        var refresh = lans.RefreshAsync(server.Client(), Ct);
        await asked.Task.WaitAsync(Patience, Ct);
        var tick = lans.RefreshAsync(server.Client(), Ct);
        var nextTick = lans.RefreshAsync(server.Client(), Ct);
        Assert.Same(tick, nextTick);

        // The call it was read for fails as a network error, so the page shows it, not a spinner for good.
        Assert.Equal(PublishErrors.Network, (await Assert.ThrowsAsync<PublishException>(() => refresh.WaitAsync(Patience, Ct))).Code);
        // The ticks get the one read after it, which answers.
        Assert.True(await tick.WaitAsync(Patience, Ct));
        Assert.Equal(["gw_a"], Ids(lans.List));
        Assert.Equal(2, ListReads(server));
    }

    [Fact]
    public async Task AStatusChangedBetweenTheReadAndTheRemovalIsCaughtByGizletIo()
    {
        var server = new GatewayServer();
        server.Lan("gw_a", ("u_tom", GatewayMember.PendingUser), ("u_kevin", GatewayMember.PendingAdmin));
        var client = server.Client();
        var lans = new LanDirectory();

        // Tom accepts his invite in the moment between the read of the members and the removal: gizlet.io, given the
        // status the row showed, removes nobody, and the members read again show him as the member he is now.
        server.BeforeRemoval = () => server.Set("gw_a", "u_tom", GatewayMember.Active);
        Assert.False(await lans.RemoveIfAsync(client, "gw_a", "u_tom", GatewayMember.PendingUser, Ct));
        Assert.Equal(GatewayMember.Active, server.StatusOf("gw_a", "u_tom"));
        Assert.Equal(GatewayMember.Active, Member(lans.Members["gw_a"], "u_tom").Status);

        // Kevin withdraws his request in that moment: there is nobody to reject, and his row goes.
        server.BeforeRemoval = () => server.Remove("gw_a", "u_kevin");
        Assert.False(await lans.RemoveIfAsync(client, "gw_a", "u_kevin", GatewayMember.PendingAdmin, Ct));
        Assert.DoesNotContain(lans.Members["gw_a"].Members, member => member.UserId == "u_kevin");

        // Each removal named the status its row showed.
        Assert.Equal(["DELETE /api/v1/gateways/gw_a/members/u_tom?status=pending_user", "DELETE /api/v1/gateways/gw_a/members/u_kevin?status=pending_admin"],
            Removals(server));
    }
}
