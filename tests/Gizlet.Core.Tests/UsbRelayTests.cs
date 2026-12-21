using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Gizlet.Core.Lan;

namespace Gizlet.Core.Tests;

public class UsbRelayTests
{
    static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task FrameRoundTripsAcrossFragmentedStream()
    {
        var hello = new UsbHello(UsbRelayProto.ProtocolVersion, "Test PC", "windows", true);
        var f1 = UsbRelayFrame.Hello(hello);
        var f2 = UsbRelayFrame.TcpData(42, Encoding.UTF8.GetBytes("hello usb"), fin: true);
        var f3 = UsbRelayFrame.Ping(9);

        using var ms = new MemoryStream();
        await f1.WriteAsync(ms, Ct);
        await f2.WriteAsync(ms, Ct);
        await f3.WriteAsync(ms, Ct);
        ms.Position = 0;

        using var trickle = new OneByteStream(ms);
        var d1 = await UsbRelayFrame.ReadAsync(trickle, Ct);
        var d2 = await UsbRelayFrame.ReadAsync(trickle, Ct);
        var d3 = await UsbRelayFrame.ReadAsync(trickle, Ct);
        var eof = await UsbRelayFrame.ReadAsync(trickle, Ct);

        Assert.NotNull(d1);
        Assert.Equal(UsbRelayProto.TypeHello, d1.Type);
        var decodedHello = JsonSerializer.Deserialize<UsbHello>(d1.Payload.Span);
        Assert.Equal(hello, decodedHello);

        Assert.NotNull(d2);
        Assert.Equal(UsbRelayProto.TypeTcpData, d2.Type);
        Assert.Equal(UsbRelayProto.FlagFin, d2.Flags);
        Assert.Equal(42u, d2.StreamId);
        Assert.Equal("hello usb", Encoding.UTF8.GetString(d2.Payload.Span));

        Assert.NotNull(d3);
        Assert.Equal(UsbRelayProto.TypePing, d3.Type);
        Assert.Equal(9u, d3.StreamId);
        Assert.Null(eof);
    }

