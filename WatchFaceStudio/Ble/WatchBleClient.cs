using System.Diagnostics;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.Advertisement;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Security.Cryptography;
using Windows.Storage.Streams;
using WatchFaceStudio.Weather;

namespace WatchFaceStudio.Ble;

public sealed class WatchBleClient : IDisposable
{
    public static readonly Guid NusService = Guid.Parse("6e400001-b5a3-f393-e0a9-e50e24dcca9e");
    public static readonly Guid WriteChar = Guid.Parse("6e400002-b5a3-f393-e0a9-e50e24dcca9e");
    public static readonly Guid NotifyChar = Guid.Parse("6e400003-b5a3-f393-e0a9-e50e24dcca9e");

    public const byte KeySessionCmd = 0x03, KeySessionKey = 0x02;
    public const byte KeyWatchFaceCmd = 0x07, KeyWatchFaceKey = 0x01;
    public const byte KeyTimeCmd = 0x02, KeyTimeKey = 0x01;
    public const byte KeyTimeZoneCmd = 0x02, KeyTimeZoneKey = 0x02;
    public const byte KeyHourSystemCmd = 0x02, KeyHourSystemKey = 0x0E;
    public const byte KeyWeatherRealtimeCmd = 0x04, KeyWeatherRealtimeKey = 0x04;
    public const byte KeyWeatherForecastCmd = 0x04, KeyWeatherForecastKey = 0x05;
    public const byte KeyDeviceInfoCmd = 0x02, KeyDeviceInfoKey = 0x3E;
    public const byte KeyOtaFileCmd = 0x07, KeyOtaFileKey = 0x0D;
    public const byte KeyUiFileCmd = 0x07, KeyUiFileKey = 0x05;
    public const byte KeyIdentityCmd = 0x03, KeyIdentityKey = 0x01;

    public const int StreamChunk = 1018;

    public event Action<string>? Log;

    /// <summary>
    /// 连接状态变化通知: <see cref="ConnectAsync"/> 成功、<see cref="Disconnect"/> 与意外掉线时触发
    /// (仅状态真的变化时)。主窗口用它同步自己的 _connected —— 否则维护面板解绑只调 Disconnect(),
    /// 主窗口会长期显示"已连接"。
    /// </summary>
    public event Action<bool>? ConnectedChanged;

    private BluetoothLEDevice? _device;
    private GattSession? _session;
    private GattCharacteristic? _write;
    private GattCharacteristic? _notify;
    private readonly object _sync = new();
    private readonly List<byte> _rx = new();
    private readonly List<Pending> _pending = new();
    private bool _disposed;
    // ★ 帧级互斥: 一帧要拆成很多片写同一条特征, 分片之间 await 会让出线程。
    // 没有这把门时, 推送/同步/绑定三路并发会把各自的分片交织写入手表, 手表只能拿到错位字节流。
    // 上层各处按钮禁用只是"少给用户机会", 真正的正确性靠这把门。
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    // ★ 单流门: 文件流(表盘/固件/UI)必须独占客户端。应答只按 cmd/key 匹配,
    // 两路流同时跑会把对方的应答当成自己的, 表现为互相顶掉进度甚至半写。
    private int _streaming;

    public bool VerboseFrames { get; set; }
    public bool Connected { get; private set; }

    /// <summary>
    /// 是否已有文件流在跑(表盘/固件/UI 包)。主窗口与维护面板的入口据此给出明确提示,
    /// 而不是等 SendStreamAsync 抛出来才让用户看到一句"操作失败"。
    /// </summary>
    public bool IsStreaming => Volatile.Read(ref _streaming) != 0;

    /// <summary>单流门的拒绝文案: 自检断言用, 也保证各处提示口径一致。</summary>
    public const string StreamBusyMessage = "已有文件流在进行中，请等它结束或先中止";

    /// <summary>
    /// 仅供离线自检: 抢占/释放单流门。无设备时真流会在第一帧就因"尚未连接"失败,
    /// 只有直接占门才能离线验证"第二条流被拒"这条分支。
    /// </summary>
    internal bool TryBeginStreamForTest() => Interlocked.CompareExchange(ref _streaming, 1, 0) == 0;
    internal void EndStreamForTest() => Volatile.Write(ref _streaming, 0);

