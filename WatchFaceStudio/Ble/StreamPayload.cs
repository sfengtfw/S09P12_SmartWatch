using System.Buffers.Binary;

namespace WatchFaceStudio.Ble;

/// 厂商 NUS 文件流协议的两个半边，纯函数，便于跨语言比对。
/// 帧内层 payload = [slot][total u32 BE][offset u32 BE][data]；
/// 其中 total 恒为**整个文件字节数**（不是剩余量），offset 是本块偏移。
public static class StreamPayload
{
    public const int HeaderLen = 9;

    public static byte[] Build(byte slot, uint total, uint offset, ReadOnlySpan<byte> chunk)
    {
        var p = new byte[HeaderLen + chunk.Length];
        p[0] = slot;
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(1), total);
        BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(5), offset);
        chunk.CopyTo(p.AsSpan(HeaderLen));
        return p;
    }

    /// 手表应答 payload = [status<<4|errcode][total u32 BE][completed u32 BE]。
    /// 短包返回 false：调用方按"暂态"处理，不要当成解析成功。
    public static bool TryParseAck(ReadOnlySpan<byte> payload, out byte status, out byte errcode,
        out uint total, out uint completed)
    {
        status = errcode = 0; total = completed = 0;
        if (payload.Length < HeaderLen) return false;
        status = (byte)(payload[0] >> 4);
        errcode = (byte)(payload[0] & 0x0F);
        total = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(1));
        completed = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(5));
        return true;
    }
}
