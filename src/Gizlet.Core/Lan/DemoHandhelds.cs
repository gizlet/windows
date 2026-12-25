using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Lan;

/// <summary>
/// Handhelds that live in memory (<c>GIZLET_DEMO_HANDHELDS=1</c>), for the Launcher's UI check on a
/// machine with no handheld: an account's four handhelds in the four states of the list, and one of
/// them answering the handheld server's requests (apps, files, system, installs) from memory.
/// </summary>
public static class DemoHandhelds
{
    public const string Variable = "GIZLET_DEMO_HANDHELDS";

    public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

    internal static string Key(string name) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("demo:" + name)));

    public static IReadOnlyList<AccountDevice> Devices(DateTimeOffset now) =>
    [
        new()
        {
            Id = "demo-a1b2", ClientId = AccountDevice.HandheldClient, Name = "gizlet-a1b2", Model = "R36S", OsVersion = "0.7.0",
            SignedInAt = now.AddDays(-12), LastActiveAt = now.AddMinutes(-1),
            Lan = new LanInfo { Key = Key("a1b2"), Host = "gizlet-a1b2", Addresses = ["10.0.8.23"], Access = true },
        },
        new()
        {
            Id = "demo-max2", ClientId = AccountDevice.HandheldClient, Name = "yan-max2", Model = "R36MAX2", OsVersion = "0.7.0",
            SignedInAt = now.AddDays(-40), LastActiveAt = now.AddHours(-3),
            Lan = new LanInfo { Key = Key("max2"), Host = "yan-max2", Addresses = ["10.0.8.31"], Access = true },
        },
        new()
        {
            Id = "demo-kid", ClientId = AccountDevice.HandheldClient, Name = "kid-r36s", Model = "R36S", OsVersion = "0.7.0",
            SignedInAt = now.AddDays(-3), LastActiveAt = now.AddMinutes(-20),
            Lan = new LanInfo { Key = Key("kid"), Host = "kid-r36s", Addresses = ["10.0.8.40"], Access = false },
        },
        new()
        {
            Id = "demo-77c0", ClientId = AccountDevice.HandheldClient, Name = "gizlet-77c0", Model = "R36S", OsVersion = "0.6.4",
            SignedInAt = now.AddDays(-90), LastActiveAt = now.AddDays(-2),
        },
        new() { Id = "demo-pc", ClientId = "gizlet-desktop", Name = "Yan's PC", LastActiveAt = now },
    ];

    /// <summary>What looking for them finds: the first on this network, one other handheld not the account's.</summary>
    public static FoundHandhelds Found { get; } = new(new Dictionary<string, HandheldPresence>
    {
        ["demo-a1b2"] = new(PresenceKind.Found, IPAddress.Parse("10.0.8.23")),
        ["demo-max2"] = HandheldPresence.Absent,
    }, 1);

    /// <summary>A handheld server in memory, as <c>gizlet remote serve</c> answers.</summary>
    public static HttpMessageHandler Server() => new DemoServer();

    sealed class DemoServer : HttpMessageHandler
    {
        readonly Lock gate = new();
        readonly List<JsonObject> programs =
        [
            Program("io.gizlet.overeaten", "Overeaten", "1.4.0", "game", "#E8662A", 48_200_000, "github.com/gizlet/overeaten"),
            Program("io.gizlet.lights-on", "Lights On", "0.3.2", "game", "#2F5FD0", 9_400_000, "github.com/gizlet/lights-on"),
            Program("io.gizlet.hop-relay", "Hop Relay", "0.2.0", "game", "#18A06B", 15_100_000, "github.com/gizlet/hop-relay"),
            Program("io.gizlet.recettear", "Recettear", "0.1.1-dev.5", "game", "#7A3E12", 61_000_000, "gizlet.io/idy/recettear-rust"),
            Program("io.gizlet.tailscale", "Tailscale", "1.104.7", "service", "#5B4BB7", 31_000_000, "github.com/gizlet/tailscale", running: true),
        ];

        static JsonObject Program(string id, string name, string version, string kind, string color, long size, string? source, bool running = false)
        {
            var program = new JsonObject { ["id"] = id, ["name"] = name, ["version"] = version, ["kind"] = kind, ["color"] = color, ["size"] = size, ["source"] = source };
            if (kind == "service")
            {
                program["state"] = running ? "running" : "stopped";
                program["running"] = running;
                program["boot"] = true;
                program["unit"] = $"gizlet-service-{id}.service";
            }
            return program;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
            var path = request.RequestUri!.AbsolutePath;
            var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var json = body is { Length: > 0 } && body.TrimStart().StartsWith('{') ? JsonNode.Parse(body) as JsonObject : null;
            var method = request.Method.Method;
            switch (method, path)
            {
                case ("GET", "/lan/v1/challenge"):
                    return Json(new JsonObject { ["nonce"] = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)) });
                case ("POST", "/lan/v1/session"):
                    return Json(new JsonObject { ["token"] = "demo-session", ["expires_in"] = 43200 });
                case ("DELETE", "/lan/v1/session"):
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                case ("GET", "/api/info"):
                    return Json(JsonNode.Parse("""
                        {"device":"gizlet-a1b2","urls":["http://10.0.8.23"],"local":"http://gizlet-a1b2.local",
                         "places":[{"id":"home","path":"/home"},{"id":"tf2","path":"/media/tf2"},{"id":"profile","path":"/profile"},{"id":"device","path":"/data/device"},{"id":"root","path":"/"}],
                         "uploads":"/data/device/remote-uploads",
                         "system":{"base":"v0.7.0","launcher":"v0.7.0","runtime":"runtime-1-20261201","channel":"stable","os":"Gizlet OS 0.7.0","model":"R36S","kernel":"6.12.40",
                           "gizlet_os":true,"storage":[{"id":"data","path":"/data","fs":"ext4","free":5120000000,"total":7800000000},{"id":"tf2","path":"/media/tf2","fs":"exfat","free":41200000000,"total":63800000000}],
                           "battery":{"percent":82,"charging":false}}}
                        """)!);
                case ("GET", "/api/file") when (query["path"] ?? "").EndsWith("/store/origins.json", StringComparison.Ordinal):
                    // Recettear follows the dev channel, so the Apps tab marks it Dev.
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("""
                            {"io.gizlet.recettear":{"repo":"gizlet.io/idy/recettear-rust","version":"0.1.1-dev.5","tag":"v0.1.1-dev.5","sha256":"00","channel":"dev"}}
                            """),
                    };
                case ("GET", "/api/apps"):
                    lock (gate) return Json(new JsonObject { ["programs"] = new JsonArray([.. programs.Select(p => (JsonNode)p.DeepClone())]) });
                case ("GET", "/api/list"):
                    return Json(Folder(query["path"] ?? "/"));
                case ("POST", "/api/uploads"):
                    return Json(new JsonObject { ["id"] = "demo-upload", ["path"] = json?["path"]?.GetValue<string>(), ["offset"] = 0 }, HttpStatusCode.Created);
                case ("PUT", "/api/uploads/demo-upload"):
                    return Json(new JsonObject { ["offset"] = request.Content?.Headers.ContentRange?.To + 1 ?? 0, ["done"] = true });
                case (_, "/api/uploads/demo-upload"):
                    return Json(new JsonObject { ["offset"] = 0, ["done"] = true });
                case ("POST", "/api/install"):
                {
                    var file = Path.GetFileNameWithoutExtension(json?["path"]?.GetValue<string>() ?? "package");
                    var installed = new JsonObject { ["id"] = "io.gizlet.demo", ["name"] = file, ["version"] = "1.0.0", ["kind"] = "app", ["updated"] = false };
                    lock (gate) programs.Add(Program("io.gizlet.demo", file, "1.0.0", "app", "#3563E9", 1_000_000, null));
                    return Json(installed);
                }
                case ("POST", _) when path.StartsWith("/api/apps/", StringComparison.Ordinal) && path.EndsWith("/uninstall", StringComparison.Ordinal):
                {
                    var id = Uri.UnescapeDataString(path["/api/apps/".Length..^"/uninstall".Length]);
                    string name;
                    lock (gate)
                    {
                        var program = programs.FirstOrDefault(p => p["id"]?.GetValue<string>() == id);
                        if (program is null) return Json(new JsonObject { ["code"] = "failed", ["message"] = $"{id} is not installed" }, HttpStatusCode.UnprocessableEntity);
                        programs.Remove(program);
                        name = program["name"]?.GetValue<string>() ?? id;
                    }
                    return Json(new JsonObject { ["removed"] = name });
                }
                case ("POST", "/api/mkdir"):
                    return Json(new JsonObject(), HttpStatusCode.Created);
                case ("POST", "/api/delete"):
                    return Json(new JsonObject { ["deleted"] = (json?["paths"] as JsonArray)?.Count ?? 0 });
                case ("POST", "/api/system/runtime" or "/api/system/launcher"):
                    return Json(new JsonObject { ["output"] = "Updated." });
                case ("POST", "/api/system/restart-launcher" or "/api/system/reboot"):
                    return Json(new JsonObject(), HttpStatusCode.Accepted);
                case ("GET", "/api/logs"):
                {
                    var unit = query["unit"];
                    var text = string.Equals(unit, HandheldLogs.SessionUnit, StringComparison.Ordinal)
                        ? string.Join('\n', Enumerable.Range(0, 20).Select(i =>
                            i == 0 ? "[launcher] ready" : $"[app] overeaten tick {i}"))
                        : string.Join('\n', Enumerable.Range(0, 40).Select(i =>
                            $"Dec 10 13:{i / 6 + 40:00}:{i * 7 % 60:00} gizlet-a1b2 gizlet-launcher[612]: {(i % 5 == 0 ? "Wi-Fi access: Yan's PC connected" : $"frame {i * 60} in 16.6 ms")}"));
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(text, Encoding.UTF8, "text/plain"),
                    };
                }
                default:
                    return Json(new JsonObject { ["code"] = "not_found", ["message"] = "no such request" }, HttpStatusCode.NotFound);
            }
        }

        static JsonObject Folder(string path)
        {
            static JsonObject Dir(string name, int items) => new() { ["name"] = name, ["dir"] = true, ["items"] = items, ["modified"] = "2026-12-09T08:00:00Z", ["special"] = false };
            static JsonObject File(string name, long size) => new() { ["name"] = name, ["dir"] = false, ["size"] = size, ["modified"] = "2026-12-10T05:21:00Z", ["special"] = false };
            JsonArray entries = path.TrimEnd('/') switch
            {
                "/home" => [Dir("Screenshots", 12), Dir("Music", 4), Dir("roms", 37), File("notes.txt", 2_140), File("save-backup.zip", 4_800_000)],
                "/home/Screenshots" => [File("overeaten-2026-12-09.png", 412_000), File("lights-on-2026-12-08.png", 388_000)],
                "/media/tf2" => [Dir("roms", 210), Dir("videos", 6)],
                "" => [Dir("data", 6), Dir("home", 5), Dir("media", 1), Dir("usr", 9)],
                _ => [],
            };
            return new JsonObject
            {
                ["path"] = path.Length == 0 ? "/" : path,
                ["entries"] = entries,
                ["fs"] = path.StartsWith("/media/tf2", StringComparison.Ordinal) ? "exfat" : "ext4",
                ["free"] = 5_120_000_000,
                ["total"] = 7_800_000_000,
                ["readonly"] = path.TrimEnd('/').Length == 0,
            };
        }

        static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) => new(status)
        {
            Content = new StringContent(node.ToJsonString(new JsonSerializerOptions { WriteIndented = false }), Encoding.UTF8, "application/json"),
        };
    }
}
