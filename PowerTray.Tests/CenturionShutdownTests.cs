internal static class CenturionShutdownTests {
    internal static async Task RunAsync() {
        foreach (bool bridge in new[] { false, true }) {
            await TestDisposalAsync(bridge, afterAck: false);
            await TestClosedChannelAsync(bridge);
            await TestSuccessfulResponseAsync(bridge);
            await using HidppDevices device = CreateDevice();
            Task<byte[]?> late = BeginRequest(device, bridge, timeout: 35);
            // This valid frame arrives after the caller's budget but inside the old 200ms read slice.
            await Task.Delay(100);
            Responses(device).Writer.TryWrite(Frame(device, bridge
                ? [5, 0x10, 0, 0, 0, 3, 0x02, 0x42] : [3, 0x02, 0x42]));
            Check(await late.WaitAsync(TimeSpan.FromSeconds(1)) == null);
        }
        await using (HidppDevices device = CreateDevice()) {
            Task<byte[]?> request = BeginRequest(device, bridge: true);
            Responses(device).Writer.TryWrite(Frame(device, [5, 0x10, 0, 0, 0, 3, 0x02, 0x42]));
            Check(await request.WaitAsync(TimeSpan.FromSeconds(1)) is [0x42]);
        }
        var endpoint = new HidEndpointInfo("test", Guid.Empty, 0x046d, 0x0aba, 0, null, null, "serial1", "path",
            "opened", 0xff00, 1, 0, HidppMessageType.CENTURION);
        Check(endpoint.GroupKey != (endpoint with { SerialNumberHash = "serial2" }).GroupKey);
        await TestFeatureEnumerationAsync();
        await TestRetiringReaderAsync();
        await TestCenturionPollOwnershipAsync();
        await TestDiscoveryConcurrencyAsync();
        await TestCenturionFeaturePagesAsync();
        await TestDisposalAsync(bridge: true, afterAck: true);
        await TestProbeDisposalAsync();
        Console.WriteLine("Centurion shutdown, terminal channel closure, and successful response tests passed.");
    }

    private static async Task TestCenturionPollOwnershipAsync() {
        await using HidppDevices device = CreateDevice();
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var ensure = typeof(HidppDevices).GetMethod("EnsureCenturionPolling", flags)!;
        var workers = (List<Task>)typeof(HidppDevices).GetField("_backgroundTasks", flags)!.GetValue(device)!;
        Parallel.For(0, 16, _ => ensure.Invoke(device, null));
        Check(workers.Count == 1);
        Task worker = workers.Single();
        await device.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2));
        Check(worker.IsCompleted);
    }

    private static async Task TestDiscoveryConcurrencyAsync() {
        await using var session = CreateDevice();
        var active = (Dictionary<ushort, HidppDevice>)session.DeviceCollection;
        var original = new HidppDevice(session, 1);
        lock (active) active.Add(1, original);
        var snapshot = session.SnapshotDevices();
        lock (active) active.Clear();
        Check(snapshot is [var saved] && ReferenceEquals(saved, original) && session.SnapshotDevices().Length == 0);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int unexpected = 0;
        using var scheduler = new RediscoveryScheduler(async (reason, _, token) => {
            if (reason == "arrival") {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
            } else if (reason == "obsolete") Interlocked.Increment(ref unexpected);
            return false;
        }, CancellationToken.None, [TimeSpan.Zero]);
        var arrival = scheduler.RestartArrivalBurst("arrival");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var obsolete = scheduler.ScheduleLatest(TimeSpan.FromMinutes(1), "obsolete");
        await scheduler.ScheduleLatest(TimeSpan.Zero, "current");
        await obsolete.WaitAsync(TimeSpan.FromSeconds(3));
        Check(!arrival.IsCompleted);
        var replacements = Enumerable.Range(0, 128)
            .Select(_ => Task.Run(() => scheduler.RestartArrivalBurst("replacement"))).ToArray();
        await Task.WhenAll(replacements.Append(arrival)).WaitAsync(TimeSpan.FromSeconds(5));
        Check(unexpected == 0, "Superseded scheduled work must not run.");
    }

    private static async Task TestCenturionFeaturePagesAsync() {
        List<byte> requests = [];
        Task<byte[]?> Respond(byte index, byte function, byte[] data) {
            if (index == 0) return Task.FromResult<byte[]?>([1, 0, 0]);
            if (function == 0) return Task.FromResult<byte[]?>([6]);
            requests.Add(data[0]);
            return Task.FromResult<byte[]?>(data[0] switch {
                0 => null,
                1 => [2, 1, 4, 0, 1, 1, 0, 0, 2],
                3 => [0],
                4 => [3, 1, 4, 0, 3, 1, 1, 0, 2, 2, 0, 0, 0],
                _ => throw new InvalidOperationException("Unexpected page request")
            });
        }
        var discovery = await HidppDevices.DiscoverCenturionFeaturesAsync(Respond);
        Check(requests.SequenceEqual(new byte[] { 0, 1, 3, 4 }));
        Check(discovery.Features[0x0104] == 4 && discovery.Features[0x0101] == 5 && !discovery.Features.ContainsKey(0x0200),
            "The newest duplicate should win and features outside the declared count must be ignored.");
        Check(discovery.Descriptors.Single(d => d.FeatureId == 0x0104).Version == 3);
    }

    private static async Task TestDisposalAsync(bool bridge, bool afterAck) {
        await using HidppDevices device = CreateDevice();
        if (afterAck) Responses(device).Writer.TryWrite(Frame(device, [5, 0x12]));
        Task<byte[]?> request = BeginRequest(device, bridge);
        device.TrackBackgroundTask(request);
        Check(!request.IsCompleted);
        Stopwatch timer = Stopwatch.StartNew();
        await device.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check(request.IsCanceled);
        Check(timer.Elapsed < TimeSpan.FromMilliseconds(750));
        Console.WriteLine($"Centurion disposal bridge={bridge} afterAck={afterAck}: {timer.ElapsedMilliseconds}ms");
    }

    private static async Task TestClosedChannelAsync(bool bridge) {
        await using HidppDevices device = CreateDevice();
        Task<byte[]?> request = BeginRequest(device, bridge);
        device.TrackBackgroundTask(request);
        Responses(device).Writer.TryComplete();
        try {
            await request.WaitAsync(TimeSpan.FromMilliseconds(750));
            throw new InvalidOperationException("A closed response channel must terminate the whole request.");
        } catch (ChannelClosedException) { }
    }

    private static async Task TestSuccessfulResponseAsync(bool bridge) {
        await using HidppDevices device = CreateDevice();
        Task<byte[]?> request = BeginRequest(device, bridge);
        // Cross a normal 200ms read timeout; it must remain retryable.
        await Task.Delay(250);
        if (bridge) {
            Responses(device).Writer.TryWrite(Frame(device, [5, 0x12]));
            Responses(device).Writer.TryWrite(Frame(device, [5, 0x10, 0, 0, 0, 3, 0x02, 0x42]));
        } else Responses(device).Writer.TryWrite(Frame(device, [3, 0x02, 0x42]));
        byte[]? response = await request.WaitAsync(TimeSpan.FromSeconds(2));
        Check(response is [0x42]);
    }

    private static async Task TestFeatureEnumerationAsync() {
        foreach (byte count in new byte[] { 0, 2, 64, 65, 254, 255 }) {
            byte batteryIndex = (byte)Math.Min((int)count, 254);
            List<int> indices = [];
            int lookups = 0;
            Task<Hidpp20> Respond(byte[] request) {
                byte[] result = (byte[])request.Clone();
                Array.Clear(result, 4, 3);
                if (request[2] == 0) {
                    lookups++;
                    int id = (request[4] << 8) | request[5];
                    result[4] = id == 1 ? (byte)1 : id == 0x1004 ? batteryIndex : (byte)0;
                } else if ((request[3] >> 4) == 0) result[4] = count;
                else {
                    byte i = request[4];
                    indices.Add(i);
                    ushort id = i == batteryIndex ? (ushort)0x1004 : i == 1 ? (ushort)1 : (ushort)(0x3000 + i);
                    result[4] = (byte)(id >> 8);
                    result[5] = (byte)id;
                }
                return Task.FromResult((Hidpp20)result);
            }
            var map = await HidppDevice.ReadFeatureMapAsync(1, Respond);
            Check(map != null && map[0] == 0 && map[1] == 1);
            Check(indices.SequenceEqual(Enumerable.Range(1, Math.Min((int)count, 64))));
            Check(count == 0 || map!.GetValueOrDefault((ushort)0x1004) == batteryIndex);
            Check(lookups <= 7);
        }
        Check(await HidppDevice.ReadFeatureMapAsync(1, _ => Task.FromResult((Hidpp20)new byte[7])) == null);
    }

    private static async Task TestRetiringReaderAsync() {
        await using HidppDevices device = CreateDevice();
        using SafeHidDeviceHandle invalid = new(IntPtr.Zero);
        using ManualResetEventSlim release = new(false);
        Thread reader = new(() => release.Wait()) { IsBackground = true };
        var readers = (Dictionary<SafeHidDeviceHandle, Thread>)typeof(HidppDevices)
            .GetField("_readerThreads", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(device)!;
        readers.Add(invalid, reader);
        reader.Start();
        try {
            await device.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            Check(device.HasRetiringReader && device.LifetimeToken.IsCancellationRequested);
        } finally {
            release.Set();
            reader.Join();
        }
        Check(!device.HasRetiringReader);
    }

    private static async Task TestProbeDisposalAsync() {
        await using HidppDevices device = CreateDevice();
        typeof(HidppDevices).GetField("_centurionReportId", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(device, CenturionFrameCodec.AddressedReportId);
        Task probe = (Task)typeof(HidppDevices).GetMethod("ProbeCenturionDeviceAddressAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(device, null)!;
        device.TrackBackgroundTask(probe);
        await device.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        Check(probe.IsCanceled);
    }
    private static HidppDevices CreateDevice() => new(new HidEndpointInfo(
        "test-unopened-device", Guid.NewGuid(), 0x046d, 0x0aba, 0,
        null, null, null, "test-path", "not-opened", 0xff00, 1, 0, HidppMessageType.CENTURION), null);
    private static Task<byte[]?> BeginRequest(HidppDevices device, bool bridge, int timeout = 1500) {
        string method = bridge ? "CenturionBridgeRequestAsync" : "CenturionRequestAsync";
        object[] arguments = bridge
            ? [(byte)5, (byte)3, (byte)0, Array.Empty<byte>(), timeout]
            : [(byte)3, (byte)0, Array.Empty<byte>(), timeout];
        return (Task<byte[]?>)typeof(HidppDevices).GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(device, arguments)!;
    }
    private static Channel<byte[]> Responses(HidppDevices device) =>
        (Channel<byte[]>)typeof(HidppDevices).GetField("_channel", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(device)!;
    private static byte[] Frame(HidppDevices device, byte[] payload) =>
        CenturionFrameCodec.BuildFrame(device.CenturionReportId, device.CenturionDeviceAddress, payload);
}
