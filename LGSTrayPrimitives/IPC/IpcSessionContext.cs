using System.Buffers;
namespace LGSTrayPrimitives.IPC;
public static class IpcSessionContext {
    public const string EnvironmentVariableName = "POWERTRAY_IPC_TOKEN";
    private const long MaximumClockSkewMilliseconds = 120_000;
    private static readonly object Sync = new();
    private static readonly HashSet<(byte Type, string Nonce)> Consumed = [];
    private static readonly PriorityQueue<(byte Type, string Nonce), long> Expirations = new();
    private static byte[] _key = [];
    public static bool IsConfigured { get { lock (Sync) return _key.Length >= 32; } }
    public static string CreateAndSetToken() {
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        SetToken(token);
        return token;
    }
    public static void SetToken(string? token) {
        string normalized = token?.Trim() ?? string.Empty;
        if (normalized.Length < 32) throw new InvalidOperationException("PowerTray IPC token is missing or invalid.");
        byte[] key = normalized.Length % 2 == 0 && normalized.All(Uri.IsHexDigit) ? Convert.FromHexString(normalized)
            : Encoding.UTF8.GetBytes(normalized);
        if (key.Length < 32)
            throw new InvalidOperationException("PowerTray IPC token must contain at least 256 bits of key material.");
        lock (Sync) {
            CryptographicOperations.ZeroMemory(_key);
            _key = key;
            Consumed.Clear();
            Expirations.Clear();
        }
    }
    public static void Sign(IPCMessageType type, IPCMessage message) => SignEnvelope((byte)type, message);
    public static void Sign(IPCMessageRequestType type, IPCRequestMessage message) => SignEnvelope((byte)type, message);
    public static bool Validate(IPCMessageType type, IPCMessage message) => ValidateEnvelope((byte)type, message);
    public static bool Validate(IPCMessageRequestType type, IPCRequestMessage message) => ValidateEnvelope((byte)type, message);
    private static void SignEnvelope<T>(byte type, T message) where T : IpcEnvelope {
        ArgumentNullException.ThrowIfNull(message);
        lock (message) {
            message.nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            message.issuedAtUnixMilliseconds = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            message.authTag = string.Empty;
            var data = SerializeEnvelope(type, message);
            lock (Sync) {
                if (_key.Length == 0) throw new InvalidOperationException("PowerTray IPC session is not configured.");
                message.authTag = Convert.ToHexString(HMACSHA256.HashData(_key, data.WrittenSpan));
            }
        }
    }

    private static bool ValidateEnvelope<T>(byte type, T message) where T : IpcEnvelope {
        ArgumentNullException.ThrowIfNull(message);
        lock (message) {
            string tag = message.authTag;
            if (tag is not { Length: 64 } || message.nonce is not { Length: 32 } ||
                !IsConfigured || !IsCurrent(message.issuedAtUnixMilliseconds, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()) ||
                !message.nonce.All(Uri.IsHexDigit) || !tag.All(Uri.IsHexDigit)) return false;
            message.authTag = string.Empty;
            try {
                var data = SerializeEnvelope(type, message);
                lock (Sync) {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    long issued = message.issuedAtUnixMilliseconds;
                    if (_key.Length == 0 || !IsCurrent(issued, now)) return false;
                    Span<byte> expected = stackalloc byte[HMACSHA256.HashSizeInBytes];
                    HMACSHA256.HashData(_key, data.WrittenSpan, expected);
                    if (!CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(tag))) return false;
                    // A peer's timestamps may arrive out of order. Expire by its
                    // signed timestamp, including the last accepted millisecond.
                    while (Expirations.TryPeek(out var oldest, out long expiresAt) && expiresAt < now) {
                        Expirations.Dequeue();
                        Consumed.Remove(oldest);
                    }
                    var entry = (type, message.nonce);
                    if (!Consumed.Add(entry)) return false;
                    Expirations.Enqueue(entry, issued + MaximumClockSkewMilliseconds);
                    return true;
                }
            } catch (Exception ex) when (ex is MessagePackSerializationException or InvalidOperationException or CryptographicException) {
                return false;
            } finally { message.authTag = tag; }
        }
    }
    private static bool IsCurrent(long issued, long now) =>
        issued >= now - MaximumClockSkewMilliseconds && issued <= now + MaximumClockSkewMilliseconds;
    private static ArrayBufferWriter<byte> SerializeEnvelope<T>(byte type, T message) where T : IpcEnvelope {
        // Serialize as the original message/request union, with its one-byte type prefix.
        ArrayBufferWriter<byte> data = new(256);
        data.GetSpan(1)[0] = type;
        data.Advance(1);
        MessagePackSerializer.Serialize(data, message);
        return data;
    }
}
