using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Gizlet.Core.Card;
using Gizlet.Core.Publish;

namespace Gizlet.Core.Lan;

/// <summary>
/// Virtual LANs that live in memory (<c>GIZLET_DEMO_LAN=1</c>), for the Launcher's UI check on a machine with no
/// daemon and no LANs: a signed-in account owning three LANs (one hosted on this computer with devices on it,
/// one hosted here before, one hosted on another computer), two LANs it joined, a request it sent, an invite to
/// it and a request to join one of its LANs. gizlet.io's gateway API answers from <see cref="CreateServer"/>,
/// the daemon is <see cref="Daemon"/>, and each running host's status page is <see cref="StatusAsync"/>.
/// </summary>
public sealed class DemoLan
{
    public const string Variable = "GIZLET_DEMO_LAN";

    /// <summary>The signed-in account in the demo, when gizlet.io's answer for it has no id.</summary>
    public const string MyUserId = "u_demo_me";
    public const string HostedHere = "gw_demo_weekend";
    public const string HostedBefore = "gw_demo_home";
    public const string HostedElsewhere = "gw_demo_office";
    const string MyHandle = "idy";

    static readonly (string Name, string Owner)[] JoinSamples = [("Friday Board Games", "zhou"), ("Cousin's Racing Night", "biaoge"), ("Kai's Co-op Room", "akai")];

    readonly Lock gate = new();
    readonly DateTimeOffset now = DateTimeOffset.UtcNow;
    readonly List<Gateway> lans;
    readonly List<(string Id, string Name, string Owner)> invites = [("gw_demo_party", "Lily's Party", "lily")];
    readonly List<(string Id, string Name, string Owner)> requests = [("gw_demo_blocks", "Wang's Block World", "laowang")];
    readonly Dictionary<string, LanHost> hosts = new(StringComparer.Ordinal);
    readonly List<Action> watchers = [];
    int made;

    public DemoLan()
    {
        lans =
        [
            Mine(HostedHere, "Weekend Squad", "GW-7KQ2-M8XD", 32, acceptApplies: true, ago: 40,
                ("u_demo_xiaoming", "xiaoming", GatewayMember.Active), ("u_demo_mei", "mei", GatewayMember.Active),
                ("u_demo_kevin", "kevin", GatewayMember.PendingAdmin), ("u_demo_tom", "tom", GatewayMember.PendingUser)),
            Mine(HostedBefore, "Home", "GW-H3PA-2RWN", 32, acceptApplies: false, ago: 30, ("u_demo_mama", "mama", GatewayMember.Active)),
            Mine(HostedElsewhere, "Office Lunch Break", "GW-Q9TE-5CUZ", 16, acceptApplies: true, ago: 20,
                ("u_demo_laoli", "laoli", GatewayMember.Active), ("u_demo_xiaozhou", "xiaozhou", GatewayMember.Active), ("u_demo_spam42", "spam42", GatewayMember.Kicked)),
            new Gateway { Id = "gw_demo_pokemon", Name = "Ming's Pokémon Room", Owner = "xiaoming", Mine = false, Elsewhere = true, MemberCount = 4, Created = now.AddDays(-12) },
            new Gateway { Id = "gw_demo_racing", Name = "Jay's Racing Night", Owner = "ajie", Mine = false, MemberCount = 3, Created = now.AddDays(-9) },
        ];
        lans[2].Elsewhere = true;
        hosts[HostedHere] = Entry(HostedHere, 1, LanHost.Running);
    }

    public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";

    /// <summary>The subnet numbers this computer keeps: the LAN hosted here and the one hosted before.</summary>
    public static IReadOnlyDictionary<string, int> Nets { get; } = new Dictionary<string, int>(StringComparer.Ordinal) { [HostedHere] = 1, [HostedBefore] = 2 };

    /// <summary>gizlet.io's gateway API, answered from memory.</summary>
    public HttpMessageHandler CreateServer() => new MemoryServer(this);

    /// <summary>A daemon that hosts in memory: a start runs after a moment, or meets the computer hosting the LAN already.</summary>
    public ILanDaemon Daemon => new MemoryDaemon(this);

