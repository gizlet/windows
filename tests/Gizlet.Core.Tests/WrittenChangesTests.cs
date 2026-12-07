using Gizlet.Core.Card;

namespace Gizlet.Core.Tests;

/// <summary>Changes already written to a card, waiting for the handheld, told from the changes made on this PC; and ejecting after a write.</summary>
public class WrittenChangesTests
{
    static PlanChange Install(string id, string version, long size = 1000, string kind = "app") => new()
    {
        Op = PlanChange.Install,
        File = PlanChange.PackageFile(id, version, HandheldTarget.Gnu, "lite"),
        Id = id,
        Version = version,
        Kind = kind,
        Size = size,
        Sha256 = new string('a', 64),
        Repo = "github.com/gizlet/x",
        RepositoryId = 7,
        Channel = "stable",
    };

    static int Count(MemoryCard card, string op)
    {
        lock (card.Operations) return card.Operations.Count(o => o == op);
    }

    /// <summary>A card with a plan written to it: install Live, uninstall hello, update the system to v0.5.1.</summary>
    static async Task<MemoryCard> WrittenAsync(TempDirectory temp)
    {
        var card = FakeCard.Sample();
        card.VerifyHostFiles = false;
        Directory.CreateDirectory(temp.Combine("system"));
        File.WriteAllBytes(temp.Combine("system", "runtime.sqfs"), new byte[4096]);
        using var first = new FakeCard(card);
        await first.Client.OpenAsync();
        var editor = new CardEditor(await first.Client.InfoAsync());
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.1", 41_000_000), temp.Combine("live.gzl"), 50_000_000, "Live"));
        editor.Uninstall("io.gizlet.hello");
        editor.SetSystem(new SystemSource("v0.5.1", temp.Combine("system"), 4096));
        // Before writing, every change is made on this PC.
        Assert.False(editor.OnCard("io.gizlet.live"));
        Assert.False(editor.OnCard("io.gizlet.hello"));
        Assert.False(editor.SystemOnCard);
        Assert.Equal(new ChangeSummary(1, 1, 0, true, 0, 0), editor.Summary);
        await first.Client.StageAsync(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)));
        Assert.True((await first.Client.CloseAsync()).Ok);
        await first.Client.EjectAsync();
        return card;
    }

    [Fact]
    public async Task ChangesOnTheCardAreToldFromChangesMadeHere()
    {
        using var temp = new TempDirectory();
        var card = await WrittenAsync(temp);
        using var again = new FakeCard(card);
        await again.Client.OpenAsync();
        var editor = new CardEditor(await again.Client.InfoAsync());
        // Opened again: all three are on the card, nothing is made here, nothing to write.
        Assert.False(editor.Changed);
        Assert.True(editor.OnCard("io.gizlet.live"));
        Assert.True(editor.OnCard("io.gizlet.hello"));
        Assert.True(editor.SystemOnCard);
        Assert.False(editor.OnCard("io.gizlet.overeaten"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 3, 0), editor.Summary);
        Assert.False(editor.Summary.AnyNew);

        // Undone: taken off the card when changes are written.
        editor.Undo("io.gizlet.hello");
        Assert.True(editor.Changed);
        Assert.False(editor.OnCard("io.gizlet.hello"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 2, 1), editor.Summary);
        // Put back as an uninstall made here, it is the same change the card holds.
        editor.Uninstall("io.gizlet.hello");
        Assert.True(editor.OnCard("io.gizlet.hello"));
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 3, 0), editor.Summary);

        // Replaced by a newer package from this PC: made here, not on the card; nothing taken off.
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.2", 42_000_000), temp.Combine("live2.gzl"), 51_000_000, "Live"));
        Assert.False(editor.OnCard("io.gizlet.live"));
        Assert.Equal(Pending.Install, editor.PendingFor("io.gizlet.live"));
        // A new update of an installed app and a new uninstall, beside them.
        editor.Install(new InstallSource(Install("io.gizlet.overeaten", "1.5.0"), temp.Combine("o.gzl"), 2000, "Overeaten"));
        editor.Uninstall("io.gizlet.emulation-center");
        Assert.Equal(new ChangeSummary(1, 1, 1, false, 2, 0), editor.Summary);
        Assert.True(editor.Summary.AnyNew);

        // A newer system from this PC replaces the one on the card; undone, the card's is taken off.
        editor.SetSystem(new SystemSource("v0.5.2", temp.Combine("system"), 4096));
        Assert.False(editor.SystemOnCard);
        Assert.Equal(new ChangeSummary(1, 1, 1, true, 1, 0), editor.Summary);
        editor.SetSystem(null);
        Assert.Equal(new ChangeSummary(1, 1, 1, false, 1, 1), editor.Summary);
        // The card's own put back: on the card again.
        editor.SetSystem(editor.CardSystem);
        Assert.True(editor.SystemOnCard);
    }

    [Fact]
    public void ACardWithoutAPlanHasNothingOnIt()
    {
        var editor = new CardEditor(new CardInfo { FreeBytes = 1_000_000_000 });
        Assert.False(editor.Changed);
        Assert.Equal(new ChangeSummary(0, 0, 0, false, 0, 0), editor.Summary);
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.1"), @"C:\live.gzl", 2000, "Live"));
        Assert.False(editor.OnCard("io.gizlet.live"));
        Assert.Equal(new ChangeSummary(0, 1, 0, false, 0, 0), editor.Summary);
    }

    [Fact]
    public async Task ABusyEjectIsTriedAgainForAFewSeconds()
    {
        var card = FakeCard.Sample();
        card.EjectFailures = 2;
        using var fake = new FakeCard(card);
        var session = new CardSession(fake.Client) { EjectPatience = TimeSpan.FromSeconds(10), EjectInterval = TimeSpan.FromMilliseconds(20) };
        await session.EjectAsync();
        Assert.True(card.Ejected);
        Assert.Equal(3, Count(card, "eject"));
    }

    [Fact]
    public async Task AnEjectStillBusyIsReportedOnceItsTimeIsUp()
    {
        var card = FakeCard.Sample();
        card.EjectFails = true;
        using var fake = new FakeCard(card);
        var session = new CardSession(fake.Client) { EjectPatience = TimeSpan.FromMilliseconds(300), EjectInterval = TimeSpan.FromMilliseconds(50) };
        var started = Environment.TickCount64;
        var error = await Assert.ThrowsAsync<CardToolException>(session.EjectAsync);
        Assert.Equal(CardToolException.NotEjected, error.Code);
        Assert.True(Count(card, "eject") > 1);
        Assert.True(Environment.TickCount64 - started < 5000);
        Assert.False(card.Ejected);
        // The card stays open: Eject again can work once it is free.
        Assert.False(fake.Client.IsClosed);
        card.EjectFails = false;
        await session.EjectAsync();
        Assert.True(card.Ejected);
    }

    [Fact]
    public async Task OtherEjectFailuresAreNotTriedAgain()
    {
        var card = FakeCard.Sample();
        var fake = new FakeCard(card);
        var session = new CardSession(fake.Client) { EjectPatience = TimeSpan.FromSeconds(10), EjectInterval = TimeSpan.FromMilliseconds(20) };
        fake.Dispose();
        Assert.Equal(CardToolException.Closed, (await Assert.ThrowsAsync<CardToolException>(session.EjectAsync)).Code);
        Assert.Equal(0, Count(card, "eject"));
    }

    /// <summary>A reader for <see cref="EjectAttempts"/>: refuses ejects while busy; the card in it can be swapped.</summary>
    sealed class Reader
    {
        public bool Swapped { get; set; }
        public int BusyFor { get; set; }
        public List<string> Ejects { get; } = [];

        public bool SameCard() => !Swapped;

        public bool Eject()
        {
            Ejects.Add(Swapped ? "swapped card" : "confirmed card");
            return BusyFor-- <= 0;
        }
    }

    [Fact]
    public void ACardSwappedDuringAPauseIsNeverEjected()
    {
        var reader = new Reader { BusyFor = 10 };
        var pauses = 0;
        // The card is swapped during the first pause: no eject is sent after it.
        var outcome = EjectAttempts.Run(reader.SameCard, reader.Eject, () =>
        {
            pauses++;
            reader.Swapped = true;
        }, attempts: 5);
        Assert.Equal(EjectOutcome.CardChanged, outcome);
        Assert.Equal(["confirmed card"], reader.Ejects);
        Assert.Equal(1, pauses);
    }

    [Fact]
    public void TheCardIsCheckedBeforeTheFirstTryAndAfterARefusedOne()
    {
        // Swapped before the eject is asked for: nothing is sent at all.
        var swapped = new Reader { Swapped = true };
        Assert.Equal(EjectOutcome.CardChanged, EjectAttempts.Run(swapped.SameCard, swapped.Eject, () => { }, attempts: 5));
        Assert.Empty(swapped.Ejects);
        // Swapped while a refused try ran: no pause, no further try.
        var during = new Reader { BusyFor = 10 };
        var pauses = 0;
        Assert.Equal(EjectOutcome.CardChanged, EjectAttempts.Run(during.SameCard, () =>
        {
            during.Swapped = true;
            return during.Eject();
        }, () => pauses++, attempts: 5));
        Assert.Single(during.Ejects);
        Assert.Equal(0, pauses);
    }

    [Fact]
    public void ABusyReaderIsTriedAgainThenReported()
    {
        var reader = new Reader { BusyFor = 2 };
        Assert.Equal(EjectOutcome.Ejected, EjectAttempts.Run(reader.SameCard, reader.Eject, () => { }, attempts: 5));
        Assert.Equal(3, reader.Ejects.Count);
        var busy = new Reader { BusyFor = 10 };
        var pauses = 0;
        Assert.Equal(EjectOutcome.Busy, EjectAttempts.Run(busy.SameCard, busy.Eject, () => pauses++, attempts: 5));
        Assert.Equal(5, busy.Ejects.Count);
        Assert.Equal(4, pauses);
        Assert.All(busy.Ejects, e => Assert.Equal("confirmed card", e));
    }

    [Fact]
    public async Task AWrittenCardKeepsItsChangesWhenTheEjectFails()
    {
        // The plan was staged and the card checked before the eject: a failed eject leaves it written.
        using var temp = new TempDirectory();
        var card = FakeCard.Sample();
        card.VerifyHostFiles = false;
        card.EjectFails = true;
        using var fake = new FakeCard(card);
        var session = new CardSession(fake.Client) { EjectPatience = TimeSpan.FromMilliseconds(100), EjectInterval = TimeSpan.FromMilliseconds(20) };
        var editor = new CardEditor(await fake.Client.InfoAsync());
        editor.Install(new InstallSource(Install("io.gizlet.live", "0.9.1"), temp.Combine("live.gzl"), 2000, "Live"));
        await fake.Client.StageAsync(editor.Stage(editor.Plan("test", DateTimeOffset.UtcNow)));
        Assert.True((await session.CloseAsync()).Ok);
        await Assert.ThrowsAsync<CardToolException>(session.EjectAsync);
        var after = new CardEditor(await fake.Client.InfoAsync());
        Assert.True(after.OnCard("io.gizlet.live"));
        Assert.Equal(1, after.Summary.OnCard);
    }
}
