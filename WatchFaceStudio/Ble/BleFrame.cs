using System.Buffers.Binary;

namespace WatchFaceStudio.Ble;

public sealed class BleFrame
{
    public byte Flags;
    public byte Cmd;
    public byte Key;
    public byte KeyFlag;
    public byte[] Payload = Array.Empty<byte>();

    public const byte Magic = 0xAB;
    public const byte FlagAck = 0x10;
    public const byte FlagNack = 0x20;

    public static readonly ushort[] CrcTable = BuildCrcTable();

    private static ushort[] BuildCrcTable()
    {
        var table = new ushort[256];
        for (int i = 0; i < 256; i++)
        {
            int crc = i;
            for (int j = 0; j < 8; j++) crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xA001 : crc >> 1;
            table[i] = (ushort)crc;
        }
        return table;
    }

    /// <summary>CRC-16/ARC（反射多项式 0xA001，初值 0），查表法，与 APP 一致。</summary>
    public static ushort Crc16Arc(ReadOnlySpan<byte> data)
    {
        ushort crc = 0;
        foreach (var b in data)
            crc = (ushort)((crc >> 8) ^ CrcTable[(crc ^ b) & 0xFF]);
        return crc;
    }

    public static byte[] Build(byte cmd, byte key, byte keyFlag, ReadOnlySpan<byte> payload)
    {
        int len = payload.Length + 3;
        var frame = new byte[6 + len];
        frame[0] = Magic;
        frame[1] = 0x01; // bit0 恒 1，请求帧
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)len);
        frame[6] = cmd;
        frame[7] = key;
        frame[8] = keyFlag;
        payload.CopyTo(frame.AsSpan(9));
        ushort crc = Crc16Arc(frame.AsSpan(6, len));
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(4), crc);
        return frame;
    }

    /// <summary>从接收缓存中尝试取出一个完整帧；校验失败抛异常，数据不足返回 false。</summary>
    public static bool TryParse(List<byte> buffer, out BleFrame? frame)
    {
        frame = null;
        while (buffer.Count >= 6)
        {
            if (buffer[0] != Magic) { buffer.RemoveAt(0); continue; }
            int len = (buffer[2] << 8) | buffer[3];
            if (len < 3 || len > 4096) { buffer.RemoveAt(0); continue; }
            int total = 6 + len;
            if (buffer.Count < total) return false;
            var raw = buffer.GetRange(0, total).ToArray();
            ushort crc = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(4));
            ushort calc = Crc16Arc(raw.AsSpan(6, len));
            buffer.RemoveRange(0, total);
            if (crc != calc) continue;
            frame = new BleFrame
            {
                Flags = raw[1],
                Cmd = raw[6],
                Key = raw[7],
                KeyFlag = raw[8],
                Payload = raw[9..]
            };
            return true;
        }
        return false;
    }

    public ushort KeyId => (ushort)((Cmd << 8) | Key);
    public override string ToString() => $"{KeyId:X4}/{KeyFlag:X2} flags={Flags:X2} len={Payload.Length} {Convert.ToHexString(Payload)}";
}
