namespace LGSTrayHID;
internal sealed record HidppDeviceIdentity(string Identifier, string Source, string? UnitId, string? ModelId,
    bool SerialNumberSupported, string? SerialNumber, string? DeviceInfoRawResponse, string? SerialRawResponse,
    string? FallbackReason) {
    public override string ToString() => Source; // Never include raw serial numbers in logs.
    public static HidppDeviceIdentity FromDeviceInformation(string deviceName, ushort productId, byte deviceIdx,
        int interfaceNumber, string receiverStableId, string persistentEndpointAlias, byte[]? deviceInfoRawResponse,
        byte[]? deviceInfoParams, byte[]? serialRawResponse, byte[]? serialParams) {
        bool valid = deviceInfoParams is { Length: >= 15 };
        string? unit = valid ? Convert.ToHexString(deviceInfoParams!, 1, 4) : null;
        string? model = valid ? Convert.ToHexString(deviceInfoParams!, 7, 6) : null;
        bool supportsSerial = valid && (deviceInfoParams![14] & 1) != 0;
        string? serial = FormatBytes(serialParams);
        HidppDeviceIdentity Identity(string id, string source, string? reason = null) =>
            new(id, source, unit, model, supportsSerial, IsMeaningfulTextIdentifier(serial) ? serial : null,
                FormatBytes(deviceInfoRawResponse), FormatBytes(serialRawResponse), reason);
        if (IsMeaningfulTextIdentifier(serial)) return Identity(serial!, "deviceInfoSerial");
        bool hasModel = IsMeaningfulTextIdentifier(model);
        if (IsMeaningfulTextIdentifier(unit))
            return Identity(hasModel ? $"{unit}-{model}" : unit!, "deviceInfoUnitId", supportsSerial ? "invalidSerialResponse" : null);
        if (!string.IsNullOrWhiteSpace(receiverStableId)) {
            string key = $"receiver-slot|{receiverStableId}|{productId:X4}|{deviceIdx:X2}|{interfaceNumber}|{(hasModel ? model : "")}";
            return Identity(PersistentDeviceIdentityStore.GetOrCreate(key), "receiverPairingSlot",
                hasModel ? "unitIdMissing" : "deviceInformationIncomplete");
        }
        return CreatePersistentFallback(deviceName, productId, deviceIdx, interfaceNumber, persistentEndpointAlias, model,
            supportsSerial, deviceInfoRawResponse, serialRawResponse, hasModel ? "receiverIdentityMissing" : "deviceInfoMissingOrInvalid");
    }

    public static HidppDeviceIdentity CreateFallback(string deviceName, ushort productId, byte deviceIdx,
        int interfaceNumber, string receiverStableId, string persistentEndpointAlias, byte[]? deviceInfoRawResponse,
        byte[]? serialRawResponse, string reason) {
        if (!string.IsNullOrWhiteSpace(receiverStableId)) {
            string pairingKey = $"receiver-slot|{receiverStableId}|{productId:X4}|{deviceIdx:X2}|{interfaceNumber}";
            return new(PersistentDeviceIdentityStore.GetOrCreate(pairingKey), "receiverPairingSlot", null, null, false,
                null, FormatBytes(deviceInfoRawResponse), FormatBytes(serialRawResponse), reason);
        }
        return CreatePersistentFallback(deviceName, productId, deviceIdx, interfaceNumber, persistentEndpointAlias, null,
            false, deviceInfoRawResponse, serialRawResponse, reason);
    }
    public DeviceIdentityDiagnostic ToDiagnostic() => new(Source, Hash(UnitId), Hash(ModelId), SerialNumberSupported,
        Hash(SerialNumber), Hash(DeviceInfoRawResponse), Hash(SerialRawResponse), FallbackReason);
    private static string? Hash(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : NativeDiagnosticsStore.HashForDiagnostics(value);
    internal static bool IsMeaningfulTextIdentifier(string? identifier) {
        if (string.IsNullOrWhiteSpace(identifier)) return false;
        string normalized = identifier.Trim().Replace("-", string.Empty, StringComparison.Ordinal);
        return normalized.Length > 0 && normalized.Any(character => character != '0') &&
               normalized.Any(character => character != 'F' && character != 'f');
    }
    private static HidppDeviceIdentity CreatePersistentFallback(string deviceName, ushort productId, byte deviceIdx,
        int interfaceNumber, string persistentEndpointAlias, string? modelId, bool serialNumberSupported,
        byte[]? deviceInfoRawResponse, byte[]? serialRawResponse, string reason) {
        string aliasKey = string.Join('|', "endpoint-mapping", persistentEndpointAlias, productId.ToString("X4"),
            deviceIdx.ToString("X2"), interfaceNumber.ToString(), deviceName,
            IsMeaningfulTextIdentifier(modelId) ? modelId : string.Empty);
        return new(PersistentDeviceIdentityStore.GetOrCreate(aliasKey), "persistentEndpointMapping", null, modelId,
            serialNumberSupported, null, FormatBytes(deviceInfoRawResponse), FormatBytes(serialRawResponse), reason);
    }
    private static string? FormatBytes(byte[]? bytes) => bytes == null ? null : Convert.ToHexString(bytes);
}
