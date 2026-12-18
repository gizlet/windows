using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Card;

/// <summary>
/// A card that lives in memory and answers the card helper's protocol as gizlet-card and the
/// helper do: for tests, and for the Launcher's UI checks (<c>GIZLET_DEMO_CARDS</c>), which have no
/// card to open. It never touches a disk; <c>get</c> and <c>put</c> copy real files of this PC.
/// </summary>
public sealed class MemoryCard
{
    sealed class Node
    {
        public Dictionary<string, Node>? Children { get; init; }
        public byte[] Data { get; set; } = [];
        public DateTimeOffset Modified { get; set; } = DateTimeOffset.UtcNow;
        public bool IsDirectory => Children is not null;
        public long Bytes => Children?.Values.Sum(c => c.Bytes) ?? Data.Length;
    }

    readonly Dictionary<string, Node> homes = new(StringComparer.Ordinal);

    public long Capacity { get; set; } = 32_000_000_000;
    /// <summary>What the system and installed packages take.</summary>
    public long Baseline { get; set; } = 900_000_000;
    public string State { get; set; } = CardOpenState.Clean;
    public bool Writable { get; set; } = true;
    public bool CheckOk { get; set; } = true;
    public bool VerifyHostFiles { get; set; } = true;
    /// <summary>A pause before each progress step, so a UI shows them.</summary>
    public TimeSpan Step { get; set; }
    public List<(string Kind, JsonObject Manifest)> Packages { get; } = [];
    public JsonObject Origins { get; } = [];
    public Dictionary<string, JsonObject> RuntimeOrigins { get; } = new(StringComparer.Ordinal);
    public JsonObject? Info { get; set; }
    public JsonObject? Plan { get; set; }
    public JsonObject? Results { get; set; }
    public Dictionary<string, long> Inbox { get; } = new(StringComparer.Ordinal);
    /// <summary>The SHA-256 of each inbox file staged, for checking kept entries.</summary>
    public Dictionary<string, string> InboxSha { get; } = new(StringComparer.Ordinal);
    public List<CardProfile> Profiles { get; } = [];
    /// <summary>Every operation asked for, in order.</summary>
    public List<string> Operations { get; } = [];
    public bool SystemWritten { get; private set; }
    public bool ImageWritten { get; private set; }
    public bool Ejected { get; private set; }
    /// <summary>Eject fails as when Windows cannot lock a volume or the reader refuses.</summary>
    public bool EjectFails { get; set; }
    /// <summary>Free and total bytes reported for a freshly formatted exFAT p4 (<c>GIZLETDATA</c>) on <c>write</c>, when simulating a <c>storage-v2</c> image.</summary>
    public long? WrittenUserDataFreeBytes { get; set; }
    public long? WrittenUserDataTotalBytes { get; set; }
    /// <summary>Eject fails this many more times, as when a volume is busy for a moment, then works.</summary>
    public int EjectFailures { get; set; }
    /// <summary>What each installed package's folder takes, by ID: <c>info</c>'s <c>bytes</c>, and taken from the free space.</summary>
    public Dictionary<string, long> PackageBytes { get; } = new(StringComparer.Ordinal);
    /// <summary>Hosted asset slot names currently installed on the card per app ID (gizlet-card 0.6.0+ <c>installed_assets</c>).</summary>
    public Dictionary<string, SortedSet<string>> InstalledAssets { get; } = new(StringComparer.Ordinal);
    /// <summary>The manifest of a package waiting in the inbox, for <c>install</c> from it; without one, it is made from the file's name.</summary>
    public Dictionary<string, JsonObject> InboxManifests { get; } = new(StringComparer.Ordinal);
    /// <summary>The profile the handheld starts next (<c>device/boot-profile</c>); the first profile when null.</summary>
    public string? BootProfile { get; set; }
    /// <summary>The apps installs starred, by profile, or under <c>device</c> on a card without one.</summary>
    public Dictionary<string, List<string>> Stars { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// The <c>stage</c> request of this number (1 for the first) fails once it has changed the inbox, as when
    /// reading it back finds a file that differs; 0 for none.
    /// </summary>
    public int StageFailsAt { get; set; }
    int stages;
    /// <summary>Installs of these IDs are refused with the code given, as gizlet-card refuses a package.</summary>
    public Dictionary<string, string> InstallFails { get; } = new(StringComparer.Ordinal);
    /// <summary>Installs of these IDs with <c>reuse: true</c> assets fail once with <see cref="CardToolException.ReuseInvalid"/>.</summary>
    public HashSet<string> ReuseFails { get; } = new(StringComparer.Ordinal);

    public long FreeBytes => Capacity - Baseline - Inbox.Values.Sum() - homes.Values.Sum(h => h.Bytes) - PackageBytes.Values.Sum();

    string? BootProfileId => BootProfile ?? Profiles.FirstOrDefault()?.Id;

    public void AddPackage(string kind, string id, string name, string version, string? category = null, string? repo = null, long? repositoryId = 0, string channel = "stable", long bytes = 0,
        string? runner = null, IReadOnlyList<string>? runtimes = null, string? rootfs = null, IReadOnlyList<Packages.ManifestAsset>? assets = null,
        IReadOnlyCollection<string>? installedAssets = null)
    {
        var schema5 = assets is { Count: > 0 } && assets.Any(a => a.NeedsSchema5);
        var manifest = new JsonObject
        {
            ["schema"] = schema5 ? 5 : assets is { Count: > 0 } ? 4 : (kind == "runtime" || runner is not null || (runtimes?.Count ?? 0) > 0) ? 3 : 2,
            ["kind"] = kind,
            ["id"] = id,
            ["name"] = name,
            ["version"] = version,
            ["category"] = category,
        };
        if (kind == "runtime") manifest["rootfs"] = rootfs ?? "rootfs.squashfs";
        if (runner is not null) manifest["runner"] = runner;
        if (runtimes is { Count: > 0 }) manifest["runtimes"] = new JsonArray(runtimes.Select(r => (JsonNode)r).ToArray());
        if (assets is { Count: > 0 }) manifest["assets"] = AssetsToJson(assets, schema5);
        Packages.Add((kind, manifest));
        var installedHosted = new SortedSet<string>(StringComparer.Ordinal);
        if (assets is { Count: > 0 })
        {
            if (installedAssets is not null)
            {
                foreach (var n in installedAssets) installedHosted.Add(n);
            }
            else
            {
                foreach (var a in assets.Where(a => a.Download && a.Required)) installedHosted.Add(a.Name);
            }
            InstalledAssets[id] = installedHosted;
        }
        if (repo is not null)
        {
            var origin = new JsonObject { ["repo"] = repo, ["repository_id"] = repositoryId, ["tag"] = "v" + version, ["channel"] = channel };
            var originAssets = assets?.Where(a => a.Download && installedHosted.Contains(a.Name)).ToList();
            if (originAssets is { Count: > 0 }) origin["assets"] = AssetsToJson(originAssets, schema5: false);
            if (kind == "runtime") RuntimeOrigins[id] = origin;
            else Origins[id] = origin;
        }
        PackageBytes[id] = bytes;
    }

    static JsonArray AssetsToJson(IEnumerable<Packages.ManifestAsset> assets, bool schema5 = false) =>
        new(assets.Select(a => (JsonNode)a.ToJsonObject(schema5)).ToArray());

    public void AddProfile(string id, string name)
    {
        Profiles.Add(new CardProfile(id, name));
        homes[id] = new Node { Children = new(StringComparer.Ordinal) };
    }

    /// <summary>Adds a file (or, with null contents, a folder) under a profile's home.</summary>
    public void AddFile(string profile, string path, byte[]? contents, DateTimeOffset? modified = null)
    {
        var node = homes[profile];
        var parts = path.Split('/');
        for (var i = 0; i < parts.Length; i++)
        {
            var last = i == parts.Length - 1;
            if (!node.Children!.TryGetValue(parts[i], out var next))
            {
                next = last && contents is not null ? new Node { Data = contents } : new Node { Children = new(StringComparer.Ordinal) };
                node.Children[parts[i]] = next;
            }
            if (modified is { } when) next.Modified = when;
            node = next;
        }
    }

    /// <summary>Answers requests from <paramref name="input"/> until it ends.</summary>
    public async Task ServeAsync(TextReader input, TextWriter output, CancellationToken cancellationToken = default)
    {
        while (await input.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
        {
            CardRelay.Request request;
            try
            {
                request = CardRelay.Parse(line, OperatingSystem.IsWindows());
            }
            catch (FormatException e)
            {
                await output.WriteLineAsync(CardRelay.Error(0, CardToolException.Invalid, e.Message)).ConfigureAwait(false);
                continue;
            }
            if (request.Op == "abort") continue;
            lock (Operations) Operations.Add(request.Op);
            string answer;
            try
            {
                var result = await AnswerAsync(request, async (done, total, name) =>
                {
                    if (Step > TimeSpan.Zero) await Task.Delay(Step, cancellationToken).ConfigureAwait(false);
                    await output.WriteLineAsync(CardRelay.Progress(request.Id, done, total, name)).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);
                answer = CardRelay.Ok(request.Id, result);
            }
            catch (CardToolException e)
            {
                var error = new JsonObject { ["code"] = e.Code, ["message"] = e.Message };
                if (e.Needed is { } needed) error["needed"] = needed;
                if (e.Free is { } free) error["free"] = free;
                answer = new JsonObject { ["id"] = request.Id, ["ok"] = false, ["error"] = error }.ToJsonString();
            }
            await output.WriteLineAsync(answer).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    async Task<JsonNode?> AnswerAsync(CardRelay.Request request, Func<long, long, string, Task> progress)
    {
        bool Writes() => request.Op is "stage" or "install" or "uninstall" or "asset_add" or "asset_remove" or "put" or "rm";
        if (Writes() && !Writable) throw new CardToolException(CardToolException.Forbidden, "read-only");
        switch (request.Op)
        {
            case "open":
                return new JsonObject { ["state"] = State, ["writable"] = Writable, ["free_bytes"] = FreeBytes, ["block_size"] = 4096, ["uuid"] = "cef58f4f-a7a3-40ac-9cb3-bd8d89aab65f" };
            case "info":
                var dependents = ComputeRuntimeDependents();
                return new JsonObject
                {
                    ["free_bytes"] = FreeBytes,
                    ["packages"] = new JsonArray(Packages.Select(p =>
                    {
                        var pkgId = Nodes.Text(p.Manifest["id"]) ?? "";
                        var obj = new JsonObject
                        {
                            ["kind"] = p.Kind,
                            ["id"] = p.Manifest["id"]!.DeepClone(),
                            ["manifest"] = p.Manifest.DeepClone(),
                            ["bytes"] = PackageBytes.GetValueOrDefault(pkgId),
                        };
                        if (p.Kind == "runtime")
                        {
                            if (RuntimeOrigins.TryGetValue(pkgId, out var rtOrigin)) obj["origin"] = rtOrigin.DeepClone();
                            obj["dependents"] = new JsonArray(dependents.GetValueOrDefault(pkgId, []).Select(d => (JsonNode)d).ToArray());
                        }
                        if (InstalledAssets.TryGetValue(pkgId, out var instAssets))
                        {
                            obj["installed_assets"] = new JsonArray(instAssets.Select(a => (JsonNode)a).ToArray());
                        }
                        return (JsonNode)obj;
                    }).ToArray()),
                    ["origins"] = Origins.DeepClone(),
                    ["info"] = Info?.DeepClone(),
                    ["plan"] = Plan?.DeepClone(),
                    ["results"] = Results?.DeepClone(),
                    ["inbox"] = new JsonArray(Inbox.Select(e => (JsonNode)new JsonObject { ["name"] = e.Key, ["bytes"] = e.Value })
                        .Concat(Plan is null ? [] : [new JsonObject { ["name"] = "plan.json", ["bytes"] = Plan.ToJsonString().Length }])
                        .Concat(Results is null ? [] : [new JsonObject { ["name"] = "results.json", ["bytes"] = Results.ToJsonString().Length }]).ToArray()),
                    ["profiles"] = new JsonArray(Profiles.Select(p => (JsonNode)new JsonObject { ["id"] = p.Id, ["name"] = p.Name }).ToArray()),
                    ["boot_profile"] = BootProfileId,
                };
            case "check" or "close":
                var check = new JsonObject { ["ok"] = CheckOk, ["problems"] = new JsonArray(CheckOk ? [] : [(JsonNode)"block bitmap differences"]) };
                return request.Op == "check" ? check : new JsonObject { ["check"] = check };
            case "stage":
                return await StageAsync(request.Body, progress).ConfigureAwait(false);
            case "install":
                return await InstallAsync(request.Body, progress).ConfigureAwait(false);
            case "uninstall":
                var app = request.Text(InstallRequest.AppKey)!;
                var wantKind = request.Text("kind");
                if (wantKind is not null && wantKind is not ("app" or "service" or "runtime"))
                    throw new CardToolException(CardToolException.Invalid, "kind must be app, service, or runtime");
                if (wantKind == "service") throw new CardToolException(CardToolException.Unsupported, "a service is uninstalled by the handheld");
                var removing = Packages.FindIndex(p => Nodes.Text(p.Manifest["id"]) == app);
                if (removing < 0) return new JsonObject { ["removed"] = false };
                var removingKind = Packages[removing].Kind;
                if (wantKind is not null && wantKind != removingKind)
                    throw new CardToolException(CardToolException.Invalid, $"{app} is a {removingKind}, not a {wantKind}");
                if (removingKind == "service") throw new CardToolException(CardToolException.Unsupported, "a service is uninstalled by the handheld");
                if (removingKind == "runtime")
                {
                    var deps = ComputeRuntimeDependents().GetValueOrDefault(app, []);
                    if (deps.Count > 0) throw new CardToolException(CardToolException.Invalid, $"{app} is required by {string.Join(", ", deps)}");
                }
                Packages.RemoveAt(removing);
                PackageBytes.Remove(app);
                InstalledAssets.Remove(app);
                if (removingKind == "runtime") RuntimeOrigins.Remove(app);
                else Origins.Remove(app);
                var gcRuntimes = removingKind == "runtime" ? [] : CollectUnusedRuntimes();
                var uninstallResult = new JsonObject { ["removed"] = true };
                if (gcRuntimes.Count > 0) uninstallResult["gc_runtimes"] = new JsonArray(gcRuntimes.Select(r => (JsonNode)r).ToArray());
                return uninstallResult;
            case "asset_add":
                return await AssetAddAsync(request.Body, progress).ConfigureAwait(false);
            case "asset_remove":
                return AssetRemove(request.Body);
            case "ls":
                var folder = Find(request.Text("path")!);
                if (!folder.IsDirectory) throw new CardToolException(CardToolException.Invalid, "not a folder");
                return new JsonObject
                {
                    ["entries"] = new JsonArray(folder.Children!.Select(c => (JsonNode)new JsonObject
                    {
                        ["name"] = c.Key,
                        ["type"] = c.Value.IsDirectory ? "dir" : "file",
                        ["bytes"] = c.Value.IsDirectory ? 0 : c.Value.Bytes,
                        ["mtime"] = c.Value.Modified.ToUnixTimeSeconds(),
                    }).ToArray()),
                };
            case "get":
                var (files, bytes) = Export(Find(request.Text("path")!), request.Text("dest")!);
                await progress(bytes, bytes, Path.GetFileName(request.Text("dest")!)).ConfigureAwait(false);
                return new JsonObject { ["files"] = files, ["bytes"] = bytes, ["skipped"] = 0 };
            case "put":
                return await PutAsync(request.Text("src")!, request.Text("path")!, progress).ConfigureAwait(false);
            case "rm":
                var (parent, name) = Parent(request.Text("path")!);
                if (!parent.Children!.Remove(name)) throw new CardToolException(CardToolException.NotFound, name);
                return new JsonObject();
            case "system":
                foreach (var stage in new[] { "checking", "writing", "verifying" })
                {
                    await progress(0, 1, stage).ConfigureAwait(false);
                    await progress(1, 1, stage).ConfigureAwait(false);
                }
                SystemWritten = true;
                return new JsonObject();
            case "write":
                foreach (var stage in new[] { "checking", "writing", "verifying" }) await progress(1, 1, stage).ConfigureAwait(false);
                ImageWritten = true;
                // A new card: no apps, no inbox, no profiles until the handheld first starts.
                Packages.Clear();
                PackageBytes.Clear();
                InstalledAssets.Clear();
                Origins.Clear();
                RuntimeOrigins.Clear();
                Inbox.Clear();
                InboxSha.Clear();
                InboxManifests.Clear();
                Stars.Clear();
                Profiles.Clear();
                homes.Clear();
                BootProfile = null;
                Plan = Results = Info = null;
                var writeResult = new JsonObject();
                if (WrittenUserDataFreeBytes is { } userFree) writeResult["user_data_free_bytes"] = userFree;
                if (WrittenUserDataTotalBytes is { } userTotal) writeResult["user_data_total_bytes"] = userTotal;
                return writeResult;
            case "eject":
                if (EjectFails || (EjectFailures > 0 && EjectFailures-- > 0)) throw new CardToolException(CardToolException.NotEjected, "Windows could not eject the card");
                Ejected = true;
                return new JsonObject { ["ejected"] = true };
            default:
                throw new CardToolException(CardToolException.Unsupported, request.Op);
        }
    }

    /// <summary>
    /// As gizlet-card stages: every install the plan names must be one of <c>files</c> (same size and
    /// SHA-256) and the system change one of <c>dirs</c>; an entry without <c>src</c> keeps what the
    /// inbox has (<c>not_found</c>, <c>checksum</c>); host files are checked; then whatever the request
    /// does not name is deleted.
    /// </summary>
    async Task<JsonNode> StageAsync(JsonObject body, Func<long, long, string, Task> progress)
    {
        var number = ++stages;
        var files = body["files"]!.AsArray().OfType<JsonObject>().ToList();
        var dirs = body["dirs"]!.AsArray().OfType<JsonObject>().ToList();
        var plan = body["plan"] as JsonObject;
        var planSchema = plan is null ? InboxPlan.Schema : Nodes.Number(plan["schema"]) ?? 0;
        if (plan is not null && planSchema is not (InboxPlan.Schema or InboxPlan.SplitSchema or InboxPlan.AssetOpsSchema))
            throw new CardToolException(CardToolException.Invalid, $"unsupported plan schema {planSchema}");
        foreach (var change in (plan?["changes"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var op = Nodes.Text(change["op"]);
            if (op == PlanChange.Install)
            {
                if (!files.Any(f => Nodes.Text(f["name"]) == Nodes.Text(change["file"]) && Nodes.Number(f["size"]) == Nodes.Number(change["size"]) && Nodes.Text(f["sha256"]) == Nodes.Text(change["sha256"])))
                    throw new CardToolException(CardToolException.Invalid, $"the plan's {Nodes.Text(change["file"])} is not one of files");
                if (change["assets"] is JsonArray changeAssets)
                {
                    if (planSchema < InboxPlan.SplitSchema)
                        throw new CardToolException(CardToolException.Invalid, "assets require plan schema 2");
                    foreach (var asset in changeAssets.OfType<JsonObject>())
                    {
                        if (Nodes.Text(asset["file"]) is { } assetFile
                            && !files.Any(f => Nodes.Text(f["name"]) == assetFile && Nodes.Number(f["size"]) == Nodes.Number(asset["size"]) && Nodes.Text(f["sha256"]) == Nodes.Text(asset["sha256"])))
                        {
                            throw new CardToolException(CardToolException.Invalid, $"the plan's {assetFile} is not one of files");
                        }
                    }
                }
            }
            if (op is PlanChange.AssetAdd or PlanChange.AssetRemove)
            {
                if (planSchema < InboxPlan.AssetOpsSchema)
                    throw new CardToolException(CardToolException.Invalid, $"{op} requires plan schema 3");
                if (op == PlanChange.AssetAdd)
                {
                    var assetObj = change["asset"] as JsonObject ?? change;
                    var aFile = Nodes.Text(assetObj["file"]);
                    if (aFile is null || !files.Any(f => Nodes.Text(f["name"]) == aFile && Nodes.Number(f["size"]) == Nodes.Number(assetObj["size"]) && string.Equals(Nodes.Text(f["sha256"]), Nodes.Text(assetObj["sha256"]), StringComparison.OrdinalIgnoreCase)))
                        throw new CardToolException(CardToolException.Invalid, $"the plan's {aFile} is not one of files");
                }
            }
            if (op == PlanChange.System && !dirs.Any(d => Nodes.Text(d["name"]) == Nodes.Text(change["dir"])))
                throw new CardToolException(CardToolException.Invalid, $"the plan's {Nodes.Text(change["dir"])} is not one of dirs");
        }
        foreach (var file in files)
        {
            var name = Nodes.Text(file["name"])!;
            if (file["src"] is null)
            {
                if (!Inbox.TryGetValue(name, out var bytes)) throw new CardToolException(CardToolException.NotFound, name);
                if (bytes != Nodes.Number(file["size"]) || InboxSha.GetValueOrDefault(name) is { } sha && sha != Nodes.Text(file["sha256"])) throw new CardToolException(CardToolException.Checksum, name);
                continue;
            }
            if (!VerifyHostFiles) continue;
            var src = Nodes.Text(file["src"])!;
            if (!File.Exists(src) || new FileInfo(src).Length != Nodes.Number(file["size"])) throw new CardToolException(CardToolException.Checksum, src);
            await using var stream = File.OpenRead(src);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false)) != Nodes.Text(file["sha256"])) throw new CardToolException(CardToolException.Checksum, src);
        }
        foreach (var dir in dirs.Where(d => d["src"] is null))
        {
            if (!Inbox.ContainsKey(Nodes.Text(dir["name"])!)) throw new CardToolException(CardToolException.NotFound, Nodes.Text(dir["name"])!);
        }
        var copied = files.Where(f => f["src"] is not null).ToList();
        var dirBytes = dirs.Where(d => d["src"] is not null)
            .ToDictionary(d => Nodes.Text(d["name"])!, d => Directory.Exists(Nodes.Text(d["src"])) ? OsBytes(Nodes.Text(d["src"])!) : 72_000_000);
        var adding = copied.Sum(f => Nodes.Number(f["size"]) ?? 0) + dirBytes.Values.Sum();
        if (adding > FreeBytes) throw new CardToolException(CardToolException.NoSpace, "no space") { Needed = adding, Free = FreeBytes };
        long done = 0;
        foreach (var file in copied)
        {
            var name = Nodes.Text(file["name"])!;
            var size = Nodes.Number(file["size"]) ?? 0;
            await progress(done, adding, name).ConfigureAwait(false);
            Inbox[name] = size;
            InboxSha[name] = Nodes.Text(file["sha256"])!;
            done += size;
        }
        foreach (var (name, bytes) in dirBytes)
        {
            await progress(done, adding, name).ConfigureAwait(false);
            Inbox[name] = bytes;
            done += bytes;
        }
        Plan = plan?.DeepClone() as JsonObject;
        var named = files.Concat(dirs).Select(e => Nodes.Text(e["name"])).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var name in Inbox.Keys.Where(n => !named.Contains(n)).ToList())
        {
            Inbox.Remove(name);
            InboxSha.Remove(name);
        }
        await progress(adding, adding, "plan.json").ConfigureAwait(false);
        if (number == StageFailsAt) throw new CardToolException(CardToolException.Io, "reading the inbox back failed");
        return new JsonObject { ["written"] = adding, ["verified"] = true };
    }

    static long OsBytes(string folder) => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);

    /// <summary>
    /// As gizlet-card installs an app: the source checked (size and SHA-256), the package read as the
    /// handheld reads it (a file of this PC that is there; else its manifest is made from its name), a
    /// service refused, the origin rule, then the space it takes unpacked beside the version it replaces.
    /// </summary>
    async Task<JsonNode> InstallAsync(JsonObject body, Func<long, long, string, Task> progress)
    {
        var id = Nodes.Text(body[InstallRequest.AppKey])!;
        var size = Nodes.Number(body["size"]) ?? 0;
        var sha = Nodes.Text(body["sha256"])!;
        JsonObject manifest;
        long unpacked;
        string name;
        if (Nodes.Text(body["inbox"]) is { } inboxName)
        {
            if (!Inbox.TryGetValue(inboxName, out var bytes)) throw new CardToolException(CardToolException.NotFound, inboxName);
            if (bytes != size || InboxSha.GetValueOrDefault(inboxName) is { } known && known != sha) throw new CardToolException(CardToolException.Checksum, inboxName);
            manifest = InboxManifests.GetValueOrDefault(inboxName)?.DeepClone() as JsonObject ?? ManifestFromName(id, inboxName);
            unpacked = bytes * 2;
            name = inboxName;
        }
        else
        {
            var src = Nodes.Text(body["src"])!;
            name = Path.GetFileName(src);
            if (VerifyHostFiles)
            {
                if (!File.Exists(src) || new FileInfo(src).Length != size) throw new CardToolException(CardToolException.Checksum, src);
                await using var stream = File.OpenRead(src);
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false)) != sha) throw new CardToolException(CardToolException.Checksum, src);
            }
            if (File.Exists(src))
            {
                HandheldPackageInfo package;
                try
                {
                    package = HandheldPackage.Read(src, HandheldTarget.Of(Info is null ? null : CardInfo.Parse(new JsonObject { ["info"] = Info.DeepClone() }).Device));
                }
                catch (GizletException e)
                {
                    throw new CardToolException(e.Error switch
                    {
                        GizletError.HandheldWrongTarget => CardToolException.Target,
                        GizletError.HandheldNeedsFull => CardToolException.Tier,
                        _ => CardToolException.Invalid,
                    }, e.Message);
                }
                if (package.Id != id) throw new CardToolException(CardToolException.Invalid, $"the package is {package.Id}");
                manifest = new JsonObject
                {
                    ["schema"] = package.Schema,
                    ["kind"] = package.Kind, ["id"] = package.Id, ["name"] = package.Name,
                    ["names"] = new JsonObject(package.Names.Select(n => KeyValuePair.Create(n.Key, (JsonNode?)n.Value))),
                    ["version"] = package.Version, ["category"] = package.Category, ["color"] = package.Color, ["target"] = package.Target, ["tier"] = package.Tier,
                };
                if (package.Rootfs is not null) manifest["rootfs"] = package.Rootfs;
                if (package.Runner is not null) manifest["runner"] = package.Runner;
                if (package.Runtimes.Count > 0) manifest["runtimes"] = new JsonArray(package.Runtimes.Select(r => (JsonNode)r).ToArray());
                if (package.IsSplit) manifest["assets"] = AssetsToJson(package.Assets, package.Schema >= Gizlet.Core.Packages.PackageManifest.Schema5);
                unpacked = package.UnpackedBytes;
            }
            else
            {
                manifest = ManifestFromName(id, name);
                unpacked = size * 2;
            }
        }
        var requestAssets = (body["assets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var installed = Packages.FindIndex(p => Nodes.Text(p.Manifest["id"]) == id);
        var installedAssetNames = new SortedSet<string>(StringComparer.Ordinal);
        var recordedOriginAssets = new List<Packages.ManifestAsset>();
        if (requestAssets.Count > 0)
        {
            var recordedAssets = new List<Packages.ManifestAsset>(requestAssets.Count);
            foreach (var asset in requestAssets)
            {
                var assetName = Nodes.Text(asset["name"])!;
                var assetMount = Nodes.Text(asset["mount"]) ?? "";
                var assetSize = Nodes.Number(asset["size"]) ?? 0;
                var assetSha = Nodes.Text(asset["sha256"])!;
                var declaredAsset = new Packages.ManifestAsset(assetName, assetMount, assetSize, assetSha);
                var reused = false;
                if (Nodes.Bool(asset["reuse"]))
                {
                    if (ReuseFails.Contains(id) || installed < 0)
                    {
                        if (asset["src"] is null && asset["inbox"] is null)
                            throw new CardToolException(CardToolException.ReuseInvalid, $"cannot reuse {assetName} for {id}");
                    }
                    else
                    {
                        var curInstalled = InstalledAssets.GetValueOrDefault(id);
                        var curAssets = (Packages[installed].Manifest["assets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
                        reused = (curInstalled is null || curInstalled.Contains(assetName))
                            && curAssets.Any(a =>
                                Nodes.Text(a["name"]) == declaredAsset.Name
                                && (Nodes.Text(a["mount"]) ?? "") == declaredAsset.Mount
                                && Nodes.Number(a["size"]) == declaredAsset.Size
                                && string.Equals(Nodes.Text(a["sha256"]), declaredAsset.Sha256, StringComparison.OrdinalIgnoreCase));
                        if (!reused && asset["src"] is null && asset["inbox"] is null)
                            throw new CardToolException(CardToolException.ReuseInvalid, $"cannot reuse {assetName} for {id}");
                    }
                }
                if (!reused)
                {
                    if (Nodes.Text(asset["inbox"]) is { } assetInbox)
                    {
                        if (!Inbox.TryGetValue(assetInbox, out var bytes)) throw new CardToolException(CardToolException.NotFound, assetInbox);
                        if (bytes != assetSize || InboxSha.GetValueOrDefault(assetInbox) is { } known && known != assetSha) throw new CardToolException(CardToolException.Checksum, assetInbox);
                        unpacked += bytes;
                    }
                    else if (Nodes.Text(asset["src"]) is { } assetSrc)
                    {
                        if (VerifyHostFiles)
                        {
                            if (!File.Exists(assetSrc) || new FileInfo(assetSrc).Length != assetSize) throw new CardToolException(CardToolException.Checksum, assetSrc);
                            await using var stream = File.OpenRead(assetSrc);
                            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false)) != assetSha) throw new CardToolException(CardToolException.Checksum, assetSrc);
                        }
                        unpacked += assetSize;
                    }
                }
                recordedAssets.Add(declaredAsset);
                recordedOriginAssets.Add(declaredAsset);
                installedAssetNames.Add(assetName);
            }
            if ((Nodes.Number(manifest["schema"]) ?? 2) < Gizlet.Core.Packages.PackageManifest.Schema5)
            {
                manifest["schema"] = 4;
                manifest["assets"] = AssetsToJson(recordedAssets, schema5: false);
            }
        }
        var kind = Nodes.Text(manifest["kind"]) ?? "app";
        if (kind == "service") throw new CardToolException(CardToolException.Unsupported, "a service is installed by the handheld");
        if (kind is not ("app" or "runtime")) throw new CardToolException(CardToolException.Invalid, $"unsupported kind {kind}");
        if (installed >= 0 && Packages[installed].Kind != kind)
            throw new CardToolException(CardToolException.Invalid, $"{id} is installed as a {Packages[installed].Kind}");
        if (InstallFails.TryGetValue(id, out var refused)) throw new CardToolException(refused, $"{id} was refused");
        // As gizlet-card 0.4.0 and the handheld: whatever has the ID is replaced, wherever it came from.
        var origin = body["origin"] as JsonObject;
        if (unpacked > FreeBytes) throw new CardToolException(CardToolException.NoSpace, "no space") { Needed = unpacked, Free = FreeBytes };
        await progress(0, unpacked, name).ConfigureAwait(false);
        await progress(unpacked / 2, unpacked, name).ConfigureAwait(false);
        await progress(unpacked, unpacked, name).ConfigureAwait(false);
        var version = Nodes.Text(manifest["version"]) ?? "?";
        var replaced = installed >= 0 ? Nodes.Text(Packages[installed].Manifest["version"]) : null;
        if (installed >= 0) Packages[installed] = (kind, manifest);
        else Packages.Add((kind, manifest));
        PackageBytes[id] = unpacked;
        if (manifest["assets"] is JsonArray && manifest["assets"]!.AsArray().Count > 0)
            InstalledAssets[id] = installedAssetNames;
        else
            InstalledAssets.Remove(id);
        if (origin is not null)
        {
            var originRecord = new JsonObject
            {
                ["repo"] = Nodes.Text(origin["repo"]),
                ["repository_id"] = origin["repository_id"] is null ? null : Nodes.Number(origin["repository_id"]),
                ["version"] = version,
                ["tag"] = "v" + version,
                ["sha256"] = sha,
                ["channel"] = Nodes.Text(origin["channel"]),
                ["category"] = Nodes.Text(manifest["category"]),
            };
            if (recordedOriginAssets.Count > 0)
                originRecord["assets"] = AssetsToJson(recordedOriginAssets, schema5: false);
            if (kind == "runtime") RuntimeOrigins[id] = originRecord;
            else Origins[id] = originRecord;
        }
        else
        {
            if (kind == "runtime") RuntimeOrigins.Remove(id);
            else Origins.Remove(id);
        }
        var starred = kind != "runtime" && Nodes.Bool(body["favorite"]);
        if (starred)
        {
            var key = BootProfileId ?? "device";
            if (!Stars.TryGetValue(key, out var stars)) Stars[key] = stars = [];
            if (!stars.Contains(id)) stars.Add(id);
        }
        return new JsonObject { ["id"] = id, ["version"] = version, ["files"] = 3, ["bytes"] = unpacked, ["replaced"] = replaced, ["starred"] = starred };
    }

