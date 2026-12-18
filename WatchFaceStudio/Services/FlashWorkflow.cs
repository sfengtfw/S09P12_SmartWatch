using WatchFaceStudio.Ble;

namespace WatchFaceStudio.Services;

public enum FlashPhase { Idle, Preflight, Confirm, Streaming, Settle, PostCheck, Done, Failed, Aborted }

public sealed record FlashResult(FlashPhase Phase, string Message, uint Sent, uint Total);

public sealed record PreflightCheck(bool Ok, string Error, string EstDurationHint);

/// 刷写流程状态机。设备交互全部走注入的委托, 因此中止/掉线/拒绝/重连不稳
/// 这些分支能在没有手表的情况下被穷举测试。
public sealed class FlashWorkflow
{
    /// 真正的流发送; 由调用方注入 (通常是 WatchBleClient.SendStreamAsync 的闭包)。
    public required Func<IProgress<(uint Done, uint Total)>?, CancellationToken, Task<(uint Total, uint Completed)>> StreamCore { get; init; }
    /// 断开→等待→重连稳定性观察; 返回是否稳定。
    public required Func<CancellationToken, Task<bool>> ReconnectStable { get; init; }
    public required Action<string> Log { get; init; }
    /// PostCheck 里期望在设备版本串中出现的新版本标记(固件用, 如 "V206"); UI 包无读回, 留空。
    /// ★ 契约: token 非空时, 注入的 ReconnectStable 必须核对设备版本串里含该标记,
    ///   不匹配必须返回 false —— 否则"版本没核实"会被这里当成 Done 报出去。
    public string ExpectVersionToken { get; init; } = "";
    /// 本流程刷的是 UI 包还是固件。Done 文案按它分支:
    /// ★ 不能再拿 `ExpectVersionToken == ""` 推断"这是 UI 包" —— 固件包名里取不到版本标记时
    ///   token 同样为空, 那样会把固件的"未核实"说成 UI 包话术(评审裁决)。
    public bool IsUiPack { get; init; }

    public const int DefaultTimeoutMinutes = 90;

    /// 从固件包名里取版本标记(如 ..._V206_...)，供核实比对；取不到返回空串,
    /// 调用方必须据此把"无法核实"显示出来, 不许静默当成"已核实"。
    public static string ExpectTokenFromName(string fileName)
    {
        var m = System.Text.RegularExpressions.Regex.Match(fileName, @"_(V\d{3,4})_");
        return m.Success ? m.Groups[1].Value : "";
    }

    /// 按实测 4-9 KB/s 给出耗时区间(单值会被当成承诺)。
    /// 口径只有这一处: Preflight 的提示、维护面板两个确认框、CLI 的固件路径都复用它,
    /// 改分母/单位时必须同时看文档(AGENTS.md / FIRMWARE_REPAIR.md 写的是同一组数字)。
    public static string Estimate(long size)
    {
        // Size 是字节, /1024 得 KiB, 再除 4~9 得到的是**秒**, 必须 /60 才是分钟
        // (漏掉这一步, 11,781,119 字节（约 11.2 MiB）的真包会显示成 1282 ~ 2884 "分钟")。
        double secFast = size / 1024.0 / 9.0;    // 9 KB/s 最快端
        double secSlow = size / 1024.0 / 4.0;    // 4 KB/s 最慢端
        if (secSlow < 60)
            return secSlow < 1 ? "不足 1 秒" : $"{secFast:F0} ~ {secSlow:F0} 秒";   // 不足 1 分钟显示秒, 不出现 "0 ~ 0 分钟"
        return $"{secFast / 60.0:F0} ~ {secSlow / 60.0:F0} 分钟";
    }

    /// 连接**之前**的闸门。UI 包读不到设备信息时一律不放行 —— 无法核对机型就不能刷。
    public static PreflightCheck Preflight(PackageFormat.UiPackCheck pkg, BleDeviceInfo? dev, bool isUiPack)
    {
        if (!pkg.Ok) return new PreflightCheck(false, "包校验失败: " + pkg.Error, "");
        if (!isUiPack) return new PreflightCheck(true, "", "");
        if (dev == null) return new PreflightCheck(false, "读不到设备信息, 无法核对机型", "");
        if (!PackageFormat.UiModelMatchesDevice(pkg.Model, dev.FirmwareFlag))
            return new PreflightCheck(false,
                $"包内机型 {pkg.Model} 与设备标识 {dev.FirmwareFlag} 不符", "");
        return new PreflightCheck(true, "",
            $"{Estimate(pkg.Size)}（按实测 4-9 KB/s 估算，约 {pkg.Size / 1018:N0} 帧）");
    }

