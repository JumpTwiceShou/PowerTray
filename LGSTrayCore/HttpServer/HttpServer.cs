using EmbedIO;
using EmbedIO.Net;
using EmbedIO.WebApi;
namespace LGSTrayCore.HttpServer;
public sealed class HttpServer(IOptions<AppSettings> appSettings, HttpControllerFactory httpControllerFactory,
        HttpServerStatus status) : IHostedService, IDisposable, IAsyncDisposable {
    private readonly AppSettings _appSettings = appSettings.Value;
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly object _serverSync = new();
    private WebServer? _server;
    private Task? _supervisorTask;
    private bool _disposed;
    public Task StartAsync(CancellationToken cancellationToken) {
        lock (_serverSync) {
            ObjectDisposedException.ThrowIf(_disposed, this);
            CancellationToken lifetime = _lifetimeCts.Token;
            _supervisorTask ??= Task.Run(() => RunSupervisorAsync(lifetime), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        Task? supervisor;
        WebServer? server;
        lock (_serverSync) {
            if (_disposed) return;
            _lifetimeCts.Cancel();
            supervisor = _supervisorTask;
            server = _server;
        }
        server?.Dispose();
        if (supervisor != null) await supervisor.WaitAsync(cancellationToken).ConfigureAwait(false);
        status.MarkStopped();
    }

    public void Dispose() {
        lock (_serverSync) {
            if (_disposed) return;
            _disposed = true;
            _lifetimeCts.Cancel();
            _server?.Dispose();
            _server = null;
            _lifetimeCts.Dispose();
        }
        GC.SuppressFinalize(this);
    }

    public async ValueTask DisposeAsync() {
        if (_disposed) return;
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
        try { await StopAsync(timeout.Token).ConfigureAwait(false); } finally { Dispose(); }
    }
    private async Task RunSupervisorAsync(CancellationToken cancellationToken) {
        int consecutiveFailures = 0;
        while (!cancellationToken.IsCancellationRequested) {
            WebServer? server = null;
            try {
                server = CreateServer(_appSettings, httpControllerFactory);
                lock (_serverSync) _server = server;
                status.MarkRunning();
                DateTimeOffset startedAt = DateTimeOffset.UtcNow;
                await server.RunAsync(cancellationToken);
                if (DateTimeOffset.UtcNow - startedAt > TimeSpan.FromSeconds(30)) consecutiveFailures = 0;
                if (!cancellationToken.IsCancellationRequested)
                    throw new InvalidOperationException("PowerTray HTTP server stopped unexpectedly.");
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) {
                consecutiveFailures++;
                string error = $"{ex.GetType().Name}: {ex.Message}";
                Debug.WriteLine($"PowerTray HTTP server failed: {error}");
                status.MarkRestarting(error);
                int delaySeconds = Math.Min(30, 1 << Math.Min(consecutiveFailures, 5));
                try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken); }
                catch (OperationCanceledException) { break; }
            } finally {
                lock (_serverSync) { if (ReferenceEquals(_server, server)) _server = null; }
                server?.Dispose();
            }
        }
        status.MarkStopped();
    }

    private static WebServer CreateServer(AppSettings appSettings, HttpControllerFactory httpControllerFactory) {
        EndPointManager.UseIpv6 = appSettings.HTTPServer.UseIpv6;
        return new WebServer(options => options.WithUrlPrefix(appSettings.HTTPServer.UrlPrefix))
            .WithWebApi("/", module => module.WithController(httpControllerFactory.CreateController));
    }
}
