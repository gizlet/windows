using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

public class StoreMirrorTests
{
    [Theory]
    [InlineData("https://host.example")]
    [InlineData("host.example/api")]
    [InlineData("host.example:443")]
    [InlineData("user@host.example")]
    [InlineData("-host.example")]
    [InlineData("127.0.0.1")]
    public void RejectsValuesOtherThanDomains(string value) => Assert.Null(StoreMirror.Domain(value));

    [Fact]
    public void PersistsAndRestoresTheSource()
    {
        var directory = Directory.CreateTempSubdirectory("gizlet-mirror-");
        try
        {
            var layout = new DataLayout(directory.FullName);
            var mirror = new StoreMirror(layout);
            mirror.Save(" Mirror.Example ");
            Assert.Equal(new Uri("https://mirror.example/api/"), new StoreMirror(layout).Api);

            mirror.Save("");
            Assert.Equal(new Uri("https://gizlet.io/api/"), new StoreMirror(layout).Api);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