    /// <summary>A running host's status page.</summary>
    public Task<LanHostStatus> StatusAsync(LanHost host, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(host);
        lock (gate)
        {
            var n = host.Net;
            List<LanStatusPeer> peers = host.GatewayId switch
            {
                HostedHere =>
                [
                    Peer(MyUserId, MyHandle, "gizlet-a1b2", n, 2, "lan", 3, DemoHandhelds.Key("a1b2")),
                    Peer("u_demo_xiaoming", "xiaoming", "R36MAX2", n, 3, "v6", 18),
                    Peer("u_demo_mei", "mei", "R36S", n, 4, "v4", 31),
                ],
                HostedBefore => [Peer("u_demo_mama", "mama", "R36S-Bedroom", n, 2, "v6", 22)],
                _ => new List<LanStatusPeer>(),
            };
            return Task.FromResult(new LanHostStatus
            {
                State = LanHost.Running,
                GatewayId = host.GatewayId,
                GatewayName = Find(host.GatewayId)?.Name ?? "",
                Net = n,
                Subnet = LanNets.Subnet(n),
                Ipv4 = LanNets.Address(n),
                MaxDevices = Find(host.GatewayId)?.MaxDevices ?? 32,
                Peers = peers,
            });
        }
    }

    static LanStatusPeer Peer(string userId, string handle, string hostname, int n, int last, string path, int rtt, string? lanKey = null) => new()
    {
        UserId = userId,
        Handle = handle,
        Hostname = hostname,
        Ipv4 = string.Create(CultureInfo.InvariantCulture, $"10.199.{n}.{last}"),
        Client = "gizlet-os",
        Role = "member",
        LanKey = lanKey,
        Path = path,
        RttMs = rtt,
        TxBps = 40_000 + 9_000 * last,
        RxBps = 30_000 + 7_000 * last,
    };

    Gateway Mine(string id, string name, string code, int maxDevices, bool acceptApplies, int ago, params (string Id, string Handle, string Status)[] others)
    {
        var lan = new Gateway
        {
            Id = id,
            Name = name,
            Owner = MyHandle,
            Mine = true,
            JoinCode = code,
            AcceptApplies = acceptApplies,
            MaxDevices = maxDevices,
            Created = now.AddDays(-ago),
        };
        lan.Members.Add(new Member { UserId = MyUserId, Handle = MyHandle, Role = GatewaySummary.Admin, Status = GatewayMember.Active, Created = lan.Created });
        var minute = 0;
        foreach (var (userId, handle, status) in others)
        {
            lan.Members.Add(new Member { UserId = userId, Handle = handle, Role = GatewaySummary.Member, Status = status, Created = lan.Created.AddMinutes(++minute) });
        }
        return lan;
    }

    Gateway? Find(string id) => lans.FirstOrDefault(lan => lan.Id == id);

    static LanHost Entry(string id, int n, string state) => new()
    {
        GatewayId = id,
        Net = n,
        Subnet = LanNets.Subnet(n),
        Ipv4 = LanNets.Address(n),
        UdpPort = LanNets.UdpPort(n),
        StatusPort = LanNets.StatusPort(n),
        State = state,
        EndpointId = state == LanHost.Running ? Convert.ToHexStringLower(Encoding.UTF8.GetBytes(id.PadRight(32, '0')[..32])) : null,
        Pid = 4200 + n,
    };

    List<LanHost> Hosts()
    {
        lock (gate) return [.. hosts.Values.OrderBy(host => host.GatewayId, StringComparer.Ordinal)];
    }

    void Notify()
    {
        List<Action> wakes;
        lock (gate) wakes = [.. watchers];
        foreach (var wake in wakes) wake();
    }

    LanHost Start(LanHostStart request)
    {
        LanHost entry;
        lock (gate)
        {
            if (hosts.TryGetValue(request.GatewayId, out var live) && live.IsLive) return live;
            if (hosts.Values.Any(host => host.IsLive && host.Net == request.Net))
            {
                throw new LanDaemonException(LanDaemonException.NetInUse, $"{LanNets.Subnet(request.Net)} is used by another LAN");
            }
            entry = Entry(request.GatewayId, request.Net, LanHost.Starting);
            hosts[request.GatewayId] = entry;
        }
        Notify();
        _ = RunAsync(request.GatewayId, request.Takeover);
        return entry;
    }

