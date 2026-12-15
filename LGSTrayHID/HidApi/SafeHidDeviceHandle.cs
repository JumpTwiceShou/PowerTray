using Microsoft.Win32.SafeHandles;
using static LGSTrayHID.HidApi.HidApi;
namespace LGSTrayHID.HidApi;
internal sealed class SafeHidDeviceHandle : SafeHandleZeroOrMinusOneIsInvalid {
    private int _closing;
    internal bool IsClosing => Volatile.Read(ref _closing) != 0;
    internal void RequestClose() { if (Interlocked.Exchange(ref _closing, 1) == 0) Dispose(); }

    private SafeHidDeviceHandle() : base(ownsHandle: true) { }
    internal SafeHidDeviceHandle(nint handle) : base(ownsHandle: true) { SetHandle(handle); }

    protected override bool ReleaseHandle() {
        HidClose(handle);
        return true;
    }
}
