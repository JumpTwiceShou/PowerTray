using Microsoft.Extensions.DependencyInjection;
namespace LGSTrayPrimitives.IPC;
internal static class MessagePipeDiagnosticsPolicy {
#if DEBUG
    public const bool CaptureStackTrace = true;
#else
    public const bool CaptureStackTrace = false;
#endif
}

public static class MessagePipeHelper {
    public static void AddLGSMessagePipe(this IServiceCollection services, bool hostAsServer = false) {
        services.AddMessagePipe(options => {
            options.EnableCaptureStackTrace = MessagePipeDiagnosticsPolicy.CaptureStackTrace;
        });
        const string events = "PowerTray.HidToUi";
        const string requests = "PowerTray.UiToHid";
        if (hostAsServer)
            AddEndpoints<IPCMessageType, IPCMessage, IPCMessageRequestType, IPCRequestMessage>(services, events, requests);
        else AddEndpoints<IPCMessageRequestType, IPCRequestMessage, IPCMessageType, IPCMessage>(services, requests, events);
    }

    private static void AddEndpoints<TInKey, TIn, TOutKey, TOut>(IServiceCollection services, string inbound, string outbound)
        where TInKey : notnull where TOutKey : notnull {
        services.AddSingleton<InMemoryDistributedSubscriber<TInKey, TIn>>();
        services.AddSingleton(provider => new NamedPipeReceiver<TInKey, TIn>(
            IpcNameScope.MessagePipeName(inbound), provider.GetRequiredService<IAsyncPublisher<TInKey, TIn>>()));
        services.AddSingleton<IDistributedSubscriber<TInKey, TIn>>(provider => {
            _ = provider.GetRequiredService<NamedPipeReceiver<TInKey, TIn>>();
            return provider.GetRequiredService<InMemoryDistributedSubscriber<TInKey, TIn>>();
        });
        services.AddSingleton<IDistributedPublisher<TOutKey, TOut>>(provider => {
            // Start listening before an outgoing request can receive a reply.
            _ = provider.GetRequiredService<NamedPipeReceiver<TInKey, TIn>>();
            return new NamedPipePublisher<TOutKey, TOut>(IpcNameScope.MessagePipeName(outbound));
        });
    }
}
