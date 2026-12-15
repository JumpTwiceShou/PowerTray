global using LGSTrayCore;
global using LGSTrayCore.HttpServer;
global using LGSTrayCore.Managers;
global using LGSTrayHID;
global using LGSTrayHID.Features;
global using LGSTrayHID.HidApi;
global using LGSTrayPrimitives;
global using LGSTrayPrimitives.IPC;
global using LGSTrayPrimitives.MessageStructs;
global using LGSTrayUI;
global using MessagePipe;
global using Microsoft.Extensions.DependencyInjection;
global using Microsoft.Extensions.Options;
global using System.Diagnostics;
global using System.IO.Pipes;
global using System.Reflection;
global using System.Text.Json;
global using System.Threading.Channels;
global using System.Windows;
global using static TestSupport;
using System.Runtime.CompilerServices;

internal static class TestSupport {
    internal static void Check(bool condition, string? context = null,
        [CallerArgumentExpression(nameof(condition))] string? expression = null,
        [CallerMemberName] string? test = null, [CallerLineNumber] int line = 0) {
        if (!condition) throw new InvalidOperationException($"{test} (line {line}) failed: {expression}. {context}".TrimEnd());
    }

    internal static async Task ExpectCanceledAsync(Task task, [CallerArgumentExpression(nameof(task))] string? subject = null) {
        try { await task.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException) { return; }
        throw new InvalidOperationException($"Expected cancellation of {subject}.");
    }

    internal static ServiceProvider CreateProvider(bool events = true, bool requests = false) {
        ServiceCollection services = new();
        services.AddMessagePipe();
        if (events) services.AddSingleton<IDistributedSubscriber<IPCMessageType, IPCMessage>,
            InMemoryDistributedSubscriber<IPCMessageType, IPCMessage>>();
        if (requests) services.AddSingleton<IDistributedSubscriber<IPCMessageRequestType, IPCRequestMessage>,
            InMemoryDistributedSubscriber<IPCMessageRequestType, IPCRequestMessage>>();
        return services.BuildServiceProvider();
    }

    internal static Process StartChild(string argument, bool redirect = true) {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("Test runner path is missing.");
        ProcessStartInfo start = new(exe) {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardOutput = redirect, RedirectStandardError = redirect
        };
        if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(TestSupport).Assembly.Location);
        start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new InvalidOperationException($"Failed to start {argument}.");
    }

    internal static async Task RunChild(string argument, int timeoutSeconds) {
        using var child = StartChild(argument);
        var stdout = child.StandardOutput.ReadToEndAsync();
        var stderr = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(timeoutSeconds)); }
        finally { if (!child.HasExited) child.Kill(entireProcessTree: true); }
        Console.Write(await stdout);
        Check(child.ExitCode == 0, $"{argument} failed. {await stderr}");
    }

    internal static void RunSta(Action action, int timeoutSeconds = Timeout.Infinite) {
        Exception? failure = null;
        Thread thread = new(() => {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var timeout = timeoutSeconds < 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(timeoutSeconds);
        if (!thread.Join(timeout)) throw new TimeoutException($"STA thread exceeded {timeout}.");
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
}

internal sealed class TestSettings : IDisposable {
    private readonly string? _previous = PowerTrayConstants.UserDataDirectoryOverrideForTests;
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("PowerTray-test-");
    internal TestSettings() => PowerTrayConstants.UserDataDirectoryOverrideForTests = _directory.FullName;
    public void Dispose() {
        PowerTrayConstants.UserDataDirectoryOverrideForTests = _previous;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()));
        if (!string.Equals(_directory.Parent?.FullName, root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Test directory escaped the temporary root.");
        if (Directory.Exists(_directory.FullName)) _directory.Delete(recursive: true);
    }
}