    async Task RunAsync(string id, bool takeover)
    {
        await Task.Delay(700).ConfigureAwait(false);
        lock (gate)
        {
            if (!hosts.TryGetValue(id, out var host) || host.State != LanHost.Starting) return;
            if (Find(id) is { Elsewhere: true } lan && !takeover)
            {
                hosts[id] = host with { State = LanHost.Failed, Code = "host_conflict", Message = "another computer is hosting this Gateway", Pid = null };
            }
            else
            {
                hosts[id] = Entry(id, host.Net, LanHost.Running);
                if (Find(id) is { } taken) taken.Elsewhere = false;
            }
        }
        Notify();
    }

    bool Stop(string id)
    {
        lock (gate)
        {
            if (!hosts.TryGetValue(id, out var host)) return false;
            if (host.State is LanHost.Starting or LanHost.Running) hosts[id] = host with { State = LanHost.Stopping };
            else if (host.State != LanHost.Stopping) hosts.Remove(id);
        }
        Notify();
        _ = FinishStopAsync(id);
        return true;
    }

    async Task FinishStopAsync(string id)
    {
        await Task.Delay(400).ConfigureAwait(false);
        lock (gate)
        {
            if (hosts.TryGetValue(id, out var host) && host.State == LanHost.Stopping) hosts.Remove(id);
        }
        Notify();
    }

    // --- gizlet.io ------------------------------------------------------------------------------------------

    JsonObject Summary(Gateway lan)
    {
        var online = lan.Elsewhere || hosts.TryGetValue(lan.Id, out var host) && host.State == LanHost.Running;
        return new JsonObject
        {
            ["id"] = lan.Id,
            ["name"] = lan.Name,
            ["owner_user_id"] = lan.Mine ? MyUserId : "u_demo_" + lan.Owner,
            ["owner_handle"] = lan.Owner,
            ["owner_name"] = lan.Owner,
            ["role"] = lan.Mine ? GatewaySummary.Admin : GatewaySummary.Member,
            ["status"] = GatewayMember.Active,
            ["join_code"] = lan.Mine ? lan.JoinCode : null,
            ["accept_applies"] = lan.AcceptApplies,
            ["max_devices"] = lan.MaxDevices,
            ["rev"] = lan.Rev,
            ["shared"] = !lan.Mine || lan.Members.Any(member => member.Status == GatewayMember.Active && member.UserId != MyUserId),
            ["member_count"] = lan.Mine ? lan.Members.Count(member => member.Status == GatewayMember.Active) : lan.MemberCount,
            ["pending_count"] = lan.Mine ? lan.Members.Count(member => member.Status == GatewayMember.PendingAdmin) : 0,
            ["online"] = online,
            ["host_seen_at"] = online ? Time(DateTimeOffset.UtcNow) : null,
            ["created_at"] = Time(lan.Created),
            ["updated_at"] = Time(lan.Created),
        };
    }

    HttpResponseMessage Answer(string method, string path, JsonObject? body)
    {
        const string Api = "/api/v1/";
        if (!path.StartsWith(Api, StringComparison.Ordinal)) return Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such request");
        var parts = path[Api.Length..].Split('/').Select(Uri.UnescapeDataString).ToArray();
        lock (gate)
        {
            return (method, parts) switch
            {
                ("GET", ["me", "gateways"]) => Ok(new JsonObject
                {
                    ["gateways"] = new JsonArray([.. lans.Select(lan => (JsonNode)Summary(lan))]),
                    ["invites"] = new JsonArray([.. invites.Select(invite => (JsonNode)new JsonObject
                    {
                        ["gateway_id"] = invite.Id,
                        ["gateway_name"] = invite.Name,
                        ["owner_user_id"] = "u_demo_" + invite.Owner,
                        ["owner_handle"] = invite.Owner,
                        ["owner_name"] = invite.Owner,
                        ["invited_by_handle"] = invite.Owner,
                        ["invited_by_name"] = invite.Owner,
                        ["online"] = false,
                        ["created_at"] = Time(now.AddHours(-2)),
                    })]),
                    ["applications"] = new JsonArray([.. requests.Select(request => (JsonNode)new JsonObject
                    {
                        ["gateway_id"] = request.Id,
                        ["gateway_name"] = request.Name,
                        ["owner_user_id"] = "u_demo_" + request.Owner,
                        ["owner_handle"] = request.Owner,
                        ["owner_name"] = request.Owner,
                        ["created_at"] = Time(now.AddHours(-5)),
                    })]),
                }),
                ("POST", ["gateways"]) => Create(Nodes.Text(body?["name"])),
                ("POST", ["gateways", "apply"]) => Apply(Nodes.Text(body?["join_code"])),
                ("PATCH", ["gateways", var id]) => Update(id, body),
                ("DELETE", ["gateways", var id]) => Delete(id),
                ("GET", ["gateways", var id, "members"]) => Members(id),
                ("POST", ["gateways", var id, "invite"]) => Invite(id, Nodes.Text(body?["handle"])),
                ("POST", ["gateways", var id, "members", var user, "approve"]) => Approve(id, user),
                ("DELETE", ["gateways", var id, "members", var user]) => Remove(id, user),
                _ => Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such request"),
            };
        }
    }