    [Fact]
    public void TargetEncodingAndSecurityBlockingWork()
    {
        var publicV4 = IPAddress.Parse("1.1.1.1");
        var encodedV4 = UsbRelayProto.EncodeTarget(publicV4, 443);
        Assert.True(UsbRelayProto.TryDecodeTarget(encodedV4, out var decV4, out var usedV4));
        Assert.Equal(7, usedV4);
        Assert.Equal(new IPEndPoint(publicV4, 443), decV4);
        Assert.False(UsbRelayProto.IsBlockedAddress(publicV4));

        var publicV6 = IPAddress.Parse("2606:4700:4700::1111");
        var encodedV6 = UsbRelayProto.EncodeTarget(publicV6, 53);
        Assert.True(UsbRelayProto.TryDecodeTarget(encodedV6, out var decV6, out var usedV6));
        Assert.Equal(19, usedV6);
        Assert.Equal(new IPEndPoint(publicV6, 53), decV6);
        Assert.False(UsbRelayProto.IsBlockedAddress(publicV6));

        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Loopback));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("127.5.6.7")));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Any));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("169.254.1.2")));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.IPv6Loopback));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.IPv6Any));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("fe80::2")));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("::ffff:127.0.0.1")));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("::ffff:169.254.10.20")));

        var hostLan = IPAddress.Parse("192.168.1.50");
        var locals = new HashSet<IPAddress> { hostLan };
        Assert.True(UsbRelayProto.IsBlockedAddress(hostLan, locals));
        Assert.True(UsbRelayProto.IsBlockedAddress(IPAddress.Parse("::ffff:192.168.1.50"), locals));
        Assert.False(UsbRelayProto.IsBlockedAddress(publicV4, locals));

        Assert.True(UsbRelayProto.IsGizletMac([0x02, 0x67, 0x7A, 0x11, 0x22, 0x02]));
        Assert.False(UsbRelayProto.IsGizletMac([0x00, 0x11, 0x22, 0x33, 0x44, 0x55]));
    }

    [Fact]
    public async Task DnsParsesAndSynthesizesResponse()
    {
        byte[] query =
        [
            0x12, 0x34, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x09, 0x6C, 0x6F, 0x63, 0x61, 0x6C, 0x68, 0x6F, 0x73, 0x74, 0x00,
            0x00, 0x01, 0x00, 0x01,
        ];
        Assert.True(UsbRelayDns.TryParseQuestion(query, out var q));
        Assert.NotNull(q);
        Assert.Equal(0x1234, q.Id);
        Assert.Equal("localhost", q.Name);
        Assert.Equal(1, q.QType);
        Assert.Equal(1, q.QClass);

        var reply = await UsbRelayDns.ResolveAsync(query, Ct);
        Assert.True(reply.Length >= 12 + q.QuestionBytes.Length + 16);
        Assert.Equal(0x12, reply[0]);
        Assert.Equal(0x34, reply[1]);
        Assert.Equal(0x80, reply[2] & 0x80);
        Assert.Equal(0, reply[3] & 0x0F);

        var refused = UsbRelayDns.ErrorReply(query, 5);
        Assert.Equal(5, refused[3] & 0x0F);
    }

    [Fact]
    public async Task FinderPrefersUsbAddressOverReportedWifiAddress()
    {
        var wifiIp = IPAddress.Parse("10.0.8.23");
        var usbIp = IPAddress.Parse("169.254.9.2");
        var probe = new FakeProbe(new Dictionary<IPAddress, string>
        {
            [wifiIp] = LanTests.KeyA,
            [usbIp] = LanTests.KeyA,
        });
        var device = new AccountDevice
        {
            Id = "sa",
            ClientId = AccountDevice.HandheldClient,
            Name = "gizlet-a1b2",
            Lan = new LanInfo { Key = LanTests.KeyA, Host = "gizlet-a1b2", Addresses = ["10.0.8.23"], Access = true },
        };
        var finder = new HandheldFinder(probe, null);
        var preferred = new Dictionary<string, IReadOnlyList<IPAddress>>(StringComparer.Ordinal)
        {
            ["sa"] = [usbIp],
        };

        var found = await finder.FindAsync([device], null, preferred, Ct);
        Assert.Equal(PresenceKind.Found, found.Presence["sa"].Kind);
        Assert.Equal(usbIp, found.Presence["sa"].Address);
    }

    [Fact]
    public async Task RelaySessionBlocksLoopbackAndForwardsWhenAllowedForTest()
    {
        using var relayListener = new TcpListener(IPAddress.Loopback, 0);
        relayListener.Start();
        using var echoListener = new TcpListener(IPAddress.Loopback, 0);
        echoListener.Start();
        try
        {
            var relayPort = ((IPEndPoint)relayListener.LocalEndpoint).Port;
            var echoPort = ((IPEndPoint)echoListener.LocalEndpoint).Port;

            var echoTask = Task.Run(async () =>
            {
                using var c = await echoListener.AcceptTcpClientAsync(Ct);
                var s = c.GetStream();
                var buf = new byte[1024];
                var n = await s.ReadAsync(buf, Ct);
                if (n > 0) await s.WriteAsync(buf.AsMemory(0, n), Ct);
            }, Ct);

            // 1. Default session must block 127.0.0.1 with AckBlocked.
            UsbHelloAck? gotAck = null;
            await using (var blockedSession = new UsbRelaySession(
                new IPEndPoint(IPAddress.Loopback, relayPort), "Test PC", shareInternet: true,
                ack => gotAck = ack, _ => { }))
            {
                blockedSession.Start();
                using var serverConn = await relayListener.AcceptTcpClientAsync(Ct);
                var stream = serverConn.GetStream();

                var helloFrame = await UsbRelayFrame.ReadAsync(stream, Ct);
                Assert.NotNull(helloFrame);
                Assert.Equal(UsbRelayProto.TypeHello, helloFrame.Type);
                var hello = JsonSerializer.Deserialize<UsbHello>(helloFrame.Payload.Span);
                Assert.NotNull(hello);
                Assert.Equal("Test PC", hello.Host);
                Assert.Equal("windows", hello.Os);
                Assert.True(hello.ShareInternet);

                var ack = new UsbHelloAck(1, "r36-win", "R36MAX2", false, "", "169.254.1.2", "fe80::2");
                await UsbRelayFrame.HelloAck(ack).WriteAsync(stream, Ct);

                var openPayload = UsbRelayProto.EncodeTarget(IPAddress.Loopback, (ushort)echoPort);
                await new UsbRelayFrame(UsbRelayProto.TypeTcpOpen, 0, 1, openPayload).WriteAsync(stream, Ct);
                var ackFrame = await ReadTypeAsync(stream, UsbRelayProto.TypeTcpOpenAck, Ct);
                Assert.Equal(1u, ackFrame.StreamId);
                Assert.Equal(UsbRelayProto.AckBlocked, ackFrame.Payload.Span[0]);

                await UsbRelayFrame.Ping(77).WriteAsync(stream, Ct);
                var pong = await ReadTypeAsync(stream, UsbRelayProto.TypePong, Ct);
                Assert.Equal(77u, pong.StreamId);

                await blockedSession.SetShareInternetAsync(false);
                var policyFrame = await ReadTypeAsync(stream, UsbRelayProto.TypePolicyUpdate, Ct);
                var policy = JsonSerializer.Deserialize<UsbPolicyUpdate>(policyFrame.Payload.Span);
                Assert.NotNull(policy);
                Assert.False(policy.ShareInternet);
            }
            Assert.Equal("r36-win", gotAck?.Hostname);

            // 2. With AllowLoopbackForTests, TCP echo works end-to-end.
            await using (var echoSession = new UsbRelaySession(
                new IPEndPoint(IPAddress.Loopback, relayPort), "Test PC", shareInternet: true,
                _ => { }, _ => { }) { AllowLoopbackForTests = true })
            {
                echoSession.Start();
                using var serverConn = await relayListener.AcceptTcpClientAsync(Ct);
                var stream = serverConn.GetStream();

                _ = await UsbRelayFrame.ReadAsync(stream, Ct); // HELLO
                var ack = new UsbHelloAck(1, "r36-echo", "R36S", false, "", null, "fe80::2");
                await UsbRelayFrame.HelloAck(ack).WriteAsync(stream, Ct);

                var openPayload = UsbRelayProto.EncodeTarget(IPAddress.Loopback, (ushort)echoPort);
                await new UsbRelayFrame(UsbRelayProto.TypeTcpOpen, 0, 5, openPayload).WriteAsync(stream, Ct);
                var openAck = await ReadTypeAsync(stream, UsbRelayProto.TypeTcpOpenAck, Ct);
                Assert.Equal(UsbRelayProto.AckOk, openAck.Payload.Span[0]);

                var payload = Encoding.UTF8.GetBytes("windows-usb-relay");
                await UsbRelayFrame.TcpData(5, payload).WriteAsync(stream, Ct);
                var echoed = await ReadTypeAsync(stream, UsbRelayProto.TypeTcpData, Ct);
                Assert.Equal(5u, echoed.StreamId);
                Assert.Equal("windows-usb-relay", Encoding.UTF8.GetString(echoed.Payload.Span));
                await UsbRelayFrame.TcpClose(5).WriteAsync(stream, Ct);
            }
            await echoTask;
        }
        finally
        {
            relayListener.Stop();
            echoListener.Stop();
        }
    }

    [Fact]
    public async Task RelaySessionAcceptsSmallFrameBurstWithinAdvertisedByteWindowAndHalfClose()
    {
        using var relayListener = new TcpListener(IPAddress.Loopback, 0);
        relayListener.Start();
        using var upstreamListener = new TcpListener(IPAddress.Loopback, 0);
        upstreamListener.Start();
        try
        {
            var relayPort = ((IPEndPoint)relayListener.LocalEndpoint).Port;
            var upstreamPort = ((IPEndPoint)upstreamListener.LocalEndpoint).Port;

            using var received = new MemoryStream();
            var upstreamTask = Task.Run(async () =>
            {
                using var c = await upstreamListener.AcceptTcpClientAsync(Ct);
                var s = c.GetStream();
                // Half-close server->client direction immediately while continuing to read upload.
                c.Client.Shutdown(SocketShutdown.Send);
                await Task.Delay(50, Ct);
                var buf = new byte[4096];
                while (true)
                {
                    var n = await s.ReadAsync(buf, Ct);
                    if (n == 0) break;
                    received.Write(buf, 0, n);
                }
            }, Ct);

            await using var session = new UsbRelaySession(
                new IPEndPoint(IPAddress.Loopback, relayPort), "Test PC", shareInternet: true,
                _ => { }, _ => { }) { AllowLoopbackForTests = true };
            session.Start();

            using var serverConn = await relayListener.AcceptTcpClientAsync(Ct);
            var stream = serverConn.GetStream();
            _ = await UsbRelayFrame.ReadAsync(stream, Ct); // HELLO
            await UsbRelayFrame.HelloAck(new UsbHelloAck(1, "r36-burst", "R36S", false, "", null, "fe80::2")).WriteAsync(stream, Ct);

            var openPayload = UsbRelayProto.EncodeTarget(IPAddress.Loopback, (ushort)upstreamPort);
            await new UsbRelayFrame(UsbRelayProto.TypeTcpOpen, 0, 9, openPayload).WriteAsync(stream, Ct);
            var openAck = await ReadTypeAsync(stream, UsbRelayProto.TypeTcpOpenAck, Ct);
            Assert.Equal(UsbRelayProto.AckOk, openAck.Payload.Span[0]);

            // Wait for upstream FIN so UpstreamEof is set before our upload burst + graceful FIN.
            var upstreamFin = await ReadTypeAsync(stream, UsbRelayProto.TypeTcpClose, Ct);
            Assert.Equal(UsbRelayProto.FlagFin, upstreamFin.Flags);

            // Send 120 small frames (more than 64 frames, well inside 262,144 byte window), then graceful FIN.
            var chunk = new byte[64];
            Array.Fill(chunk, (byte)'Z');
            for (var i = 0; i < 120; i++)
            {
                await UsbRelayFrame.TcpData(9, chunk).WriteAsync(stream, Ct);
            }
            await UsbRelayFrame.TcpClose(9, rst: false).WriteAsync(stream, Ct);

            await upstreamTask;
            Assert.Equal(120 * 64, received.Length);
        }
        finally
        {
            relayListener.Stop();
            upstreamListener.Stop();
        }
    }

    [Fact]
    public void GamepadProtocolBackwardCompatibilityAndMapping()
    {
        // Older OS HelloAck JSON without gamepad fields deserializes cleanly as false.
        var legacyJson = """{"v":1,"hostname":"gizlet-old","model":"R36S","signed_in":false,"key_prefix":"","ipv6_ll":"fe80::2"}"""u8;
        var legacy = System.Text.Json.JsonSerializer.Deserialize<UsbHelloAck>(legacyJson);
        Assert.NotNull(legacy);
        Assert.False(legacy.GamepadAvailable);
        Assert.False(legacy.GamepadActive);

        // Modern HelloAck round-trips gamepad capability and active state.
        var modern = new UsbHelloAck(1, "gizlet-7b01", "R36MAX2", false, "", null, "fe80::2", GamepadAvailable: true, GamepadActive: true);
        var modernFrame = UsbRelayFrame.HelloAck(modern);
        var decoded = System.Text.Json.JsonSerializer.Deserialize<UsbHelloAck>(modernFrame.Payload.Span);
        Assert.Equal(modern, decoded);

        // PolicyUpdate omits gamepad_mode when null and serializes it when explicitly toggled.
        var shareOnly = UsbRelayFrame.PolicyUpdate(shareInternet: true);
        Assert.DoesNotContain("gamepad_mode", System.Text.Encoding.UTF8.GetString(shareOnly.Payload.Span), StringComparison.Ordinal);

        var withGamepad = UsbRelayFrame.PolicyUpdate(shareInternet: true, gamepadMode: true);
        var decodedPolicy = System.Text.Json.JsonSerializer.Deserialize<UsbPolicyUpdate>(withGamepad.Payload.Span);
        Assert.NotNull(decodedPolicy);
        Assert.True(decodedPolicy.ShareInternet);
        Assert.True(decodedPolicy.GamepadMode);

        // Gizlet USB HID Gamepad matching and SDL mapping string.
        Assert.True(GizletUsbGamepad.IsMatch(0x1D6B, 0x0104, 0x0200, "R36MAX2"));
        Assert.True(GizletUsbGamepad.IsMatch(0x1D6B, 0x0104, 0x0100, "Gizlet R36S"));
        Assert.False(GizletUsbGamepad.IsMatch(0x1D6B, 0x0104, 0x0100, "Other Gadget"));
        Assert.False(GizletUsbGamepad.IsMatch(0x054C, 0x09CC, 0x0200, "Gizlet"));

        var line = GizletUsbGamepad.SdlMappingLine("030000006b1d00000401000000020000", "Gizlet R36MAX2, Rev 2");
        Assert.StartsWith("030000006b1d00000401000000020000,Gizlet R36MAX2  Rev 2,", line, StringComparison.Ordinal);
        Assert.Contains("a:b0,b:b1,y:b2,x:b3,", line, StringComparison.Ordinal);
        Assert.Contains("guide:b10,leftstick:b11,rightstick:b12,", line, StringComparison.Ordinal);
        Assert.Contains("lefttrigger:a2,rightx:a3,righty:a4,righttrigger:a5,", line, StringComparison.Ordinal);
        Assert.Contains("platform:Windows,", line, StringComparison.Ordinal);
    }

    static async Task<UsbRelayFrame> ReadTypeAsync(Stream stream, byte expectedType, CancellationToken ct)
    {
        while (true)
        {
            var frame = await UsbRelayFrame.ReadAsync(stream, ct);
            Assert.NotNull(frame);
            if (frame.Type == UsbRelayProto.TypePing)
            {
                await UsbRelayFrame.Pong(frame.StreamId).WriteAsync(stream, ct);
                continue;
            }
            if (frame.Type == expectedType) return frame;
        }
    }

    sealed class FakeProbe(Dictionary<IPAddress, string> map) : IHandheldProbe
    {
        public Task<string?> KeyAtAsync(IPAddress address, CancellationToken cancellationToken) =>
            Task.FromResult(map.TryGetValue(address, out var key) ? key : null);
    }

    sealed class OneByteStream(Stream inner) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, Math.Min(1, count));
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
