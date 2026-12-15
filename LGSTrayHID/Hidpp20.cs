namespace LGSTrayHID;
public readonly struct Hidpp20 {
    private readonly byte[] _data;
    public Hidpp20(byte[] data) => this._data = data;
    public static explicit operator byte[](Hidpp20 msg) => msg._data;
    public static implicit operator Hidpp20(byte[] data) => new(data);
    public byte this[int index] => _data[index];
    public int Length => _data?.Length ?? 0;
    public byte GetDeviceIdx() => _data[1];
    public byte GetFeatureIndex() => _data[2];
    public byte GetFunctionId() => (byte)((_data[3] & 0xF0) >> 4);
    public byte GetSoftwareId() => (byte)(_data[3] & 0x0F);
    public Span<byte> GetParams() => _data.AsSpan(4);
    public byte GetParam(int paramIdx) => _data[4 + paramIdx];
}