    async Task<JsonNode> AssetAddAsync(JsonObject body, Func<long, long, string, Task> progress)
    {
        var appId = Nodes.Text(body[InstallRequest.AppKey])!;
        var idx = Packages.FindIndex(p => Nodes.Text(p.Manifest["id"]) == appId);
        if (idx < 0) throw new CardToolException(CardToolException.NotFound, appId);
        var asset = body["asset"] as JsonObject ?? throw new CardToolException(CardToolException.Invalid, "missing asset");
        var assetName = Nodes.Text(asset["name"])!;
        var assetMount = Nodes.Text(asset["mount"]) ?? "";
        var assetSize = Nodes.Number(asset["size"]) ?? 0;
        var assetSha = Nodes.Text(asset["sha256"])!;

        var manifestAssets = (Packages[idx].Manifest["assets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var declared = manifestAssets.FirstOrDefault(a => Nodes.Text(a["name"]) == assetName);
        if (declared is null) throw new CardToolException(CardToolException.Invalid, $"unknown asset slot {assetName}");
        var download = declared["download"] is null || Nodes.Bool(declared["download"]);
        if (!download) throw new CardToolException(CardToolException.Invalid, $"asset {assetName} is download=false");

        if (Nodes.Text(asset["inbox"]) is { } assetInbox)
        {
            if (!Inbox.TryGetValue(assetInbox, out var bytes)) throw new CardToolException(CardToolException.NotFound, assetInbox);
            if (bytes != assetSize || InboxSha.GetValueOrDefault(assetInbox) is { } known && known != assetSha)
                throw new CardToolException(CardToolException.Checksum, assetInbox);
        }
        else if (Nodes.Text(asset["src"]) is { } assetSrc && VerifyHostFiles)
        {
            if (!File.Exists(assetSrc) || new FileInfo(assetSrc).Length != assetSize)
                throw new CardToolException(CardToolException.Checksum, assetSrc);
            await using var stream = File.OpenRead(assetSrc);
            if (Convert.ToHexStringLower(await SHA256.HashDataAsync(stream).ConfigureAwait(false)) != assetSha)
                throw new CardToolException(CardToolException.Checksum, assetSrc);
        }

        if (assetSize > FreeBytes) throw new CardToolException(CardToolException.NoSpace, "no space") { Needed = assetSize, Free = FreeBytes };
        await progress(0, assetSize, assetName).ConfigureAwait(false);
        await progress(assetSize, assetSize, assetName).ConfigureAwait(false);

        if (!InstalledAssets.TryGetValue(appId, out var installedSet))
        {
            installedSet = new SortedSet<string>(StringComparer.Ordinal);
            InstalledAssets[appId] = installedSet;
        }
        var replaced = !installedSet.Add(assetName);
        PackageBytes[appId] = PackageBytes.GetValueOrDefault(appId) + (replaced ? 0 : assetSize);
        SyncOriginAssets(appId, manifestAssets, installedSet);
        return new JsonObject
        {
            ["id"] = appId,
            ["name"] = assetName,
            ["mount"] = assetMount,
            ["files"] = 1,
            ["bytes"] = assetSize,
            ["replaced"] = replaced,
        };
    }

    JsonObject AssetRemove(JsonObject body)
    {
        var appId = Nodes.Text(body[InstallRequest.AppKey])!;
        var assetName = Nodes.Text(body["name"])!;
        var idx = Packages.FindIndex(p => Nodes.Text(p.Manifest["id"]) == appId);
        if (idx < 0) throw new CardToolException(CardToolException.NotFound, appId);

        var manifestAssets = (Packages[idx].Manifest["assets"] as JsonArray)?.OfType<JsonObject>().ToList() ?? [];
        var declared = manifestAssets.FirstOrDefault(a => Nodes.Text(a["name"]) == assetName);
        if (declared is not null)
        {
            var download = declared["download"] is null || Nodes.Bool(declared["download"]);
            if (!download) throw new CardToolException(CardToolException.Invalid, $"asset {assetName} is download=false");
            var required = declared["required"] is null || Nodes.Bool(declared["required"]);
            if (required) throw new CardToolException(CardToolException.AssetRequired, $"asset {assetName} is required");
        }

        var installedSet = InstalledAssets.GetValueOrDefault(appId);
        var removed = installedSet is not null && installedSet.Remove(assetName);
        if (removed && installedSet is not null) SyncOriginAssets(appId, manifestAssets, installedSet);
        return new JsonObject
        {
            ["id"] = appId,
            ["name"] = assetName,
            ["removed"] = removed,
            ["files"] = removed ? 1 : 0,
            ["bytes"] = removed ? (Nodes.Number(declared?["size"]) ?? 0) : 0,
        };
    }

    void SyncOriginAssets(string appId, List<JsonObject> manifestAssets, SortedSet<string> installedSet)
    {
        if (Origins[appId] is not JsonObject originRecord) return;
        var next = new JsonArray();
        foreach (var a in manifestAssets)
        {
            var n = Nodes.Text(a["name"]);
            if (n is null || !installedSet.Contains(n)) continue;
            next.Add((JsonNode)new JsonObject
            {
                ["name"] = n,
                ["mount"] = Nodes.Text(a["mount"]) ?? "",
                ["size"] = Nodes.Number(a["size"]) ?? 0,
                ["sha256"] = (Nodes.Text(a["sha256"]) ?? "").ToLowerInvariant(),
            });
        }
        if (next.Count > 0) originRecord["assets"] = next;
        else originRecord.Remove("assets");
    }

    Dictionary<string, List<string>> ComputeRuntimeDependents()
    {
        var runtimes = Packages
            .Where(p => p.Kind == "runtime")
            .Select(p => (Id: Nodes.Text(p.Manifest["id"]) ?? "", Manifest: p.Manifest, Repo: RuntimeOrigins.TryGetValue(Nodes.Text(p.Manifest["id"]) ?? "", out var o) ? Nodes.Text(o["repo"]) : null))
            .Where(r => r.Id.Length > 0)
            .ToList();
        var result = runtimes.ToDictionary(r => r.Id, _ => new SortedSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        if (runtimes.Count == 0) return result.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.Ordinal);

        int MatchRuntime(string spec)
        {
            for (var i = 0; i < runtimes.Count; i++)
            {
                if (string.Equals(runtimes[i].Id, spec, StringComparison.Ordinal)
                    || (runtimes[i].Repo is { } repo && string.Equals(repo, spec, StringComparison.OrdinalIgnoreCase)))
                    return i;
            }
            return -1;
        }

        static IEnumerable<string> Specs(JsonObject manifest)
        {
            if (Nodes.Text(manifest["runner"]) is { Length: > 0 } runner) yield return runner;
            if (manifest["runtimes"] is JsonArray list)
            {
                foreach (var item in list)
                {
                    if (Nodes.Text(item) is { Length: > 0 } dep) yield return dep;
                }
            }
        }

        foreach (var consumer in Packages.Where(p => p.Kind != "runtime"))
        {
            var cid = Nodes.Text(consumer.Manifest["id"]);
            if (cid is null) continue;
            var seen = new HashSet<int>();
            var queue = new Queue<int>();
            void EnqueueFrom(JsonObject m)
            {
                foreach (var spec in Specs(m))
                {
                    var idx = MatchRuntime(spec);
                    if (idx >= 0 && seen.Add(idx)) queue.Enqueue(idx);
                }
            }
            EnqueueFrom(consumer.Manifest);
            while (queue.TryDequeue(out var idx))
            {
                result[runtimes[idx].Id].Add(cid);
                EnqueueFrom(runtimes[idx].Manifest);
            }
        }
        return result.ToDictionary(p => p.Key, p => p.Value.ToList(), StringComparer.Ordinal);
    }

    List<string> CollectUnusedRuntimes()
    {
        var removed = new List<string>();
        while (true)
        {
            var unused = ComputeRuntimeDependents().Where(p => p.Value.Count == 0).Select(p => p.Key).Order(StringComparer.Ordinal).ToList();
            if (unused.Count == 0) break;
            foreach (var rtId in unused)
            {
                Packages.RemoveAll(p => p.Kind == "runtime" && Nodes.Text(p.Manifest["id"]) == rtId);
                PackageBytes.Remove(rtId);
                RuntimeOrigins.Remove(rtId);
                removed.Add(rtId);
            }
        }
        removed.Sort(StringComparer.Ordinal);
        return removed;
    }

    /// <summary>An app's manifest from its Store file name, <c>&lt;id&gt;-&lt;version&gt;-&lt;target&gt;-&lt;tier&gt;.gzl</c>.</summary>
    static JsonObject ManifestFromName(string id, string file)
    {
        var version = "1.0.0";
        if (file.StartsWith(id + "-", StringComparison.Ordinal) && file.EndsWith(".gzl", StringComparison.Ordinal))
        {
            var rest = file[(id.Length + 1)..^4];
            foreach (var suffix in new[] { HandheldTarget.Gnu, HandheldTarget.Musl }.SelectMany(t => new[] { $"-{t}-lite", $"-{t}-full" }))
            {
                if (rest.EndsWith(suffix, StringComparison.Ordinal) && rest.Length > suffix.Length) version = rest[..^suffix.Length];
            }
        }
        return new JsonObject { ["schema"] = 2, ["kind"] = "app", ["id"] = id, ["name"] = id, ["version"] = version };
    }

    async Task<JsonNode> PutAsync(string source, string path, Func<long, long, string, Task> progress)
    {
        var folder = Find(path);
        if (!folder.IsDirectory) throw new CardToolException(CardToolException.Invalid, "not a folder");
        var total = File.Exists(source) ? new FileInfo(source).Length : Directory.Exists(source) ? OsBytes(source) : throw new CardToolException(CardToolException.NotFound, source);
        if (total > FreeBytes) throw new CardToolException(CardToolException.NoSpace, "no space") { Needed = total, Free = FreeBytes };
        long files = 0, bytes = 0;
        var skipped = new JsonArray();
        async Task CopyAsync(string from, Node into)
        {
            var name = Path.GetFileName(from).Normalize(System.Text.NormalizationForm.FormC);
            if (name is ".DS_Store" or "Thumbs.db" or "desktop.ini" || name.StartsWith("._", StringComparison.Ordinal))
            {
                skipped.Add((JsonNode)new JsonObject { ["path"] = from, ["reason"] = "system" });
                return;
            }
            var unique = name;
            for (var n = 2; into.Children!.ContainsKey(unique); n++)
            {
                var dot = name.LastIndexOf('.');
                unique = dot > 0 ? $"{name[..dot]} ({n}){name[dot..]}" : $"{name} ({n})";
            }
            if (Directory.Exists(from))
            {
                var child = new Node { Children = new(StringComparer.Ordinal) };
                into.Children[unique] = child;
                foreach (var entry in Directory.EnumerateFileSystemEntries(from)) await CopyAsync(entry, child).ConfigureAwait(false);
                return;
            }
            var data = await File.ReadAllBytesAsync(from).ConfigureAwait(false);
            // Progress every 64 MiB, as a real copy goes.
            for (long at = Math.Min(64L << 20, data.Length); ; at = Math.Min(at + (64L << 20), data.Length))
            {
                await progress(bytes + at, total, unique).ConfigureAwait(false);
                if (at >= data.Length) break;
            }
            into.Children[unique] = new Node { Data = data };
            files++;
            bytes += data.Length;
        }
        await CopyAsync(source, folder).ConfigureAwait(false);
        return new JsonObject { ["files"] = files, ["bytes"] = bytes, ["skipped"] = skipped };
    }

    static (long Files, long Bytes) Export(Node node, string destination)
    {
        if (File.Exists(destination) || Directory.Exists(destination)) throw new CardToolException(CardToolException.Exists, destination);
        if (!node.IsDirectory)
        {
            File.WriteAllBytes(destination, node.Data);
            return (1, node.Data.Length);
        }
        Directory.CreateDirectory(destination);
        long files = 0, bytes = 0;
        foreach (var (name, child) in node.Children!)
        {
            var (f, b) = Export(child, HostNames.Unique(destination, HostNames.ForWindows(name)));
            files += f;
            bytes += b;
        }
        return (files, bytes);
    }

    Node Find(string path)
    {
        var parts = Check(path);
        var node = homes.TryGetValue(parts[1], out var home) ? home : throw new CardToolException(CardToolException.NotFound, path);
        foreach (var part in parts.Skip(3))
        {
            if (node.Children is null || !node.Children.TryGetValue(part, out var next)) throw new CardToolException(CardToolException.NotFound, path);
            node = next;
        }
        return node;
    }

    (Node Parent, string Name) Parent(string path)
    {
        var parts = Check(path);
        if (parts.Length < 4) throw new CardToolException(CardToolException.Forbidden, "the home folder itself");
        return (Find(string.Join('/', parts[..^1])), parts[^1]);
    }

    static string[] Check(string path)
    {
        var parts = path.Split('/');
        if (parts.Length < 3 || parts[0] != "profiles" || parts[2] != "home" || parts.Any(p => p.Length == 0 || p is "." or ".."))
            throw new CardToolException(CardToolException.Forbidden, path);
        return parts;
    }

    /// <summary>The <c>plan.json</c> the card holds now, as the handheld would read it.</summary>
    public InboxPlan? PlanRead => Plan is null ? null : InboxPlan.Parse(Json(Plan.ToJsonString()));

    public static JsonObject Json(string text) => JsonNode.Parse(text) as JsonObject ?? throw new JsonException("not an object");
}
