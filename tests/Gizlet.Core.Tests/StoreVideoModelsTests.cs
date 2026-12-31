using System.Text.Json;
using Gizlet.Core.Store;

namespace Gizlet.Core.Tests;

public class StoreVideoModelsTests
{
    [Fact]
    public void StoreGizletDeserializesVideosAndFiltersMp4Only()
    {
        const string json = """
            {
              "repo": "github.com/gizlet/overeaten",
              "id": "io.gizlet.overeaten",
              "name": "Overeaten",
              "video_url": "https://dl.gizway.com/assets/github.com/gizlet/overeaten/~videos/clip1.mp4",
              "videos": [
                {
                  "id": "v1",
                  "url": "https://dl.gizway.com/assets/github.com/gizlet/overeaten/~videos/clip1.mp4",
                  "content_type": "video/mp4",
                  "size": 123456,
                  "title": "Gameplay Highlight",
                  "source": "deep_ai",
                  "duration_ms": 14000,
                  "width": 640,
                  "height": 480,
                  "sort_order": 0
                },
                {
                  "id": "v2",
                  "url": "https://dl.gizway.com/assets/github.com/gizlet/overeaten/~videos/legacy.webm",
                  "content_type": "video/webm",
                  "sort_order": 1
                }
              ]
            }
            """;

        var gizlet = JsonSerializer.Deserialize<StoreGizlet>(json, JsonFile.Options);
        Assert.NotNull(gizlet);
        Assert.Equal("https://dl.gizway.com/assets/github.com/gizlet/overeaten/~videos/clip1.mp4", gizlet.VideoUrl?.AbsoluteUri);
        Assert.Equal(2, gizlet.Videos.Count);
        Assert.Single(gizlet.Mp4Videos);
        Assert.Equal("v1", gizlet.Mp4Videos[0].Id);
        Assert.Equal("Gameplay Highlight", gizlet.Mp4Videos[0].Title);
        Assert.Equal(14000, gizlet.Mp4Videos[0].DurationMs);
    }

    [Fact]
    public void StoreGizletFallsBackToVideoUrlAndHandlesLegacyPayloadsWithoutVideos()
    {
        const string fallbackJson = """
            {
              "repo": "github.com/gizlet/demo",
              "id": "io.gizlet.demo",
              "name": "Demo",
              "video_url": "https://gizlet.io/assets/github.com/gizlet/demo/~videos/main.mp4"
            }
            """;
        var fallback = JsonSerializer.Deserialize<StoreGizlet>(fallbackJson, JsonFile.Options);
        Assert.NotNull(fallback);
        Assert.Single(fallback.Mp4Videos);
        Assert.Equal("https://gizlet.io/assets/github.com/gizlet/demo/~videos/main.mp4", fallback.Mp4Videos[0].Url?.AbsoluteUri);

        const string legacyJson = """{"repo":"github.com/gizlet/old","id":"io.gizlet.old","name":"Old"}""";
        var legacy = JsonSerializer.Deserialize<StoreGizlet>(legacyJson, JsonFile.Options);
        Assert.NotNull(legacy);
        Assert.Null(legacy.VideoUrl);
        Assert.Empty(legacy.Mp4Videos);
    }
}