    HttpResponseMessage Create(string? name)
    {
        if (!GatewayInput.IsName(name)) return Error(HttpStatusCode.BadRequest, GatewayErrors.BadName, "gateway name must be 1 to 48 characters");
        if (lans.Count(lan => lan.Mine) >= GatewayInput.MaxGatewaysPerAccount) return Error(HttpStatusCode.Conflict, GatewayErrors.TooManyGateways, "you may own at most 16 gateways");
        made++;
        var lan = Mine(string.Create(CultureInfo.InvariantCulture, $"gw_demo_new{made}"), GatewayInput.CleanName(name), string.Create(CultureInfo.InvariantCulture, $"GW-NEW{made}-DEMO"), 32, acceptApplies: true, ago: 0);
        lans.Add(lan);
        return Ok(Summary(lan), HttpStatusCode.Created);
    }

    HttpResponseMessage Apply(string? typed)
    {
        if (GatewayInput.JoinCode(typed) is not { } code) return Error(HttpStatusCode.BadRequest, GatewayErrors.BadJoinCode, "enter a valid join code");
        if (lans.Any(lan => lan.Mine && lan.JoinCode == code)) return Error(HttpStatusCode.Conflict, GatewayErrors.AlreadyMember, "you are already a member of this gateway");
        var (name, owner) = JoinSamples[made++ % JoinSamples.Length];
        var id = string.Create(CultureInfo.InvariantCulture, $"gw_demo_asked{made}");
        requests.Add((id, name, owner));
        return Ok(new JsonObject { ["gateway_id"] = id, ["gateway_name"] = name, ["status"] = GatewayMember.PendingAdmin }, HttpStatusCode.Created);
    }

    HttpResponseMessage Update(string id, JsonObject? body)
    {
        if (Find(id) is not { Mine: true } lan) return Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such gateway");
        if (body?["name"] is not null)
        {
            var name = Nodes.Text(body["name"]);
            if (!GatewayInput.IsName(name)) return Error(HttpStatusCode.BadRequest, GatewayErrors.BadName, "gateway name must be 1 to 48 characters");
            lan.Name = GatewayInput.CleanName(name);
        }
        if (body?["max_devices"] is not null)
        {
            if (Nodes.Number(body["max_devices"]) is not { } devices || !GatewayInput.IsMaxDevices((int)Math.Clamp(devices, 0, 1000)))
            {
                return Error(HttpStatusCode.BadRequest, PublishErrors.BadRequest, "max_devices must be an integer between 2 and 253");
            }
            lan.MaxDevices = (int)devices;
        }
        if (body?["accept_applies"] is JsonValue applies && applies.TryGetValue<bool>(out var accept)) lan.AcceptApplies = accept;
        if (Nodes.Bool(body?["reset_join_code"])) lan.JoinCode = string.Create(CultureInfo.InvariantCulture, $"GW-R{++made}SET-{lan.JoinCode.Length}X");
        return Ok(Summary(lan));
    }