    public async Task<FlashResult> RunAsync(IProgress<(uint Done, uint Total)>? progress,
        CancellationToken ct)
    {
        // 用 tap 记录最后一次上报: 中止/失败时才能说出真实停在哪, 而不是恒定的 0/0。
        // 不用 Progress<T> —— 它会把回调 Post 到捕获的 UI 上下文, catch 里可能读到旧值。
        uint sent = 0, total = 0;
        var tap = new TapProgress(progress, (d, t) => { sent = d; total = t; });
        try
        {
            ct.ThrowIfCancellationRequested();
            Log("开始推送…");
            var r = await StreamCore(tap, ct);      // tap 恒非 null: 没有外部进度也照样记录位置
            (total, sent) = r;
            Log($"流收满: {sent:N0}/{total:N0}");
        }
        // ★ 顺序不能换: 必须排在 catch (Exception) 之前, 否则用户中止会被当成刷写失败。
        catch (OperationCanceledException)
        {
            // 跨连接续传是假的: 真机实测重连后手表从 0 开始, 所以这里只能建议整体重来。
            // 一次进度都没收到时不冒充"半写": 可能一个字节都没写进去, 说半写是过度断言。
            var where = sent > 0
                ? $"已停在 {sent:N0}/{total:N0} 字节处；设备可能处于半写状态，" +
                  "请立刻重跑一次完整刷写（协议不支持跨连接续传，重连后手表从 0 开始）"
                : "尚未收到任何进度上报，无法确定手表写入了多少；" +
                  "请重跑一次完整刷写（协议不支持跨连接续传，重连后手表从 0 开始）";
            return new FlashResult(FlashPhase.Aborted, where, sent, total);
        }
        catch (Exception ex)
        {
            var at = sent > 0 ? $"（停在 {sent:N0}/{total:N0} 字节处）" : "（尚未收到任何进度上报）";
            return new FlashResult(FlashPhase.Failed, "刷写失败：" + ex.Message + at, sent, total);
        }

        // 提示语同样按包类型分支: 固件缺版本标记是"无法核实", 不是"UI 包读不回来"。
        if (IsUiPack) Log("Settle: UI 包版本读不回来，只做重连稳定性观察…");
        else if (ExpectVersionToken != "") Log("Settle: 等待手表落盘/重启后重连核实…");
        else Log("Settle: 固件版本未核对（包名里取不到版本标记），只做重连稳定性观察…");

        bool stable;
        try { stable = await ReconnectStable(ct); }
        // 流已 100% 收满: 这里被取消只说明"核实"没做完, 不能把已完成的刷写判成 Failed。
        catch (OperationCanceledException)
        {
            return new FlashResult(FlashPhase.Aborted,
                $"流已收满（{sent:N0}/{total:N0}），仅核实被取消；请重连确认后再决定是否重跑", sent, total);
        }
        catch (Exception ex) { return new FlashResult(FlashPhase.Failed, "核实阶段异常: " + ex.Message, sent, total); }

        if (!stable)
            return new FlashResult(FlashPhase.Failed,
                "已收满但设备重连后不稳定 —— 刷写结果**未验证**，" +
                "可能需要用固件修复通道（MAC+1 升级模式）救援", sent, total);

        if (ExpectVersionToken != "")
            return new FlashResult(FlashPhase.Done,
                $"设备稳定在线，版本串已含 {ExpectVersionToken}", sent, total);
        if (IsUiPack)
            return new FlashResult(FlashPhase.Done,
                "设备稳定在线。注意：UI 包没有可读回的版本，判据只到『收满 + 重连稳定』——比官方多一步重连稳定观察。",
                sent, total);
        // 固件取不到版本标记: 状态机只能报 Done(流已收满、设备也稳定), 但必须自曝"没核实",
        // 不许套用 UI 包那套"版本读不回来"的话术。
        return new FlashResult(FlashPhase.Done,
            "设备稳定在线。注意：固件版本未核对（包名里取不到版本标记），判据只到『收满 + 重连稳定』" +
            "——不能确认设备真的在跑新固件。",
            sent, total);
    }

    /// 把进度同时转给调用方并记录最后一次上报值。Report 同步执行(不像 Progress<T> 会 Post
    /// 到同步上下文), 所以 RunAsync 的 catch 块读到的就是流停下那一刻的真实位置。
    sealed class TapProgress(IProgress<(uint Done, uint Total)>? inner, Action<uint, uint> record)
        : IProgress<(uint Done, uint Total)>
    {
        public void Report((uint Done, uint Total) value)
        {
            record(value.Done, value.Total);
            inner?.Report(value);
        }
    }
}
