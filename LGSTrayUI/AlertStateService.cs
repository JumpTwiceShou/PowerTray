namespace LGSTrayUI;
public sealed class AlertStateService {
    private readonly HashSet<string> _blinkingDevices = [];
    public event Action? Changed;
    public bool HasAnyBlinking { get { lock (_blinkingDevices) return _blinkingDevices.Count != 0; } }
    public bool IsBlinking(string deviceId) { lock (_blinkingDevices) return _blinkingDevices.Contains(deviceId); }

    public void SetBlinking(string deviceId, bool blinking) {
        bool changed;
        lock (_blinkingDevices) changed = blinking ? _blinkingDevices.Add(deviceId) : _blinkingDevices.Remove(deviceId);
        if (changed) Changed?.Invoke();
    }
    public void Remove(string deviceId) => SetBlinking(deviceId, false);
    public void Migrate(string oldDeviceId, string newDeviceId) {
        if (string.Equals(oldDeviceId, newDeviceId, StringComparison.Ordinal)) return;
        lock (_blinkingDevices) {
            if (!_blinkingDevices.Remove(oldDeviceId)) return;
            _blinkingDevices.Add(newDeviceId);
        }
        Changed?.Invoke();
    }

    public void ClearAll() {
        lock (_blinkingDevices) {
            if (_blinkingDevices.Count == 0) return;
            _blinkingDevices.Clear();
        }
        Changed?.Invoke();
    }
}
