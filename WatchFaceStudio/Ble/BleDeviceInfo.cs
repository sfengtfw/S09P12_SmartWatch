using System.Text;

namespace WatchFaceStudio.Ble;

/// DEVICE_INFO(0x02/0x3E) 应答的结构化解析。
/// 串序取自真机样本, 与 APK 里 BleDeviceInfo.decode 的字段顺序**不同**;
/// 应答中不含 ioBufferSize —— 1018 是实测常量。
/// 截断/空应答不抛异常, 缺失字段留空串（面板不能因残缺应答而崩）。
public sealed record BleDeviceInfo(string BleAddress, string BleName, string Platform,
    string Prototype, string FirmwareFlag, string FirmwareVersion, string BlobHex)
{
    public const int IoBufferSize = 1018;

    public static BleDeviceInfo Parse(ReadOnlySpan<byte> payload)
    {
        int pos = 0;
        var addr = ReadCstr(payload, ref pos);
        _ = ReadCstr(payload, ref pos);                     // 实测为空串, 占位
        var blob = pos + 10 <= payload.Length ? payload.Slice(pos, 10) : payload[pos..];
        var blobHex = Convert.ToHexString(blob);
        pos += blob.Length;
        return new BleDeviceInfo(addr.ToUpperInvariant(), ReadCstr(payload, ref pos),
            ReadCstr(payload, ref pos), ReadCstr(payload, ref pos),
            ReadCstr(payload, ref pos), ReadCstr(payload, ref pos), blobHex);

        static string ReadCstr(ReadOnlySpan<byte> p, ref int at)
        {
            if (at >= p.Length) return "";
            int end = at;
            while (end < p.Length && p[end] != 0) end++;
            var s = Encoding.UTF8.GetString(p.Slice(at, end - at));
            at = end < p.Length ? end + 1 : p.Length;
            return s;
        }
    }

    public string ToDisplayString() =>
        string.Join('|', BleAddress, "", BlobHex, BleName, Platform, Prototype, FirmwareFlag, FirmwareVersion);
}
