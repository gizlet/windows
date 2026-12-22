using System.Text.Json;
using System.Text.Json.Nodes;

namespace Gizlet.Core.Card;

/// <summary>
/// Talks to <c>gizlet-card serve</c>, through the elevated helper that runs it: one JSON request
/// per line (<c>{"id":1,"op":"info",...}</c>), answered by progress lines and one result line with
/// the same id. Requests run one at a time. Lines without an id are the helper's own events.
/// </summary>
public sealed class CardClient : IDisposable
{
    static readonly JsonSerializerOptions Line = new() { WriteIndented = false };
    readonly TextReader reader;
    readonly TextWriter writer;
    readonly SemaphoreSlim turn = new(1, 1);
    readonly SemaphoreSlim writing = new(1, 1);
    readonly Lock gate = new();
    readonly Dictionary<long, Pending> pending = [];
    readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    CardToolException? closed;
    long nextId;

    /// <param name="events">Gets every event from the first line on: set before reading starts, so the helper's
    /// one <c>ready</c> is never missed.</param>
    public CardClient(TextReader reader, TextWriter writer, Action<JsonObject>? events = null)
    {
        this.reader = reader;
        this.writer = writer;
        Event = events;
        _ = Task.Run(ReadAsync);
    }

    /// <summary>A line without an id: <c>{"event":"ready"}</c> and the like, from the helper.</summary>
    public event Action<JsonObject>? Event;

    /// <summary>Completes when the other side has gone.</summary>
    public Task Ended => ended.Task;

    public bool IsClosed
    {
        get
        {
            lock (gate) return closed is not null;
        }
    }

    sealed class Pending(IProgress<CardProgress>? progress)
    {
        public TaskCompletionSource<JsonNode?> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IProgress<CardProgress>? Progress { get; } = progress;
    }