    HttpResponseMessage Delete(string id)
    {
        if (Find(id) is not { Mine: true } lan) return Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such gateway");
        lans.Remove(lan);
        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    HttpResponseMessage Members(string id)
    {
        if (Find(id) is not { Mine: true } lan) return Error(HttpStatusCode.Forbidden, PublishErrors.Forbidden, "only a gateway admin can view all members");
        return Ok(new JsonObject
        {
            ["gateway_id"] = lan.Id,
            ["rev"] = lan.Rev,
            ["members"] = new JsonArray([.. lan.Members.Select(member => (JsonNode)new JsonObject
            {
                ["user_id"] = member.UserId,
                ["handle"] = member.Handle,
                ["name"] = member.Handle,
                ["role"] = member.Role,
                ["status"] = member.Status,
                ["invited_by"] = member.Status == GatewayMember.PendingUser ? MyUserId : null,
                ["invited_by_handle"] = member.Status == GatewayMember.PendingUser ? MyHandle : null,
                ["kicked_at"] = member.Status == GatewayMember.Kicked ? Time(now.AddDays(-1)) : null,
                ["created_at"] = Time(member.Created),
                ["updated_at"] = Time(member.Created),
            })]),
        });
    }

    HttpResponseMessage Invite(string id, string? typed)
    {
        if (Find(id) is not { Mine: true } lan) return Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such gateway");
        if (GatewayInput.Handle(typed) is not { } handle) return Error(HttpStatusCode.BadRequest, GatewayErrors.BadHandle, "enter a valid Gizlet handle");
        if (string.Equals(handle, MyHandle, StringComparison.OrdinalIgnoreCase)) return Error(HttpStatusCode.BadRequest, GatewayErrors.SelfInvite, "you cannot invite yourself");
        if (handle.Contains("nobody", StringComparison.OrdinalIgnoreCase)) return Error(HttpStatusCode.NotFound, GatewayErrors.UserNotFound, "no account has that handle");
        var member = lan.Members.FirstOrDefault(m => string.Equals(m.Handle, handle, StringComparison.OrdinalIgnoreCase));
        switch (member?.Status)
        {
            case GatewayMember.Active:
                return Error(HttpStatusCode.Conflict, GatewayErrors.AlreadyMember, "that user is already a member");
            case GatewayMember.PendingUser:
                return Error(HttpStatusCode.Conflict, GatewayErrors.AlreadyInvited, "that user already has a pending invite");
            case GatewayMember.PendingAdmin:
                member.Status = GatewayMember.Active;
                break;
            case GatewayMember.Kicked:
                member.Status = GatewayMember.PendingUser;
                lan.Rev++;
                break;
            default:
                member = new Member { UserId = "u_demo_" + handle.ToLowerInvariant(), Handle = handle, Role = GatewaySummary.Member, Status = GatewayMember.PendingUser, Created = DateTimeOffset.UtcNow };
                lan.Members.Add(member);
                break;
        }
        return Ok(new JsonObject
        {
            ["gateway_id"] = lan.Id,
            ["user_id"] = member.UserId,
            ["handle"] = member.Handle,
            ["name"] = member.Handle,
            ["role"] = member.Role,
            ["status"] = member.Status,
            ["rev"] = lan.Rev,
        }, member.Status == GatewayMember.PendingUser ? HttpStatusCode.Created : HttpStatusCode.OK);
    }

    HttpResponseMessage Approve(string id, string user)
    {
        if (user == MyUserId && invites.FindIndex(invite => invite.Id == id) is var at and >= 0)
        {
            var (_, name, owner) = invites[at];
            invites.RemoveAt(at);
            lans.Add(new Gateway { Id = id, Name = name, Owner = owner, Mine = false, MemberCount = 3, Created = DateTimeOffset.UtcNow });
        }
        else if (Find(id) is { Mine: true } lan && lan.Members.FirstOrDefault(m => m.UserId == user) is { Status: GatewayMember.PendingAdmin } asked)
        {
            asked.Status = GatewayMember.Active;
        }
        else
        {
            return Error(HttpStatusCode.Conflict, "invalid_state", "this membership is not waiting for approval");
        }
        return Ok(new JsonObject { ["gateway_id"] = id, ["user_id"] = user, ["role"] = GatewaySummary.Member, ["status"] = GatewayMember.Active });
    }

    HttpResponseMessage Remove(string id, string user)
    {
        var action = "removed";
        if (Find(id) is { Mine: true } lan)
        {
            if (user == MyUserId) return Error(HttpStatusCode.BadRequest, GatewayErrors.OwnerCannotLeave, "gateway owner cannot leave; delete the gateway instead");
            if (lan.Members.FirstOrDefault(m => m.UserId == user) is not { } member) return Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such gateway or membership");
            if (member.Status == GatewayMember.Active)
            {
                member.Status = GatewayMember.Kicked;
                lan.Rev++;
                action = "kicked";
            }
            else
            {
                lan.Members.Remove(member);
            }
            return Ok(new JsonObject { ["action"] = action, ["rev"] = lan.Rev });
        }
        if (user != MyUserId) return Error(HttpStatusCode.Forbidden, PublishErrors.Forbidden, "you cannot remove this member");
        var left = lans.RemoveAll(joined => joined.Id == id && !joined.Mine)
            + invites.RemoveAll(invite => invite.Id == id)
            + requests.RemoveAll(request => request.Id == id);
        return left > 0 ? Ok(new JsonObject { ["action"] = action, ["rev"] = 1 }) : Error(HttpStatusCode.NotFound, PublishErrors.NotFound, "no such gateway or membership");
    }

    static string Time(DateTimeOffset when) => when.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    static HttpResponseMessage Ok(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json"),
    };

    static HttpResponseMessage Error(HttpStatusCode status, string code, string message) =>
        Ok(new JsonObject { ["error"] = new JsonObject { ["code"] = code, ["message"] = message } }, status);

    sealed class Gateway
    {
        public required string Id { get; init; }
        public required string Name { get; set; }
        public required string Owner { get; init; }
        public required bool Mine { get; init; }

        /// <summary>Another computer hosts it.</summary>
        public bool Elsewhere { get; set; }
        public string JoinCode { get; set; } = "";
        public bool AcceptApplies { get; set; } = true;
        public int MaxDevices { get; set; } = 32;
        public int Rev { get; set; } = 1;
        public int MemberCount { get; init; }
        public DateTimeOffset Created { get; init; }
        public List<Member> Members { get; } = [];
    }

    sealed class Member
    {
        public required string UserId { get; init; }
        public required string Handle { get; init; }
        public required string Role { get; init; }
        public required string Status { get; set; }
        public DateTimeOffset Created { get; init; }
    }

    sealed class MemoryServer(DemoLan demo) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(80, cancellationToken).ConfigureAwait(false);
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            JsonObject? json = null;
            try
            {
                json = body.Length > 0 ? JsonNode.Parse(body) as JsonObject : null;
            }
            catch (System.Text.Json.JsonException)
            {
            }
            var response = demo.Answer(request.Method.Method, request.RequestUri!.AbsolutePath, json);
            response.RequestMessage ??= request;
            return response;
        }
    }

    sealed class MemoryDaemon(DemoLan demo) : ILanDaemon
    {
        public Task<ILanDaemonSession> OpenAsync(CancellationToken cancellationToken = default) => Task.FromResult<ILanDaemonSession>(new MemorySession(demo));

        public async Task WatchHostsAsync(Action<IReadOnlyList<LanHost>> onHosts, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(onHosts);
            var changed = new SemaphoreSlim(0);
            void Wake() => changed.Release();
            lock (demo.gate) demo.watchers.Add(Wake);
            try
            {
                while (true)
                {
                    onHosts(demo.Hosts());
                    await changed.WaitAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            finally
            {
                lock (demo.gate) demo.watchers.Remove(Wake);
            }
        }
    }

    sealed class MemorySession(DemoLan demo) : ILanDaemonSession
    {
        public bool IsOpen => true;

        public Task<LanHost> HostStartAsync(LanHostStart request, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(request);
            return Task.FromResult(demo.Start(request));
        }

        public Task<bool> HostStopAsync(string gatewayId, CancellationToken cancellationToken = default) => Task.FromResult(demo.Stop(gatewayId));

        public Task<IReadOnlyList<LanHost>> HostsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LanHost>>(demo.Hosts());

        public void Dispose()
        {
        }
    }
}