    public string? DeviceName { get; private set; }
    /// <summary>
    /// 当前(最后一次成功)连接的设备 MAC; <see cref="Disconnect"/> 清空。
    /// 维护面板刷新时的 _dev.BleAddress 只是快照(面板非模态, 主窗口可能已换连另一块表),
    /// 解绑必须认这里。
    /// </summary>
    public string? CurrentMac { get; private set; }
    public int Mtu => _session?.MaxPduSize ?? 23;

    private sealed class Pending
    {
        public byte Cmd, Key;
        public TaskCompletionSource<BleFrame> Tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static ulong ParseMac(string mac)
    {
        var hex = new string(mac.Where(Uri.IsHexDigit).ToArray());
        if (hex.Length != 12) throw new FormatException("MAC 地址应为 12 位十六进制，例如 C0:08:B5:D8:7C:4C");
        return ulong.Parse(hex, System.Globalization.NumberStyles.HexNumber);
    }

    public static async Task<List<(ulong Address, string Name)>> ScanAsync(TimeSpan duration, CancellationToken ct = default)
    {
        var found = new Dictionary<ulong, string>();
        var watcher = new BluetoothLEAdvertisementWatcher { ScanningMode = BluetoothLEScanningMode.Active };
        watcher.Received += (_, e) =>
        {
            var name = e.Advertisement.LocalName;
            if (string.IsNullOrWhiteSpace(name)) return;
            lock (found) found[e.BluetoothAddress] = name;
        };
        watcher.Start();
        try { await Task.Delay(duration, ct); }
        finally { watcher.Stop(); }
        lock (found) return found.Select(kv => (kv.Key, kv.Value)).OrderBy(x => x.Value).ToList();
    }

    public async Task ConnectAsync(string mac, CancellationToken ct = default)
    {
        Disconnect();
        ulong addr = ParseMac(mac);
        WriteLog($"正在连接 {mac} ...");
        var device = await BluetoothLEDevice.FromBluetoothAddressAsync(addr);
        if (device == null) throw new InvalidOperationException("找不到该蓝牙地址的设备");
        _device = device;
        device.ConnectionStatusChanged += OnConnectionStatusChanged;

        Exception? last = null;
        GattDeviceService? svc = null;
        for (int attempt = 0; attempt < 4 && svc == null; attempt++)
        {
            try
            {
                var svcRes = await device.GetGattServicesForUuidAsync(NusService, BluetoothCacheMode.Uncached);
                if (svcRes.Status == GattCommunicationStatus.Success && svcRes.Services.Count > 0)
                    svc = svcRes.Services[0];
                else
                    last = new InvalidOperationException($"未找到 NUS 服务: {svcRes.Status}");
            }
            catch (Exception ex) { last = ex; }
            if (svc == null) await Task.Delay(500 + attempt * 500, ct);
        }
        if (svc == null) throw new InvalidOperationException("连接失败：" + (last?.Message ?? "服务不可达"));

        var wr = await svc.GetCharacteristicsForUuidAsync(WriteChar, BluetoothCacheMode.Uncached);
        if (wr.Status != GattCommunicationStatus.Success || wr.Characteristics.Count == 0)
            throw new InvalidOperationException("未找到写入特征 6e400002");
        var nr = await svc.GetCharacteristicsForUuidAsync(NotifyChar, BluetoothCacheMode.Uncached);
        if (nr.Status != GattCommunicationStatus.Success || nr.Characteristics.Count == 0)
            throw new InvalidOperationException("未找到通知特征 6e400003");
        _write = wr.Characteristics[0];
        _notify = nr.Characteristics[0];

        try
        {
            _session = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId);
        }
        catch (Exception ex) { WriteLog("GattSession 不可用（将按 MTU 23 分片）: " + ex.Message); }

        // 读一次设备名，促使 Windows 完成 ATT MTU 协商
        try
        {
            var generic = await device.GetGattServicesForUuidAsync(GattServiceUuids.GenericAccess, BluetoothCacheMode.Uncached);
            if (generic.Status == GattCommunicationStatus.Success && generic.Services.Count > 0)
            {
                var nameChar = await generic.Services[0].GetCharacteristicsForUuidAsync(GattCharacteristicUuids.GapDeviceName,
                    BluetoothCacheMode.Uncached);
                if (nameChar.Status == GattCommunicationStatus.Success && nameChar.Characteristics.Count > 0)
                {
                    var val = await nameChar.Characteristics[0].ReadValueAsync(BluetoothCacheMode.Uncached);
                    if (val.Status == GattCommunicationStatus.Success && val.Value.Length > 0)
                    {
                        using var dr = DataReader.FromBuffer(val.Value);
                        DeviceName = dr.ReadString(val.Value.Length);
                    }
                }
            }
        }
        catch (Exception ex) { WriteLog("读取设备名失败（不影响使用）: " + ex.Message); }

