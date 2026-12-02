using Gizlet.Core.Library;

namespace Gizlet.Core.Tests;

public class HostedSessionsTests
{
    [Fact]
    public void ReopeningRecoversTheGameAndIgnoresReusedProcessIds()
    {
        using var temp = new TempDirectory();
        var layout = new DataLayout(temp.Combine("data"));
        new HostedSessions(layout).Remember(716, 12345, "io.gizlet.test");
        var reopened = new HostedSessions(layout);
        Assert.Equal("io.gizlet.test", reopened.Find(716, 12345));
        Assert.Null(reopened.Find(716, 23456));
        Assert.Null(reopened.Find(717, 12345));
    }
}
