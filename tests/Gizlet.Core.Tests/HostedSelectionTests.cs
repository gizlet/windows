using System.Net;
using System.Text;
using Gizlet.Core.Publish;
using Gizlet.Core.Sites;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

/// <summary>
/// The shown hosted gizlet and its state: an answer that arrives late, after another gizlet was
/// chosen, after signing out or after a newer answer, is never shown, so no action pairs one
/// gizlet's key with another's build.
/// </summary>
public class HostedSelectionTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;
    static readonly RepoKey A = RepoKey.Parse("gizlet.io/idy/rocket-snail");
    static readonly RepoKey B = RepoKey.Parse("gizlet.io/idy/moon-garden");

    static string State(RepoKey key, int build) => $$"""
        {"repo":"{{key}}","owner":"idy","slug":"{{key.Name}}","id":"io.gizlet.{{key.Name}}","name":"{{key.Name}}","version":"0.2.0","next_build":{{build + 1}},
         "builds":[{"build":{{build}},"tag":"v0.2.0-dev.{{build}}","version":"0.2.0-dev.{{build}}","channel":"dev","status":"ready","role":"latest","promotable":true,"platforms":["windows"]}]}
        """;

    /// <summary>Answers each <c>…/builds</c> request only when the test releases it, in any order.</summary>
    sealed class HeldServer : HttpMessageHandler
    {
        readonly Dictionary<string, Queue<TaskCompletionSource<string>>> held = [];
        readonly Lock gate = new();

        public TaskCompletionSource<string> Next(RepoKey key)
        {
            var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (gate)
            {
                var path = $"/api/v1/gizlets/{key}/manage";
                if (!held.TryGetValue(path, out var queue)) held[path] = queue = new();
                queue.Enqueue(answer);
            }
            return answer;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            TaskCompletionSource<string> answer;
            lock (gate) answer = held[request.RequestUri!.AbsolutePath].Dequeue();
            var json = await answer.Task.WaitAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }

    [Fact]
    public async Task AnAnswerForTheGizletShownBeforeIsDropped()
    {
        var server = new HeldServer();
        var client = new PublishClient(new HttpClient(server), GizletSite.OfficialDefault, "t");
        var selection = new HostedSelection();

        // F5 on A: its state is asked for and is slow to come.
        selection.Select(A);
        var aAnswer = server.Next(A);
        var aTicket = selection.Ask(A);
        var aRequest = client.ManageAsync(A, Ct);

        // B is chosen meanwhile, and its state comes first.
        selection.Select(B);
        Assert.Null(selection.State);
        var bAnswer = server.Next(B);
        var bTicket = selection.Ask(B);
        var bRequest = client.ManageAsync(B, Ct);
        bAnswer.SetResult(State(B, 4));
        Assert.True(selection.Apply(bTicket, await bRequest));

        // A's answer arrives last: it is not shown, and A's build 9 is not one of B's.
        aAnswer.SetResult(State(A, 9));
        var aState = await aRequest;
        Assert.False(selection.Apply(aTicket, aState));
        Assert.Equal(B.ToString(), selection.State!.Repo);
        Assert.Equal(4, selection.State.Builds.Single().Build);
        Assert.False(selection.Shows(B, aState.Builds.Single()));
        Assert.False(selection.Shows(A, aState.Builds.Single()));
        Assert.True(selection.Shows(B, selection.State.Builds.Single()));
    }

    [Fact]
    public async Task AnOlderAnswerForTheSameGizletDoesNotReplaceANewerOne()
    {
        var server = new HeldServer();
        var client = new PublishClient(new HttpClient(server), GizletSite.OfficialDefault, "t");
        var selection = new HostedSelection();
        selection.Select(A);
        var first = server.Next(A);
        var firstTicket = selection.Ask(A);
        var firstRequest = client.ManageAsync(A, Ct);
        var second = server.Next(A);
        var secondTicket = selection.Ask(A);
        var secondRequest = client.ManageAsync(A, Ct);

        second.SetResult(State(A, 11));
        Assert.True(selection.Apply(secondTicket, await secondRequest));
        first.SetResult(State(A, 10));
        Assert.False(selection.Apply(firstTicket, await firstRequest));
        Assert.Equal(11, selection.State!.Builds.Single().Build);
    }

    [Fact]
    public async Task SigningOutDropsEveryAnswerAskedForBefore()
    {
        var server = new HeldServer();
        var client = new PublishClient(new HttpClient(server), GizletSite.OfficialDefault, "t");
        var selection = new HostedSelection();
        selection.Select(A);
        var answer = server.Next(A);
        var ticket = selection.Ask(A);
        var request = client.ManageAsync(A, Ct);
        selection.Reset();
        selection.Select(A);
        answer.SetResult(State(A, 9));
        Assert.False(selection.Apply(ticket, await request));
        Assert.Null(selection.State);
        Assert.NotEqual(ticket.Session, selection.Session);
    }

    [Fact]
    public void AnAnswerAboutAnotherRepositoryIsNotShownAndUpdatesFollowTheShownGizlet()
    {
        var selection = new HostedSelection();
        selection.Select(A);
        var ticket = selection.Ask(A);
        var wrong = System.Text.Json.JsonSerializer.Deserialize<HostedState>(State(B, 3), JsonFile.Options)!;
        Assert.False(selection.Apply(ticket, wrong));
        var right = System.Text.Json.JsonSerializer.Deserialize<HostedState>(State(A, 3), JsonFile.Options)!;
        Assert.True(selection.Apply(ticket, right));
        Assert.True(selection.Update(A, s => s with { Version = "0.3.0" }));
        Assert.Equal("0.3.0", selection.State!.Version);
        Assert.False(selection.Update(B, s => s with { Version = "9.9.9" }));
        selection.Select(B);
        Assert.False(selection.Update(A, s => s with { Version = "9.9.9" }));
        Assert.Null(selection.State);
    }

    [Fact]
    public async Task ManagedListStartsCollapsedAndSearchesByNameAndFullRepository()
    {
        var api = new PublishServer(_ => PublishServer.Json("""
            {"gizlets":[
                {"repo":"gizlet.io/idy/rocket-snail","name":"Rocket Snail","updated_at":"2026-12-10T10:00:00Z","next_build":40},
                {"repo":"github.com/idy/rocket-snail","name":"月港","updated_at":"2026-12-12T10:00:00Z","tag":"v1.2.0-dev.19","release":{"tag":"v1.2.0-dev.19"}},
                {"repo":"github.com/idy/no-access","can_manage":false}
            ]}
            """));
        var list = new HostedSelection();
        list.Load(await api.Client().ListManagedAsync(Ct));
        Assert.Null(list.Key);
        Assert.Null(list.State);
        Assert.Single(api.Requests);
        Assert.Equal(["月港", "Rocket Snail"], list.Search("rocket-SNAIL").Select(g => g.Name));
        var github = Assert.Single(list.Search(" 月 "));
        Assert.Null(github.Stable);
        Assert.Equal(A.ToString(), Assert.Single(list.Search("gizlet.IO/")).Repo);
        Assert.Empty(list.Search("no-access"));
        list.Load([github]);
        Assert.Null(list.Key);
        Assert.Null(list.State);
    }

    [Fact]
    public void UploadRefreshesItsOwnRowWhileAnotherIsOpenAndNeverRestoresAnOldAccount()
    {
        var list = new HostedSelection();
        var projects = new[] { new HostedSummary { Repo = A.ToString() }, new HostedSummary { Repo = B.ToString() } };
        list.Load(projects);
        var stale = list.Ask(A);
        var uploaded = list.Ask(A);
        list.Select(B);
        var other = new HostedState { Repo = B.ToString(), NextBuild = 400 };
        Assert.True(list.Apply(list.Ask(B), other));
        var latest = new HostedBuild { Build = 8, Tag = "v0.1.4-dev.8", CreatedAt = DateTimeOffset.UtcNow };
        var state = new HostedState
        {
            Repo = A.ToString(), StableTag = "v0.1.3", NextBuild = 13,
            Builds = [latest with { Build = 7, CreatedAt = latest.CreatedAt!.Value.AddDays(-1) }, latest],
        };
        Assert.True(list.Apply(uploaded, state));
        Assert.False(list.Apply(stale, state with { Builds = [] }));
        Assert.Same(other, list.State);
        Assert.Null(list.State!.RecentBuild);
        Assert.Equal(8, list.Details(A)!.RecentBuild!.Build);
        Assert.Equal("v0.1.3", list.Details(A)!.EffectiveStableTag);
        var old = list.Ask(A);
        list.Load(projects);
        Assert.False(list.Apply(old, state));
        var previousLogin = list.Ask(A);
        list.Reset();
        list.Load(projects);
        Assert.False(list.Apply(previousLogin, state));
        Assert.Null(list.Details(A));
        Assert.Null(list.Key);
    }

    [Fact]
    public void StableAndPreviousPointersFollowFullTagsAndOnlyEligibleReadyRowsCanMoveStable()
    {
        var state = new HostedState { StableTag = "v0.1.3", PreviousStableTag = "v0.1.2" };
        var dev = new HostedBuild { Build = 7, Tag = "v0.1.3-dev.7", Status = HostedBuild.Ready };
        Assert.True(state.WithPointers(dev).CanSetStable);
        Assert.False(state.WithPointers(dev with { Status = HostedBuild.Checking }).CanSetStable);
        Assert.False(state.WithPointers(dev with { Status = HostedBuild.Failed }).CanSetStable);
        Assert.False(state.WithPointers(dev with { Promotable = false }).CanSetStable);
        var stable = state.WithPointers(dev with { Tag = "v0.1.3" });
        Assert.True(stable.IsStablePointer);
        Assert.False(stable.CanSetStable);
        var previous = state.WithPointers(dev with { Tag = "v0.1.2", Build = 6 });
        Assert.True(previous.IsPreviousStable);
        Assert.True(previous.CanSetStable);
    }

    [Fact]
    public void AMultiLineHostedValueIsReplacedWhole()
    {
        var key = RepoKey.Parse("gizlet.io/idy/rocket-snail");
        Assert.Equal("id = \"x.y\"\nhosted = \"gizlet.io/idy/rocket-snail\"\n[[packages]]\n",
            GizletToml.WithHosted("id = \"x.y\"\nhosted = \"\"\"\ngizlet.io/idy/old-app\"\"\"\n[[packages]]\n", key));
        Assert.Equal("id = \"x.y\"\r\nhosted = \"gizlet.io/idy/rocket-snail\"\r\nname = \"n\"\r\n",
            GizletToml.WithHosted("id = \"x.y\"\r\nhosted = '''gizlet.io/idy/old\r\n'''\r\nname = \"n\"\r\n", key));
        // Already a one-line value: unchanged.
        const string same = "hosted = \"gizlet.io/idy/rocket-snail\"\n";
        Assert.Same(same, GizletToml.WithHosted(same, key));
    }
}