        // WinRT 的 MaxPduSize 只读；读设备名后 Windows 会自动协商较大 MTU。
        await Task.Delay(400, ct);

        _notify.ValueChanged += OnNotify;
        var ccc = await _notify.WriteClientCharacteristicConfigurationDescriptorAsync(
            GattClientCharacteristicConfigurationDescriptorValue.Notify);
        if (ccc != GattCommunicationStatus.Success)
            throw new InvalidOperationException("订阅通知失败: " + ccc);
        WriteLog($"通知已订阅，MTU={Mtu}，等待手表就绪...");
        await Task.Delay(600, ct);

        bool ok = false;
        for (int i = 1; i <= 3 && !ok; i++)
        {
            try
            {
                var rep = await SendAndWaitAsync(KeySessionCmd, KeySessionKey, 0x20,
                    new byte[] { 0xFF, 0xFF, 0xFF, 0xFF }, TimeSpan.FromSeconds(6), ct);
                ok = rep.Payload.Length >= 1 && rep.Payload[0] == 0;
                WriteLog($"SESSION 握手第 {i} 次: {(ok ? "成功" : "应答非 0")}");
            }
            catch (Exception ex)
            {
                WriteLog($"SESSION 握手第 {i} 次失败: {ex.Message}");
                await Task.Delay(800, ct);
            }
        }
        if (!ok) throw new InvalidOperationException("SESSION 握手失败：手表没有接受会话（请确认手表处于可连接状态、手机蓝牙已关闭）");

        CurrentMac = mac;
        SetConnected(true);
        WriteLog($"已连接，MTU {Mtu}，设备名 {DeviceName ?? "(未知)"}");
    }

    private void OnConnectionStatusChanged(BluetoothLEDevice sender, object args)
    {
        if (sender.ConnectionStatus == BluetoothConnectionStatus.Disconnected)
        {
            SetConnected(false);
            WriteLog("手表连接已断开");
            lock (_sync)
            {
                foreach (var p in _pending) p.Tcs.TrySetException(new IOException("连接已断开"));
                _pending.Clear();
            }
        }
    }

    private void OnNotify(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        var bytes = new byte[args.CharacteristicValue.Length];
        using (var reader = DataReader.FromBuffer(args.CharacteristicValue))
            reader.ReadBytes(bytes);
        if (VerboseFrames) WriteLog($"<raw {bytes.Length}B> {Convert.ToHexString(bytes)}");
        lock (_sync)
        {
            _rx.AddRange(bytes);
            while (BleFrame.TryParse(_rx, out var frame) && frame != null)
            {
                if (VerboseFrames || frame.Payload.Length > 0) WriteLog("<- " + frame);
                Pending? match = null;
                foreach (var p in _pending)
                {
                    if (p.Cmd == frame.Cmd && p.Key == frame.Key) { match = p; break; }
                }
                if (match != null)
                {
                    _pending.Remove(match);
                    match.Tcs.TrySetResult(frame);
                }
            }
        }
    }

    public async Task<BleFrame> SendAndWaitAsync(byte cmd, byte key, byte keyFlag, byte[] payload,
        TimeSpan timeout, CancellationToken ct = default)
    {
        if (_write == null) throw new InvalidOperationException("尚未连接");
        var pending = new Pending { Cmd = cmd, Key = key };
        lock (_sync) _pending.Add(pending);
        try
        {
            var frame = BleFrame.Build(cmd, key, keyFlag, payload);
            if (VerboseFrames) WriteLog("-> " + Convert.ToHexString(frame));
            await WriteFrameAsync(frame, ct);
            return await pending.Tcs.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            lock (_sync) _pending.Remove(pending);
        }
    }

    public async Task SendAsync(byte cmd, byte key, byte keyFlag, byte[] payload, CancellationToken ct = default)
        => await WriteFrameAsync(BleFrame.Build(cmd, key, keyFlag, payload), ct);

