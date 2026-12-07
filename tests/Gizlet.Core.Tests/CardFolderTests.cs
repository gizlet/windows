using System.IO.Pipelines;
using Gizlet.Core.Card;

namespace Gizlet.Core.Tests;

/// <summary>The Files tab always has a way out, whatever a folder's listing did.</summary>
public class CardFolderTests
{
    static readonly CardProfile Ming = new("a1b2c3", "Ming");
    static readonly CardProfile Hong = new("d4e5f6", "Hong");

    [Fact]
    public async Task AFolderThatFailsLeavesTheWayBack()
    {
        using var fake = new FakeCard();
        var where = new CardFolderNavigation();
        var token = where.Go(Ming, ["Music", "Gone"]);
        var error = await Assert.ThrowsAsync<CardToolException>(() => fake.Client.ListAsync(Ming.Home(where.Path)));
        Assert.True(where.Fail(token, error.Message));
        Assert.Equal(CardFolderState.Failed, where.State);
        // No file action on it, but Up, every part of the path, another profile and Try again all go.
        Assert.False(where.CanAct(busy: false));
        Assert.True(CardFolderNavigation.CanNavigate(busy: false));
        Assert.Equal(["Music"], where.Parent);
        Assert.Equal(["Ming", "Music", "Gone"], where.Crumbs.Select(c => c.Name));
        Assert.Equal(["", "Music", "Music/Gone"], where.Crumbs.Select(c => string.Join('/', c.Path)));
        // Up lists the parent again.
        var up = where.Go(Ming, where.Parent!);
        Assert.Equal(CardFolderState.Loading, where.State);
        Assert.NotEmpty(await fake.Client.ListAsync(Ming.Home(where.Path)));
        Assert.True(where.Done(up));
        Assert.True(where.CanAct(busy: false));
        Assert.Empty(where.Parent!);
    }

    [Fact]
    public void AnUnreadableHomeCanBeTriedAgainOrLeft()
    {
        var where = new CardFolderNavigation();
        Assert.Null(where.Reload());
        Assert.Empty(where.Crumbs);
        var token = where.Go(Ming, []);
        Assert.True(where.Fail(token, "an I/O error"));
        // Nothing above a home, but the profile's own part lists it again, as does Try again.
        Assert.Null(where.Parent);
        var home = Assert.Single(where.Crumbs);
        Assert.Equal(("Ming", 0), (home.Name, home.Path.Count));
        var again = where.Reload();
        Assert.NotNull(again);
        Assert.Equal(CardFolderState.Loading, where.State);
        Assert.Null(where.Error);
        Assert.True(where.Done(again.Value));
        // Another profile, too.
        Assert.True(where.Done(where.Go(Hong, [])));
        Assert.Equal(Hong, where.Profile);
    }

    [Fact]
    public async Task ACardThatDoesNotAnswerOrClosesIsAFailureNotAWait()
    {
        // A helper that never answers: the listing is given up after its time, and said.
        var silent = new Pipe();
        using var hung = new CardClient(new StreamReader(silent.Reader.AsStream()), TextWriter.Null);
        var where = new CardFolderNavigation();
        var token = where.Go(Ming, []);
        await Assert.ThrowsAsync<TimeoutException>(() => hung.ListAsync(Ming.Home()).WaitAsync(TimeSpan.FromMilliseconds(100), TestContext.Current.CancellationToken));
        Assert.True(where.Fail(token, "the card did not answer in time"));
        Assert.True(CardFolderNavigation.CanNavigate(busy: false));
        Assert.Equal(TimeSpan.FromSeconds(30), CardFolderNavigation.ListTimeout);

        // A card closed in the middle of a listing.
        var waiting = new Pipe();
        var closing = new CardClient(new StreamReader(waiting.Reader.AsStream()), TextWriter.Null);
        var next = where.Go(Ming, ["Music"]);
        var listing = closing.ListAsync(Ming.Home(where.Path));
        closing.Dispose();
        Assert.Equal(CardToolException.Closed, (await Assert.ThrowsAsync<CardToolException>(() => listing)).Code);
        Assert.True(where.Fail(next, "closed"));
        Assert.Empty(where.Parent!);
    }

    [Fact]
    public void ALateListingIsDroppedAndOperationsHoldNavigation()
    {
        var where = new CardFolderNavigation();
        var first = where.Go(Ming, ["Music"]);
        var second = where.Go(Ming, []);
        // The folder left first answers last: neither its entries nor its failure are taken.
        Assert.False(where.Fail(first, "late"));
        Assert.False(where.Done(first));
        Assert.Equal(CardFolderState.Loading, where.State);
        Assert.True(where.Done(second));
        // While a copy or delete runs, nothing else is started; afterwards everything is.
        Assert.False(CardFolderNavigation.CanNavigate(busy: true));
        Assert.False(where.CanAct(busy: true));
        Assert.True(where.CanAct(busy: false));
    }
}
