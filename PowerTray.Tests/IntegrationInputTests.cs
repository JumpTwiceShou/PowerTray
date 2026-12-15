using System.Net;
using System.Net.Sockets;
using System.Xml.Linq;
using Websocket.Client;

internal static class IntegrationInputTests {
    internal static async Task RunAsync() {
        using var provider = CreateProvider(events: false);
        using GHubManager ghub = new(provider.GetRequiredService<IPublisher<IPCMessage>>());
        List<IPCMessage> events = [];
        using var subscription = provider.GetRequiredService<ISubscriber<IPCMessage>>().Subscribe(events.Add);
        var parse = typeof(GHubManager).GetMethod("ParseSocketMsg", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ResponseMessage>>(ghub);
        void ListDevices(string entries) =>
            parse(ResponseMessage.TextMessage("""{"path":"/devices/list","payload":{"deviceInfos":[""" + entries + "]}}"));
        const string mouse = """{"id":"dev1","extendedDisplayName":"Mouse","capabilities":{"hasBatteryStatus":true}}""";
        ListDevices(mouse + "," + mouse);
        ListDevices("""{"id":"dev1"}""");
        parse(ResponseMessage.TextMessage("""{"path":"/battery/state/changed","payload":{"deviceId":"dev1","percentage":0,"charging":false}}"""));
        parse(ResponseMessage.TextMessage("""{"path":"/battery/state/changed","payload":{"deviceId":"dev1","percentage":101,"charging":false}}"""));
        ListDevices("");
        if (events is not [InitMessage { deviceId: "dev1" }, UpdateMessage { batteryPercentage: 0 }, DeviceOfflineMessage { deviceId: "dev1" }])
            throw new InvalidOperationException("A duplicate or partial G Hub listing must preserve presence until the device is missing.");
        await TestHttpApiAsync();
        byte[] expected = new byte[200_000];
        Random.Shared.NextBytes(expected);
        using MemoryStream source = new(expected);
        using MemoryStream destination = new();
        await UpdateService.CopyInstallerAsync(source, destination, TimeSpan.FromSeconds(1), CancellationToken.None);
        Check(destination.ToArray().SequenceEqual(expected));
        using StalledStream stalled = new();
        try {
            await UpdateService.CopyInstallerAsync(stalled, Stream.Null, TimeSpan.FromMilliseconds(40), CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("A download without further data must expire.");
        } catch (OperationCanceledException) { }
    }

    private static async Task TestHttpApiAsync() {
        using TcpListener port = new(IPAddress.Loopback, 0);
        port.Start();
        int availablePort = ((IPEndPoint)port.LocalEndpoint).Port;
        port.Stop();
        var options = Options.Create(new AppSettings { HTTPServer = new() { Enabled = true, Addr = "127.0.0.1", Port = availablePort } });
        var status = new HttpServerStatus();
        var source = new HttpDevices();
        await using var server = new HttpServer(options, new HttpControllerFactory(source, options, status), status);
        await Task.WhenAll(server.StartAsync(CancellationToken.None), server.StartAsync(CancellationToken.None));
        using HttpClient client = new(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(options.Value.HTTPServer.UrlPrefix) };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        string health;
        while (true) {
            try { health = await client.GetStringAsync("/health", timeout.Token); break; }
            catch (HttpRequestException) { await Task.Delay(30, timeout.Token); }
        }
        using var json = JsonDocument.Parse(health);
        Check(json.RootElement.GetProperty("deviceCount").GetInt32() == 1, "Exclude placeholder devices.");
        string listing = await client.GetStringAsync("/devices", timeout.Token);
        if (!listing.Contains("A &amp; B", StringComparison.Ordinal) || listing.Contains("Not Initialized", StringComparison.Ordinal))
            throw new InvalidOperationException("The device listing must escape names and hide uninitialized devices.");
        foreach (string key in new[] { "test-id", "A & B" }) {
            var xml = XDocument.Parse(await client.GetStringAsync("/device/" + Uri.EscapeDataString(key), timeout.Token));
            Check(xml.Root?.Element("device_id")?.Value == "test-id", key);
        }
        using var missing = await client.GetAsync("/device/missing", timeout.Token);
        Check(missing.StatusCode == HttpStatusCode.NotFound);
    }

    private sealed class HttpDevices : ILogiDeviceCollection {
        public IReadOnlyList<LogiDevice> GetDevices() =>
            [new() { DeviceId = "test-id", DeviceName = "A & B" }, new() { DeviceId = "pending", DeviceName = "Not Initialized" }];
        public void OnInitMessage(InitMessage message) => throw new NotSupportedException();
        public void OnUpdateMessage(UpdateMessage message) => throw new NotSupportedException();
    }

    private sealed class StalledStream : MemoryStream {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
    }
}