    private async Task WriteFrameAsync(byte[] frame, CancellationToken ct)
    {
        var write = _write ?? throw new InvalidOperationException("尚未连接");
        int pdu = Mtu;
        int chunk = Math.Max(20, pdu - 3);
        // 整帧分片循环在门内: 一帧的所有分片必须连续写完, 中间不许插进别的帧。
        await _writeGate.WaitAsync(ct);
        try
        {
            for (int off = 0; off < frame.Length; off += chunk)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(chunk, frame.Length - off);
                var slice = new byte[n];
                Array.Copy(frame, off, slice, 0, n);
                var buffer = CryptographicBuffer.CreateFromByteArray(slice);
                GattWriteResult result;
                try
                {
                    result = await write.WriteValueWithResultAsync(buffer, GattWriteOption.WriteWithResponse);
                }
                catch (Exception)
                {
                    result = await write.WriteValueWithResultAsync(buffer, GattWriteOption.WriteWithoutResponse);
                }
                if (result.Status != GattCommunicationStatus.Success)
                    throw new IOException($"写入失败: {result.Status} 0x{result.ProtocolError:X}");
                if (n < frame.Length) await Task.Delay(8, ct);
            }
        }
        finally { _writeGate.Release(); }
    }

    /// <summary>表盘流。签名保持不变, 内部转通用流发送。</summary>
    public Task<(uint Total, uint Completed)> SendWatchFaceAsync(byte[] file, byte slot,
        IProgress<(uint Done, uint Total)>? progress, CancellationToken ct = default)
        => SendStreamAsync(KeyWatchFaceCmd, KeyWatchFaceKey, file, slot, "表盘", progress, ct);

    /// <summary>
    /// 把整个文件按 NUS 文件流协议发给手表。表盘/固件/UI 包共用这一条。
    /// ★ 单流门: 同一客户端同时只允许一条文件流(抢不到直接抛 <see cref="InvalidOperationException"/>)。
    /// </summary>
    public async Task<(uint Total, uint Completed)> SendStreamAsync(byte cmd, byte key, byte[] file,
        byte slot, string label, IProgress<(uint Done, uint Total)>? progress, CancellationToken ct)
    {
        // 必须在第一个 await 之前同步抢占: 否则两路流都能进来, 直到各自发出第一帧才冲突。
        if (Interlocked.CompareExchange(ref _streaming, 1, 0) != 0)
            throw new InvalidOperationException(StreamBusyMessage);
        try
        {
            uint total = (uint)file.Length;
            uint offset = 0;
            int transientErrors = 0;
            int busyAtEnd = 0;
            // ★ 只有收到 status==0 且 completed>=total 才算传输完成。
            // 忙帧(errcode 3/5 或 status==1)同样可能把 completed 报到 total —— 那是"设备在忙",
            // 不是"已确认写好"。Python send_ble.send_stream 也是这个口径(clean 才代表成功)。
            bool confirmed = false;
            var sw = Stopwatch.StartNew();
            uint lastReported = 0;
            while (offset < total || !confirmed)
            {
                ct.ThrowIfCancellationRequested();
                if (offset >= total)
                {
                    // 兜底: 正常路径下 status==0 收满就会置 confirmed。真走到这里说明应答里的 total
                    // 比已发偏移还小 —— 那不是完成确认, 宁可报错也不许在日志里写"传输完成"。
                    throw new IOException($"{label}应答里的总长 {total} 小于已发偏移 {offset}，未收到完成确认");
                }
                int n = (int)Math.Min(StreamChunk, total - offset);
                // offset 恒 ≤ total = (uint)file.Length ≤ int.MaxValue, 转 int 安全
                var payload = StreamPayload.Build(slot, total, offset, file.AsSpan((int)offset, n));

                BleFrame rep;
                try
                {
                    rep = await SendAndWaitAsync(cmd, key, 0x00, payload, TimeSpan.FromSeconds(25), ct);
                }
                catch (TimeoutException)
                {
                    transientErrors++;
                    WriteLog($"等待手表应答超时（第 {transientErrors} 次），从 {offset} 重发");
                    if (transientErrors > 60) throw new TimeoutException($"{label}传输长时间无应答，已中止");
                    await Task.Delay(700, ct);
                    continue;
                }
                if (!StreamPayload.TryParseAck(rep.Payload, out byte status, out byte errcode,
                        out uint repTotal, out uint completed))
                {
                    transientErrors++;
                    if (transientErrors > 60) throw new IOException($"{label}应答格式异常");
                    await Task.Delay(500, ct);
                    continue;
                }
                if (repTotal > 0) total = repTotal;
                if (status != 0)
                {
                    transientErrors++;
                    if (errcode != 3 && errcode != 5 && status != 1)
                        throw new IOException($"手表拒绝{label}: status={status} errcode={errcode}");
                    // 末块已到 total 却没有 status==0 确认: 这时不许当成功退出,
                    // 1 秒后重发同一末块(offset 不变), 累计最多 20 次。
                    if (completed >= total)
                    {
                        busyAtEnd++;
                        WriteLog($"末块已到 {completed}/{total} 但手表未确认（status={status} errcode={errcode}），" +
                                 $"1 秒后重发末块（第 {busyAtEnd} 次）");
                        if (busyAtEnd > 20)
                            throw new IOException($"设备持续报忙，未收到完成确认（最后 status={status} errcode={errcode}）");
                        if (transientErrors > 80)
                            throw new IOException($"{label}传输连续出错（status={status}, errcode={errcode}）");
                        await Task.Delay(1000, ct);
                        continue;
                    }
                    WriteLog($"手表暂态错误 status={status} errcode={errcode}，等待后从 {completed} 继续（可能在擦写/等待在表上确认）");
                    if (transientErrors > 80) throw new IOException($"{label}传输连续出错（status={status}, errcode={errcode}）");
                    await Task.Delay(1000, ct);
                    offset = Math.Min(completed, total);
                    continue;
                }
                transientErrors = 0;
                offset = Math.Min(completed, total);
                if (offset >= total) confirmed = true;
                if (offset != lastReported)
                {
                    lastReported = offset;
                    progress?.Report((offset, total));
                }
            }
            sw.Stop();
            WriteLog($"{label}传输完成（已收到 status=0 确认）: {total} 字节, 用时 {sw.Elapsed.TotalSeconds:F1}s, " +
                     $"平均 {(total / 1024.0 / Math.Max(0.1, sw.Elapsed.TotalSeconds)):F1} KB/s");
            return (total, offset);
        }
        finally
        {
            // 无论正常结束、抛异常还是被取消, 都必须放门, 否则之后所有流都会被永久拒绝。
            Volatile.Write(ref _streaming, 0);
        }
    }

    /// <summary>
    /// 官方"绑定"在 UI 层就是这一帧: IDENTITY(0x0301)/keyFlag=UPDATE(0x00) + 单字节 0x10,
    /// 200ms 后由定时器刷新界面(这一步没有协议内容, Windows 侧无需模仿)。
    /// 返回应答原文**仅供记录**: 该固件对任意 key 都回空 ACK, 空 ACK ≠ 命令受支持,
    /// 因此绝**不**据此判"绑定成功"(判断依据只有"手表上显示已绑定"这类可复现旁证)。
    /// 官方 SDK 另有 IDENTITY/CREATE + 随机 int32 的身份协商(需在手表上点确认), 本工具**有意不实现**:
    /// 一旦手表存下手机身份, 现有 FF FF FF FF 匿名会话是否还能用没有任何证据, 失败代价是整条链路失联。
    /// </summary>
    public async Task<BleFrame> BindAsync(CancellationToken ct = default)
    {
        var rep = await SendAndWaitAsync(KeyIdentityCmd, KeyIdentityKey, 0x00, new byte[] { 0x10 },
            TimeSpan.FromSeconds(5), ct);
        WriteLog($"绑定帧(IDENTITY/UPDATE)应答: {rep}");
        return rep;
    }

    public async Task SyncTimeAsync(DateTime now, CancellationToken ct = default)
    {
        int offsetMin = (int)TimeZoneInfo.Local.GetUtcOffset(now).TotalMinutes;
        byte tz = (byte)(sbyte)Math.Clamp(offsetMin / 15, -128, 127);
        await SendAndWaitAsync(KeyTimeZoneCmd, KeyTimeZoneKey, 0x00, new[] { tz }, TimeSpan.FromSeconds(4), ct);
        WriteLog($"时区已同步: UTC{offsetMin / 60.0:+0.#;-0.#}（{tz} × 15 分钟）");
        var t = new byte[6];
        WeatherService.WriteTime(t, now);
        await SendAndWaitAsync(KeyTimeCmd, KeyTimeKey, 0x00, t, TimeSpan.FromSeconds(4), ct);
        WriteLog($"时间已同步: {now:yyyy-MM-dd HH:mm:ss}");
        try { await SendAndWaitAsync(KeyHourSystemCmd, KeyHourSystemKey, 0x00, new byte[] { 0 }, TimeSpan.FromSeconds(2), ct); }
        catch { /* 非必需 */ }
    }

    public async Task SyncWeatherAsync(WeatherNow weather, CancellationToken ct = default)
    {
        var realtime = WeatherService.BuildRealtimePayload(weather);
        try
        {
            await SendAndWaitAsync(KeyWeatherRealtimeCmd, KeyWeatherRealtimeKey, 0x00, realtime,
                TimeSpan.FromSeconds(4), ct);
            WriteLog($"实时天气已同步: {weather.TempC}°C {weather.Description} 湿度{weather.Humidity}% 风{weather.WindKmh}km/h");
        }
        catch (TimeoutException)
        {
            WriteLog("实时天气已发送（手表未回 ACK，按已发送处理）");
        }
        try
        {
            var forecast = WeatherService.BuildForecastPayload(weather);
            await SendAndWaitAsync(KeyWeatherForecastCmd, KeyWeatherForecastKey, 0x00, forecast,
                TimeSpan.FromSeconds(4), ct);
            WriteLog("预报天气已同步（3 天）");
        }
        catch (Exception ex)
        {
            WriteLog("预报天气未同步（可能该固件不支持）: " + ex.Message);
        }
    }

    /// <summary>读 DEVICE_INFO 原始应答字节（结构化解析用这个）。</summary>
    public async Task<byte[]> ReadDeviceInfoRawAsync(CancellationToken ct = default)
    {
        var rep = await SendAndWaitAsync(KeyDeviceInfoCmd, KeyDeviceInfoKey, 0x10, Array.Empty<byte>(),
            TimeSpan.FromSeconds(5), ct);
        return rep.Payload;
    }

    /// <summary>可读串形式（保持既有日志与调用点不破）。</summary>
    public async Task<string> ReadDeviceInfoAsync(CancellationToken ct = default)
    {
        var payload = await ReadDeviceInfoRawAsync(ct);
        var text = System.Text.Encoding.UTF8.GetString(payload).Replace('\0', '|');
        WriteLog("设备信息: " + text);
        return text;
    }

    public async Task<BleDeviceInfo> ReadDeviceInfoParsedAsync(CancellationToken ct = default)
    {
        var payload = await ReadDeviceInfoRawAsync(ct);
        var dev = BleDeviceInfo.Parse(payload);
        WriteLog($"设备: {dev.BleName} (平台 {dev.Platform}, {dev.Prototype}, 标识 {dev.FirmwareFlag})");
        WriteLog($"设备当前版本: {dev.FirmwareVersion}");
        return dev;
    }

    public void Disconnect()
    {
        CurrentMac = null;
        SetConnected(false);
        try
        {
            if (_notify != null)
            {
                _notify.ValueChanged -= OnNotify;
                try { _notify.WriteClientCharacteristicConfigurationDescriptorAsync(
                    GattClientCharacteristicConfigurationDescriptorValue.None).AsTask().Wait(1000); } catch { }
            }
        }
        catch { }
        try { if (_session != null) _session.MaintainConnection = false; } catch { }
        try { _session?.Dispose(); } catch { }
        try { _device?.Dispose(); } catch { }
        _session = null; _device = null; _write = null; _notify = null;
        lock (_sync) { _rx.Clear(); _pending.Clear(); }
    }

    /// <summary>
    /// 只在实际变化时改状态并通知。ConnectAsync 开头会先 Disconnect(), 重复的 false 事件
    /// 会让主窗口把"连接中..."刷回"未连接"; OnConnectionStatusChanged 也可能重复上报断开。
    /// </summary>
    private void SetConnected(bool value)
    {
        if (Connected == value) return;
        Connected = value;
        try { ConnectedChanged?.Invoke(value); }
        catch (Exception ex) { WriteLog("连接状态通知回调异常: " + ex.Message); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }

    private void WriteLog(string msg) => Log?.Invoke(msg);
}
