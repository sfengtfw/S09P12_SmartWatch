using Windows.Devices.Enumeration;

namespace WatchFaceStudio.Services;

/// 官方 unbind() 只做手机侧清理(removeClass removeBond + 清 identity 缓存 + 断连), **不给手表发任何帧**。
/// Windows 上唯一对应的动作是"系统配对列表里取消配对"; 找不到就如实说无需解绑, 不许假成功。
/// 本类只碰 Windows 的配对状态, 不碰 BLE 协议(取消配对会断开连接, 但不会给手表写任何数据)。
public static class WindowsPairing
{
    /// 已关联蓝牙端点的 AQS 口径(两个 ProtocolId = 经典蓝牙 / BLE)。
    /// 为什么不用 DeviceClass: `Windows.Devices.Enumeration.DeviceClass` **没有 Bluetooth 成员**
    /// (只有 AudioCapture/AudioRender/PortableStorageDevice/VideoCapture/ImageScanner/All);
    /// 而 DeviceClass.All 实测枚举出 1291 个设备接口(声卡/HID/磁盘全在), 又慢又得自己筛配对。
    /// 这两个 GUID 实测覆盖到同一台表的经典与 BLE 两条关联端点。
    const string AqsBluetoothEndpoints =
        "System.Devices.Aep.ProtocolId:=\"{e0cbf06c-cd8b-4647-bb8a-263b43f0f974}\" OR " +
        "System.Devices.Aep.ProtocolId:=\"{bb7bb05e-5972-42b5-94fc-76eaa7084d49}\"";

    /// 只留十六进制字符并统一大写: MAC 与设备 id 里都混着 ':' '-' '&' '#' 等分隔符。
    static string HexOnly(string s) => new string(s.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();

    /// 同一块表在 Windows 里会以多种 id 形态出现:
    ///   BLE_C0-08-B5-D8-7C-4C（配对项）、\?\BTHENUM#...C008B5D87C4C...（经典蓝牙服务）。
    /// 本机实测所有 id(含 BluetoothLE# 形态)里的地址都是**正序** 12 位十六进制, 没有反序样本。
    /// 匹配口径固定为"整段正序 12 位十六进制出现"; **不做**前缀/部分位数匹配 ——
    /// 少一位就可能落到别台设备身上, 然后解掉别人的配对。
    /// 也**不**认字节反序: 若别台设备的正序地址恰好等于我们的反序形态(例: 4C:7C:D8:B5:08:C0
    /// 就是 C0:08:B5:D8:7C:4C 的字节反序), 反序分支会误命中并解掉别人的配对。
    public static bool IdMatchesMac(string deviceId, string mac)
    {
        if (string.IsNullOrEmpty(deviceId) || string.IsNullOrEmpty(mac)) return false;
        var a = HexOnly(deviceId);
        var b = HexOnly(mac);
        // b.Length != 12 说明调用方给的不是完整 MAC(或给错了), 直接不匹配而不是拿短串去搜。
        if (b.Length != 12 || a.Length < 12) return false;
        return a.Contains(b, StringComparison.Ordinal);
    }

    /// 解绑结果汇总。一台表在系统里通常同时挂着 Bluetooth#(经典) 与 BluetoothLE#(BLE)
    /// 两条关联端点, 可能一条解掉、另一条失败 —— 只回一个 Status 会把"部分成功"抹平,
    /// 所以各项计数一并带回, 由面板决定文案与是否断连/清设备信息。
    /// Status 取值: NotFound(一条都没命中) / AlreadyUnpaired(命中但都已未配对) /
    /// Unpaired(至少解掉一条, 可能同时有 Failed) / Failed(全失败)。
    public sealed record UnpairResult(string Status, string? Id, int Unpaired, int AlreadyUnpaired, int Failed)
    {
        public int Total => Unpaired + AlreadyUnpaired + Failed;
        /// 计数摘要: 部分成功必须能从返回值里一眼看出来(面板文案据此区分三种结局)。
        public string Counts => $"共 {Total} 项：已解绑 {Unpaired}、本就未配对 {AlreadyUnpaired}、失败 {Failed}";
    }

    /// 只看 Windows 的配对状态, 不发帧给手表。
    /// 枚举/Pairing 本身失败(蓝牙关着、驱动异常)不在这里吞: 那是"查不到", 与本场景的"没有可解绑项"是两件事。
    public static async Task<UnpairResult> TryUnpairAsync(string mac)
    {
        var devs = await DeviceInformation.FindAllAsync(AqsBluetoothEndpoints, null,
            DeviceInformationKind.AssociationEndpoint);
        var hits = new List<DeviceInformation>();
        foreach (var d in devs)
            if (IdMatchesMac(d.Id, mac)) hits.Add(d);
        // 一台表在系统里通常同时挂着 Bluetooth#(经典) 与 BluetoothLE#(BLE) 两条关联,
        // 只解掉命中的第一条等于没解干净 —— 所以命中的全部处理, 再汇总一个结论。
        var statuses = new List<string>();
        var ids = new List<string>();
        foreach (var d in hits)
        {
            ids.Add(d.Id);
            if (!d.Pairing.IsPaired) { statuses.Add("AlreadyUnpaired"); continue; }
            statuses.Add((await d.Pairing.UnpairAsync()).Status.ToString());
        }
        return Summarize(statuses, ids);
    }

    /// 纯函数: 把各命中项的原始结果汇总成结论 + 计数(internal 供离线自检断言)。
    /// 汇总口径: 只要解掉过一条就算 Unpaired(部分成功看 Failed 计数), 一条没解掉且全失败才是 Failed ——
    /// 既不许被"另一条成功"盖掉失败, 也不许被"另一条失败"否掉成功。
    internal static UnpairResult Summarize(IReadOnlyList<string> statuses, IReadOnlyList<string> ids)
    {
        if (statuses.Count == 0) return new UnpairResult("NotFound", null, 0, 0, 0);
        int unpaired = statuses.Count(s => s == "Unpaired");
        int already = statuses.Count(s => s == "AlreadyUnpaired");
        // AccessDenied / Failed 等其它枚举值一律计入失败项(文案会提示去系统设置手动删)。
        int failed = statuses.Count - unpaired - already;
        string status = unpaired > 0 ? "Unpaired" : failed > 0 ? "Failed" : "AlreadyUnpaired";
        return new UnpairResult(status, ids.Count > 0 ? string.Join(" + ", ids) : null, unpaired, already, failed);
    }
}
