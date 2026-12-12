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