    /// <summary>
    /// Sends one request and waits for its result, throwing <see cref="CardToolException"/> for an
    /// error. Once sent, a request runs to its end: <paramref name="cancellationToken"/> only stops
    /// one that has not started. <see cref="AbortAsync"/> stops a running one.
    /// </summary>
    public async Task<JsonNode?> RequestAsync(string op, JsonObject? arguments = null, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await turn.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException e)
        {
            throw new CardToolException(CardToolException.Closed, "closed", e);
        }
        try
        {
            var request = new JsonObject { ["id"] = 0, ["op"] = op };
            if (arguments is not null)
            {
                foreach (var (name, value) in arguments)
                {
                    if (name is not ("id" or "op")) request[name] = value?.DeepClone();
                }
            }
            var waiting = new Pending(progress);
            long id;
            lock (gate)
            {
                if (closed is not null) throw closed;
                id = ++nextId;
                pending[id] = waiting;
            }
            request["id"] = id;
            try
            {
                await SendAsync(request.ToJsonString(Line)).ConfigureAwait(false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                Close(new CardToolException(CardToolException.Closed, e.Message, e));
            }
            return await waiting.Result.Task.ConfigureAwait(false);
        }
        finally
        {
            // Closed meanwhile (Dispose): the request ends with that, not with the lock gone.
            try
            {
                turn.Release();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>Asks the helper to stop the running request: gizlet-card is stopped, or a card write that has not begun.</summary>
    public async Task AbortAsync()
    {
        try
        {
            await SendAsync("""{"op":"abort"}""").ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
        }
    }

    async Task SendAsync(string line)
    {
        await writing.WaitAsync().ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(line).ConfigureAwait(false);
            await writer.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            writing.Release();
        }
    }

    async Task ReadAsync()
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                JsonObject? message;
                try
                {
                    message = JsonNode.Parse(line) as JsonObject;
                }
                catch (JsonException)
                {
                    continue;
                }
                if (message is null) continue;
                var id = Nodes.Number(message["id"]);
                if (id is null && !message.ContainsKey("ok"))
                {
                    Event?.Invoke(message);
                    continue;
                }
                // A line the helper or gizlet-card could not take (id 0 or null): requests run one at a time,
                // so it was the one waiting.
                if (id is null or 0)
                {
                    List<Pending> refused;
                    lock (gate)
                    {
                        refused = [.. pending.Values];
                        pending.Clear();
                    }
                    foreach (var one in refused) one.Result.TrySetException(CardToolException.From(message["error"]));
                    continue;
                }
                Pending? waiting;
                lock (gate) pending.TryGetValue(id.Value, out waiting);
                if (waiting is null) continue;
                if (message["progress"] is JsonObject progress)
                {
                    waiting.Progress?.Report(new CardProgress(Nodes.Number(progress["done"]) ?? 0, Nodes.Number(progress["total"]) ?? 0, Nodes.Text(progress["name"])));
                    continue;
                }
                lock (gate) pending.Remove(id.Value);
                if (message["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var success) && success) waiting.Result.TrySetResult(message["result"]?.DeepClone());
                else waiting.Result.TrySetException(CardToolException.From(message["error"]));
            }
            Close(new CardToolException(CardToolException.Closed, "the card helper stopped"));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            Close(new CardToolException(CardToolException.Closed, e.Message, e));
        }
    }

    void Close(CardToolException error)
    {
        List<Pending> left;
        lock (gate)
        {
            closed ??= error;
            left = [.. pending.Values];
            pending.Clear();
        }
        foreach (var waiting in left) waiting.Result.TrySetException(closed);
        ended.TrySetResult();
    }

    public void Dispose()
    {
        Close(new CardToolException(CardToolException.Closed, "closed"));
        turn.Dispose();
        writing.Dispose();
    }

    // The operations, typed.

    public async Task<CardOpenState> OpenAsync(CancellationToken cancellationToken = default) =>
        CardOpenState.Parse(await RequestAsync("open", cancellationToken: cancellationToken).ConfigureAwait(false));

    public async Task<CardInfo> InfoAsync(CancellationToken cancellationToken = default) =>
        CardInfo.Parse(await RequestAsync("info", cancellationToken: cancellationToken).ConfigureAwait(false));

    public async Task<CardCheck> CheckAsync(CancellationToken cancellationToken = default) =>
        CardCheck.Parse(await RequestAsync("check", cancellationToken: cancellationToken).ConfigureAwait(false));

    /// <summary>Writes the inbox: new files, then the plan, then removes what the plan does not name, then reads it all back.</summary>
    public Task<JsonNode?> StageAsync(StageRequest stage, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default) =>
        RequestAsync("stage", stage.ToJson(), progress, cancellationToken);

    /// <summary>
    /// Installs or updates an app on the card as the handheld's own installer does (gizlet-card 0.2.0):
    /// every check first, then the same intermediate names, so the handheld finishes anything cut short.
    /// </summary>
    public async Task<CardInstall> InstallAsync(InstallRequest install, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default) =>
        CardInstall.Parse(install.Id, await RequestAsync("install", install.ToJson(), progress, cancellationToken).ConfigureAwait(false));

    /// <summary>Uninstalls a package from the card, keeping every profile's saves.</summary>
    public Task<CardUninstallResult> UninstallAsync(string id, CancellationToken cancellationToken = default) =>
        UninstallAsync(id, kind: null, cancellationToken);

    /// <summary>Uninstalls a package from the card, optionally asserting its <paramref name="kind"/> (<c>app</c> or <c>runtime</c>).</summary>
    public async Task<CardUninstallResult> UninstallAsync(string id, string? kind, CancellationToken cancellationToken = default)
    {
        var args = new JsonObject { [InstallRequest.AppKey] = id };
        if (kind is not null) args["kind"] = kind;
        var result = await RequestAsync("uninstall", args, cancellationToken: cancellationToken).ConfigureAwait(false);
        return CardUninstallResult.Parse(result);
    }

    /// <summary>Installs or replaces a single hosted <c>.gzla</c> DLC pack for an already-installed Schema 5 app (gizlet-card 0.6.0+).</summary>
    public async Task<CardAssetAddResult> AssetAddAsync(AssetAddRequest assetAdd, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(assetAdd);
        var result = await RequestAsync("asset_add", assetAdd.ToJson(), progress, cancellationToken).ConfigureAwait(false);
        return CardAssetAddResult.Parse(assetAdd.AppId, assetAdd.Name, result);
    }

    /// <summary>Removes an optional hosted DLC pack from an installed Schema 5 app using its <c>.CHECKSUMS</c> (gizlet-card 0.6.0+).</summary>
    public async Task<CardAssetRemoveResult> AssetRemoveAsync(string appId, string assetName, CancellationToken cancellationToken = default)
    {
        var args = new JsonObject { [InstallRequest.AppKey] = appId, ["name"] = assetName };
        var result = await RequestAsync("asset_remove", args, cancellationToken: cancellationToken).ConfigureAwait(false);
        return CardAssetRemoveResult.Parse(appId, assetName, result);
    }

    public async Task<IReadOnlyList<CardEntry>> ListAsync(string path, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("ls", new JsonObject { ["path"] = path }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var entries = new List<CardEntry>();
        if (result?["entries"] is JsonArray list)
        {
            foreach (var item in list.OfType<JsonObject>())
            {
                if (Nodes.Text(item["name"]) is not { Length: > 0 } name) continue;
                var mtime = Nodes.Number(item["mtime"]) ?? 0;
                entries.Add(new CardEntry(name, Nodes.Text(item["type"]) == "dir", Nodes.Number(item["bytes"]) ?? 0,
                    DateTimeOffset.FromUnixTimeSeconds(Math.Clamp(mtime, 0, 253402300799))));
            }
        }
        return entries;
    }

    /// <summary>Copies a file or folder out of a home folder to <paramref name="destination"/>, which must not exist.</summary>
    public async Task<CardCopy> GetAsync(string path, string destination, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Copy(await RequestAsync("get", new JsonObject { ["path"] = path, ["dest"] = destination, ["names"] = "windows" }, progress, cancellationToken).ConfigureAwait(false));

    /// <summary>Copies a file or folder of this PC into a home folder.</summary>
    public async Task<CardCopy> PutAsync(string source, string path, IProgress<CardProgress>? progress = null, CancellationToken cancellationToken = default) =>
        Copy(await RequestAsync("put", new JsonObject { ["src"] = source, ["path"] = path }, progress, cancellationToken).ConfigureAwait(false));

    public Task RemoveAsync(string path, CancellationToken cancellationToken = default) =>
        RequestAsync("rm", new JsonObject { ["path"] = path }, cancellationToken: cancellationToken);

    /// <summary>Marks the filesystem valid again, checks it and closes it; gizlet-card then exits.</summary>
    public async Task<CardCheck> CloseAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("close", cancellationToken: cancellationToken).ConfigureAwait(false);
        return result?["check"] is JsonObject check ? CardCheck.Parse(check) : new CardCheck(true, []);
    }

    /// <summary>The helper's: replaces the boot and system areas with <paramref name="image"/>, keeping the data partition and any preserved boot files.</summary>
    public async Task<IReadOnlyList<string>> UpdateSystemAsync(Flash.CardImage image, IProgress<CardProgress>? progress = null, string? boardSelection = null, CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("system", ImageArguments(image, boardSelection), progress, cancellationToken).ConfigureAwait(false);
        return result?["restored_boot_files"] is JsonArray list
            ? list.Select(Nodes.Text).OfType<string>().ToList()
            : [];
    }

    /// <summary>The helper's: erases the card and writes <paramref name="image"/>, its data partition grown to the card.</summary>
    public async Task<CardWriteImageResult> WriteImageAsync(Flash.CardImage image, IProgress<CardProgress>? progress = null, string? boardSelection = null, CancellationToken cancellationToken = default) =>
        CardWriteImageResult.Parse(await RequestAsync("write", ImageArguments(image, boardSelection), progress, cancellationToken).ConfigureAwait(false));

    /// <summary>The helper's: takes the card's volumes offline and ejects it.</summary>
    public Task EjectAsync(CancellationToken cancellationToken = default) => RequestAsync("eject", cancellationToken: cancellationToken);

    static JsonObject ImageArguments(Flash.CardImage image, string? boardSelection = null)
    {
        var args = new JsonObject
        {
            ["image_path"] = image.Path,
            ["image_size"] = image.Size,
            ["image_sha256"] = image.Sha256,
        };
        if (!string.IsNullOrEmpty(boardSelection)) args["board_selection"] = boardSelection;
        return args;
    }

    static CardCopy Copy(JsonNode? result)
    {
        var skipped = new List<CardSkip>();
        switch (result?["skipped"])
        {
            case JsonArray list:
                foreach (var item in list.OfType<JsonObject>()) skipped.Add(new CardSkip(Nodes.Text(item["path"]) ?? "", Nodes.Text(item["reason"]) ?? ""));
                break;
            case JsonValue count when count.TryGetValue<long>(out var n):
                for (var i = 0; i < Math.Min(n, 100_000); i++) skipped.Add(new CardSkip("", "link"));
                break;
        }
        return new CardCopy(Nodes.Number(result?["files"]) ?? 0, Nodes.Number(result?["bytes"]) ?? 0, skipped);
    }
}

/// <summary>
/// What <c>stage</c> writes into the inbox: every package file and system folder the plan names, and
/// the plan (null removes it). An entry without a source keeps what the inbox already has under its
/// name (a file of that size and SHA-256); every other inbox entry is deleted.
/// </summary>
public sealed record StageRequest(InboxPlan? Plan, IReadOnlyList<StageFile> Files, IReadOnlyList<StageDirectory> Directories)
{
    public JsonObject ToJson() => new()
    {
        ["plan"] = Plan?.ToJson(),
        ["files"] = new JsonArray(Files.Select(f => (JsonNode)f.ToJson()).ToArray()),
        ["dirs"] = new JsonArray(Directories.Select(d => (JsonNode)d.ToJson()).ToArray()),
    };

    /// <summary>The bytes copied onto the card: kept entries count nothing.</summary>
    public long Bytes => Files.Where(f => !f.Kept).Sum(f => f.Size) + Directories.Where(d => !d.Kept).Sum(d => d.Bytes);
}

/// <summary>A package file for the inbox: copied from <see cref="Source"/>, or kept from the inbox when it is null.</summary>
public sealed record StageFile(string Name, string? Source, long Size, string Sha256)
{
    public bool Kept => Source is null;

    public JsonObject ToJson()
    {
        var json = new JsonObject { ["name"] = Name };
        if (Source is not null) json["src"] = Source;
        json["size"] = Size;
        json["sha256"] = Sha256;
        return json;
    }
}

/// <summary>Where a package installed from a Store release comes from, recorded in <c>origins.json</c> or <c>origin.json</c>.</summary>
public sealed record InstallOrigin(string Repo, long? RepositoryId, string Channel);

/// <summary><c>uninstall</c>'s result: whether it was removed, and any unused runtimes garbage-collected with it.</summary>
public sealed record CardUninstallResult(bool Removed, IReadOnlyList<string> GcRuntimes)
{
    internal static CardUninstallResult Parse(JsonNode? result) => new(
        Nodes.Bool(result?["removed"]),
        result?["gc_runtimes"] is JsonArray gc ? gc.Select(Nodes.Text).OfType<string>().ToList() : []);
}

/// <summary>
/// One shared <c>.gzla</c> asset pack for an <see cref="InstallRequest"/>: from a host file
/// (<see cref="Source"/>), from <c>device/inbox/</c> (<see cref="Inbox"/>), or zero-copy reused from the
/// card's installed copy (<see cref="Reuse"/>).
/// </summary>
public sealed record InstallAsset(
    string Name,
    string Mount,
    long Size,
    string Sha256,
    string? Source = null,
    string? Inbox = null,
    bool Reuse = false,
    long UnpackedBytes = 0)
{
    public Packages.ManifestAsset ToManifestAsset() => new(Name, Mount, Size, Sha256.ToLowerInvariant());

    public JsonObject ToJson()
    {
        var json = new JsonObject
        {
            ["name"] = Name,
            ["mount"] = Mount,
            ["size"] = Size,
            ["sha256"] = Sha256.ToLowerInvariant(),
        };
        if (Source is not null) json["src"] = Source;
        if (Inbox is not null) json["inbox"] = Inbox;
        if (Reuse) json["reuse"] = true;
        return json;
    }
}

/// <summary>
/// What <c>install</c> takes: a package of this PC (<see cref="Source"/>) or one already in the card's
/// inbox (<see cref="Inbox"/>), its size and SHA-256, the app's ID, its origin (null for a file of this PC),
/// whether it is starred in the profile the handheld starts next, and optional Schema 4 <see cref="Assets"/>.
/// </summary>
public sealed record InstallRequest(string Id, string? Source, string? Inbox, long Size, string Sha256, InstallOrigin? Origin, bool Favorite)
{
    /// <summary>The field naming the app in <c>install</c> and <c>uninstall</c> requests (contract §6, correction 9): a request's own <c>id</c> is its number. Results name it <c>id</c>.</summary>
    public const string AppKey = "app";

    /// <summary>Companion <c>.gzla</c> asset packs for Schema 4 packages; empty for non-split packages.</summary>
    public IReadOnlyList<InstallAsset> Assets { get; init; } = [];

    /// <summary>The request for an install change: its package of this PC, or the inbox's when it has none.</summary>
    public static InstallRequest For(InstallSource install)
    {
        var change = install.Change;
        var origin = change.Repo is { } repo ? new InstallOrigin(repo, change.RepositoryId, change.Channel ?? "stable") : null;
        IReadOnlyList<InstallAsset> assets = install.Assets.Count > 0
            ? install.Assets
            : change.Assets.Select(a => new InstallAsset(a.Name, a.Mount, a.Size, a.Sha256, Source: null, Inbox: a.File, Reuse: a.Reuse)).ToList();
        return new InstallRequest(install.Id, install.Path, install.Path is null ? change.File : null, change.Size, change.Sha256!, origin, change.Favorite)
        {
            Assets = assets,
        };
    }

    public JsonObject ToJson()
    {
        var json = new JsonObject { [AppKey] = Id };
        if (Source is not null) json["src"] = Source;
        else json["inbox"] = Inbox;
        json["size"] = Size;
        json["sha256"] = Sha256;
        json["origin"] = Origin is null ? null : new JsonObject { ["repo"] = Origin.Repo, ["repository_id"] = Origin.RepositoryId, ["channel"] = Origin.Channel };
        json["favorite"] = Favorite;
        if (Assets.Count > 0) json["assets"] = new JsonArray(Assets.Select(a => (JsonNode)a.ToJson()).ToArray());
        return json;
    }
}

/// <summary><c>install</c>'s result: the version installed, what it wrote, the version it replaced, and whether it was starred.</summary>
public sealed record CardInstall(string Id, string Version, long Files, long Bytes, string? Replaced, bool Starred)
{
    internal static CardInstall Parse(string id, JsonNode? result) => new(
        Nodes.Text(result?["id"]) ?? id,
        Nodes.Text(result?["version"]) ?? "?",
        Nodes.Number(result?["files"]) ?? 0,
        Nodes.Number(result?["bytes"]) ?? 0,
        Nodes.Text(result?["replaced"]),
        Nodes.Bool(result?["starred"]));
}

/// <summary>What <c>asset_add</c> takes (gizlet-card 0.6.0+): installs one hosted <c>.gzla</c> DLC pack for an installed app.</summary>
public sealed record AssetAddRequest(
    string AppId,
    string Name,
    string Mount,
    long Size,
    string Sha256,
    string? Source = null,
    string? Inbox = null)
{
    public JsonObject ToJson()
    {
        var asset = new JsonObject
        {
            ["name"] = Name,
            ["mount"] = Mount,
            ["size"] = Size,
            ["sha256"] = Sha256.ToLowerInvariant(),
        };
        if (Source is not null) asset["src"] = Source;
        if (Inbox is not null) asset["inbox"] = Inbox;
        return new JsonObject
        {
            [InstallRequest.AppKey] = AppId,
            ["asset"] = asset,
        };
    }
}

/// <summary><c>asset_add</c>'s result (gizlet-card 0.6.0+).</summary>
public sealed record CardAssetAddResult(string Id, string Name, string Mount, long Files, long Bytes, bool Replaced)
{
    internal static CardAssetAddResult Parse(string appId, string assetName, JsonNode? result) => new(
        Nodes.Text(result?["id"]) ?? appId,
        Nodes.Text(result?["name"]) ?? assetName,
        Nodes.Text(result?["mount"]) ?? "",
        Nodes.Number(result?["files"]) ?? 0,
        Nodes.Number(result?["bytes"]) ?? 0,
        Nodes.Bool(result?["replaced"]));
}

/// <summary><c>asset_remove</c>'s result (gizlet-card 0.6.0+).</summary>
public sealed record CardAssetRemoveResult(string Id, string Name, bool Removed, long Files, long Bytes)
{
    internal static CardAssetRemoveResult Parse(string appId, string assetName, JsonNode? result) => new(
        Nodes.Text(result?["id"]) ?? appId,
        Nodes.Text(result?["name"]) ?? assetName,
        Nodes.Bool(result?["removed"]),
        Nodes.Number(result?["files"]) ?? 0,
        Nodes.Number(result?["bytes"]) ?? 0);
}

/// <summary>A system update folder for the inbox: copied from <see cref="Source"/>, or kept when it is null.</summary>
public sealed record StageDirectory(string Name, string? Source, long Bytes)
{
    public bool Kept => Source is null;

    public JsonObject ToJson() => Source is null ? new JsonObject { ["name"] = Name } : new JsonObject { ["name"] = Name, ["src"] = Source };
}
