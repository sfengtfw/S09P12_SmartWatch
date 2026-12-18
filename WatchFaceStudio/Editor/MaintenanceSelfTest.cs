using System.Text.Json;
using WatchFaceStudio.Ble;
using WatchFaceStudio.Services;

namespace WatchFaceStudio.Editor;

/// 设备维护相关的离线自检：黄金帧向量 + 纯函数用例。
/// 没有测试框架，沿用项目惯例：返回行列表，失败行以 "FAIL" 开头。
public static class MaintenanceSelfTest
{
    /// 异步: 刷写状态机的用例必须真的 await 它的分支(中止/掉线/重连不稳都是异步路径),
    /// 用 .Result 之类同步等待会掩盖 OperationCanceledException 与 cancelled Task 的区别。
    public static async Task<List<string>> Run(string vectorsPath)
    {
        var lines = new List<string>();
        if (!File.Exists(vectorsPath))
        {
            lines.Add($"FAIL 缺少向量文件 {vectorsPath}（先跑 python export_frame_vectors.py）");
            return lines;
        }
        using var doc = JsonDocument.Parse(File.ReadAllText(vectorsPath));
        var root = doc.RootElement;
        var chunk = root.GetProperty("chunk").GetInt32();
        if (chunk != StreamPayload.HeaderLen + 1009)
            lines.Add($"FAIL 向量里的 chunk={chunk}，应为 1018");

        foreach (var v in root.GetProperty("frames").EnumerateArray())
            CheckFrame(lines, v);
        foreach (var v in root.GetProperty("streams").EnumerateArray())
        {
            CheckStream(lines, v);
            var name = v.GetProperty("name").GetString()!;
            var body = Hex(v.GetProperty("payload_hex").GetString()!);
            var outer = BleFrame.Build(0x07, 0x01, 0x00, body);
            var wantOuter = Hex(v.GetProperty("frame_hex").GetString()!);
            lines.Add(outer.SequenceEqual(wantOuter) ? $"OK 流块外层帧 {name}"
                : $"FAIL 流块外层帧 {name}: 期望 {Convert.ToHexString(wantOuter)} 实得 {Convert.ToHexString(outer)}");
        }
        foreach (var v in root.GetProperty("acks").EnumerateArray())
            CheckAck(lines, v);
        foreach (var v in root.GetProperty("short_acks").EnumerateArray())
            CheckShortAck(lines, v);

        // 正例: 先证明未篡改的帧确实能解析。少了这条, TryParse 退化成"永远 false"
        // 时下面的反例仍会打印 OK —— 那就成了假绿。
        var good = BleFrame.Build(0x03, 0x02, 0x20, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        var goodBuf = new List<byte>(good);
        var goodParsed = BleFrame.TryParse(goodBuf, out var goodFrame);
        var goodLen = goodFrame?.Payload.Length ?? -1;
        lines.Add(goodParsed && goodLen == 4
            ? "OK 正例 合法帧解析成功(payload 4 字节)"
            : $"FAIL 正例 合法帧解析失败: 期望 TryParse=true/payload=4 字节，实得 TryParse={goodParsed}/payload={goodLen} 字节 —— 反例断言无从生效");

        // 反例: 篡改一个字节后 TryParse 必须丢帧(返回 false 或给出不同 payload)。
        // 没有这条, "CRC 其实没校验"这种错误会一直绿着。
        var tampered = (byte[])good.Clone();
        tampered[^1] ^= 0x01;
        var buf = new List<byte>(tampered);
        var parsed = BleFrame.TryParse(buf, out var f);
        lines.Add(!parsed || f == null || f.Payload.Length != 4
            ? "OK 反例 篡改帧被 CRC 拒收"
            : "FAIL 反例 篡改帧竟然解析成功 —— CRC 未生效");

        // 2026-11-02 真机 C0:08:B5:D8:7C:4C 的 DEVICE_INFO 应答, 82 字节原文
        var raw = Hex("43303A30383A42353A44383A37433A3443000002000200000100000000" +
                      "533039004A4C00414D30350041433035575F433033355F5330395F563200" +
                      "41433035575F433033355F5330395F56325F5632303200");
        lines.Add(raw.Length == 82 ? "OK 夹具 样本 82 字节"
                                   : $"FAIL 夹具 样本长度 {raw.Length}, 应为 82");
        var dev = BleDeviceInfo.Parse(raw);
        void Expect(string what, string got, string want) =>
            lines.Add(got == want ? $"OK 设备信息 {what}" : $"FAIL 设备信息 {what}: 期望 {want} 实得 {got}");
        Expect("地址", dev.BleAddress, "C0:08:B5:D8:7C:4C");
        Expect("名字", dev.BleName, "S09");
        Expect("平台", dev.Platform, "JL");
        Expect("原型", dev.Prototype, "AM05");
        Expect("标识", dev.FirmwareFlag, "AC05W_C035_S09_V2");
        Expect("版本", dev.FirmwareVersion, "AC05W_C035_S09_V2_V202");
        Expect("blob", dev.BlobHex, "02000200000100000000");   // 10 字节原样转 hex
        // 反例 1: 只留地址+空串+blob 共 29 字节 → 字符串字段全空, 不许抛
        var cut = BleDeviceInfo.Parse(raw[..29]);
        lines.Add(cut.BleName == "" && cut.FirmwareVersion == "" && cut.BlobHex.Length == 20
            ? "OK 反例 截断应答降级为空字段" : "FAIL 反例 截断应答解析出了字段: " + cut.BleName);
        // 反例 2: 空 payload（只回空 ACK 的情形）→ 全空且不许抛
        var empty = BleDeviceInfo.Parse(ReadOnlySpan<byte>.Empty);
        lines.Add(empty.BleAddress == "" && empty.FirmwareFlag == ""
            ? "OK 反例 空应答不抛异常" : "FAIL 反例 空应答解析出 " + empty.BleAddress);

        // 真 UI 包前 64 字节原文(用 open(...,'rb').read(64).hex().upper() 分段取, 别手抄)
        var uiHead = Hex("5549005330395F563200000000000000000000302E302E323230323630" +
                         "3133305F313633343035FFFFFFFFFFFFFFFFFFFFFFFFFFFFFFFF00FFC3" +
                         "B3005AA20000");
        lines.Add(uiHead.Length == 64 ? "OK 夹具 UI 头 64 字节"
                                      : $"FAIL 夹具 UI 头长度 {uiHead.Length}, 应为 64");
        var ui = PackageFormat.CheckUiPack(uiHead, 11781119);
        void Ui(string what, string got, string want) =>
            lines.Add(got == want ? $"OK UI 包 {what}" : $"FAIL UI 包 {what}: 期望 {want} 实得 {got}");
        Ui("机型", ui.Model, "S09_V2");
        // 版本只切出 0.0.2: 真正起作用的是"定宽第二组 (\d{8}_\d{6}) + $ 锚定",
        // 不是 \d+? 的惰性；没有第二组/无锚定才会切成 0.0.220260130。
        Ui("版本", ui.Version, "0.0.2");
        Ui("打包时间", ui.BuildStamp, "20260130_163405");
        lines.Add(ui.Ok ? "OK UI 包 真包通过" : "FAIL UI 包 真包被拒: " + ui.Error);

        // 反例 1: 表盘 bin 头不是 "UI"
        var face = new byte[] { 0x36, 0x00, 0x01, 0x02 };
        var bad = PackageFormat.CheckUiPack(face, face.Length);
        lines.Add(!bad.Ok ? "OK 反例 表盘 bin 被 UI 校验拒收"
                          : "FAIL 反例 表盘 bin 竟然通过 UI 校验");
        // 短头护栏: 只有 "UI" 两字节(连机型串与版本区都没读到) → 不许抛异常, 机型为空
        var shortHead = new byte[] { (byte)'U', (byte)'I' };
        var sh = PackageFormat.CheckUiPack(shortHead, shortHead.Length);
        lines.Add(sh.Ok && sh.Model == ""
            ? "OK 短头 2 字节 \"UI\" 不抛异常且机型为空"
            : $"FAIL 短头 2 字节 \"UI\": Ok={sh.Ok} Model=\"{sh.Model}\"");
        // 反例 2: 魔数对但版本区是垃圾 → 不许假装有版本号
        var junk = new byte[64];
        junk[0] = (byte)'U'; junk[1] = (byte)'I'; Array.Fill(junk, (byte)'x', 2, 8);
        var j = PackageFormat.CheckUiPack(junk, 64);
        lines.Add(j.Ok && j.Version == ""
            ? "OK 反例 垃圾头降级为空版本而不是编出一个版本"
            : $"FAIL 反例 垃圾头解析出版本 \"{j.Version}\"");
        // 反例 3: 版本区有数字/点但凑不出 _HHMMSS(只读到 32 字节头的典型形态)
        // → 不许退化成"只取前导数字与点"兜底, 否则会得到 0.0.220260130 这种假版本
        var verJunk = new byte[64];
        verJunk[0] = (byte)'U'; verJunk[1] = (byte)'I'; verJunk[2] = 0; verJunk[3] = 0;
        Array.Fill(verJunk, (byte)0xFF, 0x13, 64 - 0x13);
        var verText = Hex("302E302E323230323630313330");   // "0.0.220260130", 无 _HHMMSS
        Array.Copy(verText, 0, verJunk, 0x13, verText.Length);
        var vj = PackageFormat.CheckUiPack(verJunk, 64);
        lines.Add(vj.Ok && vj.Version == "" && vj.BuildStamp == ""
            ? "OK 反例 版本区缺 _HHMMSS 时版本留空而不是编出假版本"
            : $"FAIL 反例 版本区缺 _HHMMSS 却给出版本 \"{vj.Version}\"/时间 \"{vj.BuildStamp}\"(Ok={vj.Ok})");
        // 机型串与设备标识的匹配关系
        lines.Add(PackageFormat.UiModelMatchesDevice("S09_V2", "AC05W_C035_S09_V2")
            ? "OK 机型匹配 S09_V2 ⊂ AC05W_C035_S09_V2" : "FAIL 机型匹配把该收的拒了");
        lines.Add(!PackageFormat.UiModelMatchesDevice("S10_V3", "AC05W_C035_S09_V2")
            ? "OK 反例 别的机型被拦住" : "FAIL 反例 别的机型竟然放行");
        // 边界匹配: "..._XS09_V2" 只是后缀巧合, 不是同一机型 —— 无边界 EndsWith 会误放行
        lines.Add(!PackageFormat.UiModelMatchesDevice("S09_V2", "AC05W_C035_XS09_V2")
            ? "OK 反例 仅后缀相同的 XS09_V2 被拦住" : "FAIL 反例 XS09_V2 被当成 S09_V2 放行");

        // .ufw: 真固件(firmware/…V206…ufw)的头 16 字节 + 末 64 字节原样取样。
        // 只测 CheckUfw 时别指望 UI 包用例会覆盖它 —— 两个包格式是两套魔数。
        var ufwHead = Hex("5A5A22753F9F51F8FBC1A767CEBF5B97");
        var ufwTail = Hex("203413D65997FA2E6F41768928F01EB81CE715DAA815520A5A099457570B2E98CF" +
                          "8813926536734200000000000000004A4C5546570000000000000000000000");
        var ufw = PackageFormat.CheckUfw(ufwHead, ufwTail, 2990368);
        lines.Add(ufw.Ok ? "OK .ufw 真固件头尾通过" : "FAIL .ufw 真固件被拒: " + ufw.Error);
        var notUfw = PackageFormat.CheckUfw(Hex("554900FF"), ufwTail, 4);
        lines.Add(!notUfw.Ok ? "OK 反例 UI 包头被 .ufw 校验拒收" : "FAIL 反例 UI 包头竟然通过 .ufw 校验");
        var cutUfw = PackageFormat.CheckUfw(ufwHead, new byte[64], 2990368);
        lines.Add(!cutUfw.Ok ? "OK 反例 尾部缺 JLUFW 被拒(包被截断)"
                             : "FAIL 反例 尾部缺 JLUFW 竟然通过");
        var emptyUfw = PackageFormat.CheckUfw(Array.Empty<byte>(), ufwTail, 0);
        lines.Add(!emptyUfw.Ok ? "OK 反例 空头不抛异常且被拒" : "FAIL 反例 空头竟然通过 .ufw 校验");

        // 厂商接口的真实响应夹具(vectors/ 由 capture_api_fixtures.py 抓取, 不许手改):
        // 固件 data 是对象, UI 包 data 是数组(官方只取第 0 项), 空数组必须解析成 null。
        foreach (var (file, kind, wantName, wantVersion, wantSize) in new[]
        {
            ("vectors/api_firmware.json", "obj", "1772612385380_AC05W_C035_S09_V2_V206_ota_release_2603021600.ufw", "2.0.6", 2990368),
            ("vectors/api_ui.json", "arr", "1772612478717_S09_V2_ui_pack__v002_20260130_163405.bin", "0.0.2", 11781119),
            ("vectors/api_ui_empty.json", "arr", "", "", 0),
        })
        {
            var path = Path.Combine(Environment.CurrentDirectory, file);
            if (!File.Exists(path)) { lines.Add($"SKIP 夹具缺失 {file}（先跑 python capture_api_fixtures.py）"); continue; }
            var js = File.ReadAllText(path);
            var got = kind == "obj" ? ExtraPackageApi.ParseFirmware(js) : ExtraPackageApi.ParseUiPack(js);
            if (wantName == "")
                lines.Add(got == null ? $"OK 夹具 {file} 空 data 解析成 null(不是异常)"
                                      : $"FAIL 夹具 {file} 空 data 竟然解析出包 " + got.FileName);
            else
            {
                bool same = got != null && got.FileName == wantName && got.Version == wantVersion
                            && got.FileSize == wantSize;
                lines.Add(same ? $"OK 夹具 {file}" :
                    $"FAIL 夹具 {file}: 期望 {wantName}/{wantVersion}/{wantSize} 实得 {got?.FileName}/{got?.Version}/{got?.FileSize}");
            }
        }
        // 反例: code!=0 必须抛 ApiException, 不许静默返回 null("查询失败"≠"没有包")
        try
        {
            _ = ExtraPackageApi.ParseFirmware("{\"code\":500,\"mesg\":\"boom\",\"data\":null}");
            lines.Add("FAIL 反例 code=500 竟然没抛异常");
        }
        catch (ApiException) { lines.Add("OK 反例 code!=0 抛 ApiException"); }

        // 响应结构异常是"第三种结局": 缺 data 键 / 字段类型不对都属于"查询失败", 必须归 ApiException,
        // 不许以 KeyNotFoundException/InvalidOperationException 逃逸, 也不许悄悄当成"没有包"。
        void Bad(string what, string json, bool firmware)
        {
            try
            {
                _ = firmware ? ExtraPackageApi.ParseFirmware(json) : ExtraPackageApi.ParseUiPack(json);
                lines.Add($"FAIL 反例 {what} 竟然没抛异常");
            }
            catch (ApiException) { lines.Add($"OK 反例 {what} 抛 ApiException"); }
            catch (Exception ex)
            {
                lines.Add($"FAIL 反例 {what} 抛的是 {ex.GetType().Name} 而不是 ApiException: {ex.Message}");
            }
        }
        Bad("UI 响应缺 data 键", "{\"code\":0,\"mesg\":\"ok\"}", false);
        Bad("固件响应缺 data 键", "{\"code\":0}", true);
        Bad("code 非数字", "{\"code\":\"500\",\"mesg\":\"boom\",\"data\":null}", false);
        Bad("包对象缺 fileName", "{\"code\":0,\"data\":[{\"fileSize\":1,\"fileUrl\":\"u\",\"version\":\"1\"}]}", false);
        Bad("fileSize 非数字", "{\"code\":0,\"data\":{\"fileName\":\"f\",\"fileSize\":\"12\",\"fileUrl\":\"u\"}}", true);
        // 正例对照: data:null 才是"服务器说没有包" → 返回 null 不抛(与上面的缺键反例成对, 缺键≠没有包)
        lines.Add(ExtraPackageApi.ParseUiPack("{\"code\":0,\"data\":null}") == null
            ? "OK 正例 data:null 解析成 null(不抛异常)" : "FAIL 正例 data:null 竟然解析出包");
        lines.Add(ExtraPackageApi.ParseFirmware("{\"code\":0,\"data\":null}") == null
            ? "OK 正例 固件 data:null 解析成 null(不抛异常)" : "FAIL 正例 固件 data:null 竟然解析出包");

        // 失败分类: "查询失败"必须说人话
        lines.Add(ExtraPackageApi.DescribeError(new TaskCanceledException()).Contains("超时")
            ? "OK 错误分类 超时给人话" : "FAIL 错误分类 超时文案不对");
        lines.Add(ExtraPackageApi.DescribeError(new ApiException("接口返回 code=500, mesg=boom"))
            .Contains("code=500") ? "OK 错误分类 code!=0 保留原码" : "FAIL 错误分类 吞掉了 code");
        // DNS 分支靠 SocketException 内层识别: 不带内层只会落到下面的"连接失败"兜底, 等于没测到 DNS
        var dns = new HttpRequestException("getaddrinfo failed",
            new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.HostNotFound));
        var dnsText = ExtraPackageApi.DescribeError(dns);
        lines.Add(dnsText.Contains("解析/连接")
            ? "OK 错误分类 DNS 失败点出域名解析/连接失败"
            : $"FAIL 错误分类 DNS 文案没提到解析/连接: {dnsText}");

        // 取消 ≠ 超时: 调用方取消必须原样抛 OperationCanceledException, 不许被包装成"接口超时"
        ExtraPackageApi Stub(Func<CancellationToken, Task<HttpResponseMessage>> send) =>
            new(new HttpClient(new StubHandler(send)), "http://stub.local");
        using (var cts = new CancellationTokenSource())
        {
            cts.Cancel();
            try
            {
                _ = Stub(ct => Task.FromCanceled<HttpResponseMessage>(ct))
                    .GetUiPackAsync("S09", "AC05W_C035_S09_V2", "V", cts.Token).GetAwaiter().GetResult();
                lines.Add("FAIL 取消 竟然没抛异常");
            }
            catch (ApiException ex) { lines.Add("FAIL 取消 被包装成 ApiException: " + ex.Message); }
            catch (OperationCanceledException) { lines.Add("OK 取消 原样抛 OperationCanceledException(不冒充超时)"); }
        }
        // 真超时(未取消却抛 TaskCanceled, 即构造方 30 秒 Timeout 到点)才转 ApiException 且文案说超时
        try
        {
            _ = Stub(_ => Task.FromCanceled<HttpResponseMessage>(new CancellationToken(canceled: true)))
                .GetUiPackAsync("S09", "AC05W_C035_S09_V2", "V").GetAwaiter().GetResult();
            lines.Add("FAIL 超时 竟然没抛异常");
        }
        catch (ApiException ex)
        {
            lines.Add(ex.Message.Contains("超时") ? "OK 超时 转成 ApiException 且文案含超时"
                : "FAIL 超时 文案不含超时: " + ex.Message);
        }
        catch (Exception ex) { lines.Add($"FAIL 超时 抛的是 {ex.GetType().Name} 而不是 ApiException"); }
        // 下载失败同一契约: HTTP 状态转 ApiException(只 catch ApiException 的 GUI 守卫才不会漏)
        var dlDir = Path.Combine(Path.GetTempPath(), "wfs_selftest_" + Guid.NewGuid().ToString("N"));
        try
        {
            _ = Stub(_ => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)))
                .DownloadAsync(new PackageInfo("x.bin", 1, "http://stub.local/x.bin", "1"), dlDir, null)
                .GetAwaiter().GetResult();
            lines.Add("FAIL 下载失败 竟然没抛异常");
        }
        catch (ApiException ex)
        {
            lines.Add(ex.Message.Contains("HTTP 404") ? "OK 下载失败 转成 ApiException 且带状态码"
                : "FAIL 下载失败 文案缺状态码: " + ex.Message);
        }
        catch (Exception ex) { lines.Add($"FAIL 下载失败 抛的是 {ex.GetType().Name} 而不是 ApiException"); }
        finally { try { Directory.Delete(dlDir, true); } catch { } }

        // ★ 单流门: 无设备时真流在第一帧就因"尚未连接"失败, 只能直接占门来验证拒绝分支。
        // 这条文案就是 MainForm / MaintenanceForm 入口提示所依赖的那一条(改文案必须一起改)。
        using (var busyBle = new WatchBleClient())
        {
            lines.Add(!busyBle.IsStreaming ? "OK 单流门 初始未占用" : "FAIL 单流门 初始就显示已占用");
            if (!busyBle.TryBeginStreamForTest())
            {
                lines.Add("FAIL 单流门 空客户端第一次抢门就失败");
            }
            else
            {
                try
                {
                    lines.Add(busyBle.IsStreaming ? "OK 单流门 占用后 IsStreaming=true"
                                                  : "FAIL 单流门 占用后 IsStreaming 仍为 false");
                    try
                    {
                        await busyBle.SendStreamAsync(0x07, 0x05, new byte[1], 0, "自检", null,
                            CancellationToken.None);
                        lines.Add("FAIL 单流门 已有流在跑竟然没抛异常");
                    }
                    catch (InvalidOperationException ex)
                    {
                        lines.Add(ex.Message == WatchBleClient.StreamBusyMessage
                                  && ex.Message.Contains("请等它结束或先中止")
                            ? "OK 单流门 第二条流被拒且文案明确"
                            : $"FAIL 单流门 拒绝文案不对: \"{ex.Message}\"");
                    }
                    catch (Exception ex)
                    {
                        lines.Add($"FAIL 单流门 抛的是 {ex.GetType().Name} 而不是 InvalidOperationException");
                    }
                }
                finally { busyBle.EndStreamForTest(); }
                lines.Add(!busyBle.IsStreaming ? "OK 单流门 释放后 IsStreaming=false"
                                                : "FAIL 单流门 释放后仍显示已占用");
            }
        }

        // 状态机: 注入委托, 无设备也能穷举中止/掉线/校验失败/PostCheck 不稳
        static FlashWorkflow Wf(Func<IProgress<(uint, uint)>?, CancellationToken, Task<(uint, uint)>> stream,
                               Func<CancellationToken, Task<bool>> post, string token = "", bool isUi = false)
            => new() { StreamCore = stream, ReconnectStable = post, Log = _ => { }, ExpectVersionToken = token, IsUiPack = isUi };

        var ctOk = new CancellationTokenSource();
        var r1 = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)), c => Task.FromResult(true),
                          isUi: true)
            .RunAsync(null, ctOk.Token);
        lines.Add(r1.Phase == FlashPhase.Done ? "OK 状态机 收满且重连稳定 → Done"
                                              : "FAIL 状态机 正常路径没走到 Done: " + r1.Message);
        // UI 包 Done 必须自曝判据边界: 不许让用户以为版本被核实过。
        // 官方只判 completed == total, 我们多一步重连稳定观察, 文案就这么写。
        lines.Add(r1.Message.Contains("没有可读回的版本") && r1.Message.Contains("比官方多一步重连稳定观察")
            ? "OK 状态机 UI 包 Done 写明判据只到收满+重连稳定"
            : "FAIL 状态机 UI 包 Done 粉饰了判据: " + r1.Message);
        // 评审新增: Done 文案必须按 IsUiPack 分支, 不能拿"token 为空"推断这是 UI 包。
        lines.Add(r1.Message.Contains("UI 包")
            ? "OK 状态机 IsUiPack=true 的 Done 文案含「UI 包」"
            : "FAIL 状态机 IsUiPack=true 的 Done 文案没提 UI 包: " + r1.Message);
        // 固件 + 包名取不到版本标记: token 为空但 IsUiPack=false —— 必须自曝"固件版本未核对",
        // 且不得套用 UI 包那套"版本读不回来"的话术。
        var r1b = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)), c => Task.FromResult(true))
            .RunAsync(null, ctOk.Token);
        lines.Add(r1b.Phase == FlashPhase.Done && r1b.Message.Contains("固件版本未核对")
                 && !r1b.Message.Contains("UI 包")
            ? "OK 状态机 IsUiPack=false 且 token 空 → Done 写「固件版本未核对」且不提 UI 包"
            : $"FAIL 状态机 固件缺版本标记的 Done 文案不对: {r1b.Phase} / {r1b.Message}");

        var cts2 = new CancellationTokenSource();
        var r2 = await Wf(async (p, c) =>
        {
            c.ThrowIfCancellationRequested();
            // c.CancelAsync() 不存在(CancellationToken 上没有这个方法), 只能取消持有它的 CTS;
            // 之后 c 立刻处于已取消状态, 下次 ThrowIfCancellationRequested 抛 OCE。
            await cts2.CancelAsync();                    // 模拟用户点中止
            c.ThrowIfCancellationRequested();
            return ((uint)0, (uint)0);
        }, c => Task.FromResult(true)).RunAsync(null, cts2.Token);
        // 一次进度都没收到: 文案不许断言"设备可能处于半写状态"(可能一个字节都没写进去)。
        lines.Add(r2.Phase == FlashPhase.Aborted && !r2.Message.Contains("半写")
                 && r2.Message.Contains("尚未收到")
            ? "OK 状态机 中止且零进度上报 → Aborted, 不冒充半写"
            : "FAIL 状态机 零进度中止文案不对: " + r2.Phase + " / " + r2.Message);
        // 中止文案不许提"续传已成功"之类; 必须点明只能整体重来。
        lines.Add(r2.Message.Contains("重跑一次完整刷写") && r2.Message.Contains("不支持跨连接续传")
            ? "OK 状态机 中止文案只建议整体重跑(不冒充可续传)"
            : "FAIL 状态机 中止文案没说明只能整体重来: " + r2.Message);

        // ★ tap: 先上报真实进度再中止, 位置必须是最后上报值(400/1000), 不是恒定假位置 0/0。
        // 注入 tap 后 p 恒非 null, 这里用 p?.Report 同时也验证了这一点。
        var cts3 = new CancellationTokenSource();
        var r2b = await Wf(async (p, c) =>
        {
            p?.Report((400, 1000));                      // 先上报一次真实进度
            await cts3.CancelAsync();                    // 再模拟用户点中止
            c.ThrowIfCancellationRequested();
            return ((uint)0, (uint)0);
        }, c => Task.FromResult(true)).RunAsync(null, cts3.Token);
        lines.Add(r2b.Phase == FlashPhase.Aborted && r2b.Sent == 400 && r2b.Total == 1000
                 && !r2b.Message.Contains("0/0")
            ? "OK 状态机 中止保留最后一次进度(400/1000, 不是假位置 0/0)"
            : $"FAIL 状态机 中止丢了最后一次进度: {r2b.Phase} Sent={r2b.Sent} Total={r2b.Total} / {r2b.Message}");

        // "不重试"必须落到调用次数上; 只断言 Phase 近似同义反复。
        int r3Calls = 0;
        var r3 = await Wf((p, c) => { r3Calls++; throw new IOException("手表拒绝UI 包: status=2 errcode=1"); },
                          c => Task.FromResult(true)).RunAsync(null, ctOk.Token);
        lines.Add(r3.Phase == FlashPhase.Failed && r3Calls == 1
            ? "OK 状态机 手表拒绝 → Failed（StreamCore 只被调用 1 次, 没重试）"
            : $"FAIL 状态机 拒绝分支: Phase={r3.Phase}, StreamCore 被调用 {r3Calls} 次");

        var r4 = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)), c => Task.FromResult(false))
            .RunAsync(null, ctOk.Token);
        lines.Add(r4.Phase == FlashPhase.Failed && r4.Message.Contains("未验证")
            ? "OK 状态机 收满但重连不稳定 → Failed 且不粉饰"
            : "FAIL 状态机 PostCheck 分支: " + r4.Phase + " / " + r4.Message);

        // 流已 100% 收满后, 用户在落盘等待/观察窗口里点中止 → 只能算 Aborted(仅核实被取消)。
        var r5 = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)),
                          c => throw new OperationCanceledException(c)).RunAsync(null, ctOk.Token);
        lines.Add(r5.Phase == FlashPhase.Aborted && r5.Message.Contains("已收满")
            ? "OK 状态机 收满后核实被取消 → Aborted 且写明流已收满"
            : $"FAIL 状态机 收满后核实取消被当成失败: {r5.Phase} / {r5.Message}");

        // 固件: token 非空时 Done 必须点名版本标记; 委托核对不通过时不许报 Done。
        var r6 = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)),
                          c => Task.FromResult(true), token: "V206").RunAsync(null, ctOk.Token);
        lines.Add(r6.Phase == FlashPhase.Done && r6.Message.Contains("V206")
            ? "OK 状态机 固件收满+稳定+V206 核实 → Done 且点名 V206"
            : $"FAIL 状态机 固件 Done 分支: {r6.Phase} / {r6.Message}");
        var r7 = await Wf((p, c) => Task.FromResult<(uint, uint)>((1000, 1000)),
                          c => Task.FromResult(false), token: "V999").RunAsync(null, ctOk.Token);
        lines.Add(r7.Phase == FlashPhase.Failed
            ? "OK 状态机 版本委托核对不通过(V999) → 不许报 Done"
            : $"FAIL 状态机 版本没核实却报了 {r7.Phase}: {r7.Message}");

        // Preflight: 机型不符必须拦在连接之前
        var fakeDev = new WatchFaceStudio.Ble.BleDeviceInfo("C0:08:B5:D8:7C:4C", "S09", "JL", "AM05",
            "AC05W_C035_S09_V2", "AC05W_C035_S09_V2_V202", "");
        var wrongModel = new WatchFaceStudio.Services.PackageFormat.UiPackCheck(
            true, "S10_V3", "0.0.2", "20260130_163405", "", 1);
        var rightModel = wrongModel with { Model = "S09_V2" };
        lines.Add(!FlashWorkflow.Preflight(wrongModel, fakeDev, true).Ok
            ? "OK 预检 机型不符被拦住" : "FAIL 预检 别的机型的包放行了");
        lines.Add(FlashWorkflow.Preflight(rightModel, fakeDev, true).Ok
            ? "OK 预检 机型匹配放行" : "FAIL 预检 该放的没放: " + FlashWorkflow.Preflight(rightModel, fakeDev, true).Error);
        lines.Add(!FlashWorkflow.Preflight(rightModel, null, true).Ok
            ? "OK 预检 读不到设备信息时不放行" : "FAIL 预检 没有设备信息也放行");

        // 估时单位: Size 是字节 ⇒ /1024/(4~9) 得到的是**秒**, 必须再 /60 才是分钟。
        // 真实 UI 包 11,781,119 字节 / 4~9 KB/s ≈ 21~48 分钟; 单位错会得到 1282~2884 "分钟"。
        var estReal = FlashWorkflow.Preflight(rightModel with { Size = 11781119 }, fakeDev, true);
        var estNums = System.Text.RegularExpressions.Regex.Matches(estReal.EstDurationHint, @"\d+");
        int estLo = estNums.Count > 0 ? int.Parse(estNums[0].Value) : -1;
        int estHi = estNums.Count > 1 ? int.Parse(estNums[1].Value) : -1;
        lines.Add(estReal.Ok && estReal.EstDurationHint.Contains("分钟")
                 && estLo >= 20 && estHi <= 50 && estLo < estHi
            ? $"OK 预检 真包估时落在 20~50 分钟区间({estLo} ~ {estHi} 分钟)"
            : $"FAIL 预检 真包估时不在 20~50 分钟: \"{estReal.EstDurationHint}\"（解析 {estLo}/{estHi}）");
        // 不足 1 分钟必须显示秒, 不出现 "0 ~ 0 分钟"。
        var estTiny = FlashWorkflow.Preflight(rightModel with { Size = 1024 }, fakeDev, true);
        lines.Add(estTiny.Ok && estTiny.EstDurationHint.Contains("秒")
                 && !estTiny.EstDurationHint.Contains("分钟")
            ? "OK 预检 不足 1 分钟显示秒而不是 0 ~ 0 分钟"
            : $"FAIL 预检 极短时长单位不对: \"{estTiny.EstDurationHint}\"");
        // 估时公式只有一处(FlashWorkflow.Estimate), UI/固件确认框与 CLI 都复用它:
        // 真包按 1024 基数 / 4~9 KB/s 必须落在 21~48 分钟, 与 AGENTS.md / FIRMWARE_REPAIR.md 同口径。
        var estOnly = FlashWorkflow.Estimate(11781119);
        var estOnlyNums = System.Text.RegularExpressions.Regex.Matches(estOnly, @"\d+");
        int estLo2 = estOnlyNums.Count > 0 ? int.Parse(estOnlyNums[0].Value) : -1;
        int estHi2 = estOnlyNums.Count > 1 ? int.Parse(estOnlyNums[1].Value) : -1;
        lines.Add(estOnly.Contains("分钟") && estLo2 >= 21 && estHi2 <= 48 && estLo2 < estHi2
            ? $"OK 估时公式 Estimate(11781119) 落在 21~48 分钟({estLo2} ~ {estHi2} 分钟)"
            : $"FAIL 估时公式 Estimate(11781119) 不在 21~48 分钟: \"{estOnly}\"（解析 {estLo2}/{estHi2}）");
        // 版本标记: 固件取得到, UI 包取不到(取不到必须返回空, 让上层显示"无法核实")
        lines.Add(FlashWorkflow.ExpectTokenFromName(
            "1772612385380_AC05W_C035_S09_V2_V206_ota_release_2603021600.ufw") == "V206"
            ? "OK 版本标记 从固件包名取到 V206" : "FAIL 版本标记 取错了");
        lines.Add(FlashWorkflow.ExpectTokenFromName(
            "1772612478717_S09_V2_ui_pack__v002_20260130_163405.bin") == ""
            ? "OK 反例 UI 包名取不到标记(将显示为无法核实, 而不是已核实)"
            : "FAIL 反例 UI 包名被误取出标记");

        // 维护面板的二分不变式: "查询失败" / "无匹配包" / "有包" 三种结局的文案必须互斥。
        // 没有这三条, Describe 把错误吞掉(退化成"无匹配包")时没有任何离线用例会变红。
        var dFail = MaintenanceForm.Describe(null, "接口超时（30 秒）");
        lines.Add(dFail.Contains("查询失败") && dFail.Contains("接口超时")
            ? "OK 维护面板 有错误文案 → 查询失败且带原因"
            : $"FAIL 维护面板 有错误文案却没显示查询失败: \"{dFail}\"");
        var dNone = MaintenanceForm.Describe(null, "");
        lines.Add(dNone == "无匹配包" && !dNone.Contains("查询失败")
            ? "OK 维护面板 无错误且无包 → 无匹配包(不冒充查询失败)"
            : $"FAIL 维护面板 无错误且无包时文案不对: \"{dNone}\"");
        var dOk = MaintenanceForm.Describe(new PackageInfo("a.bin", 123, "http://x", "1.2.3"), "");
        lines.Add(dOk.Contains("1.2.3") && dOk.Contains("123") && !dOk.Contains("无匹配包")
            ? "OK 维护面板 有包 → 显示版本与大小"
            : $"FAIL 维护面板 有包时文案不对: \"{dOk}\"");

        // 绑定/解绑: 只测纯函数。解绑会改系统配对状态, 自检里绝不许真调 TryUnpairAsync。
        // 匹配口径 = "整段正序 12 位十六进制出现"(本机实测所有 id 都是正序, 没有反序样本)。
        lines.Add(WindowsPairing.IdMatchesMac("BLE_C0-08-B5-D8-7C-4C", "C0:08:B5:D8:7C:4C")
            ? "OK 配对匹配 BLE_ 形式 id" : "FAIL 配对匹配 BLE_ 形式 id 没匹配上");
        lines.Add(WindowsPairing.IdMatchesMac(
            @"\\?\BTHENUM#0000&00C008B5D87C4C#1#{...}", "C0:08:B5:D8:7C:4C")
            ? "OK 配对匹配 经典蓝牙 id" : "FAIL 配对匹配 经典蓝牙 id 没匹配上");
        lines.Add(!WindowsPairing.IdMatchesMac("BLE_C0-08-B5-D8-7C-4D", "C0:08:B5:D8:7C:4C")
            ? "OK 反例 别台设备的 id 不匹配" : "FAIL 反例 别人的 id 也被匹配上了");
        // 反序分支已删除(评审实测反例): 别台设备 4C:7C:D8:B5:08:C0 的正序地址恰好等于
        // C0:08:B5:D8:7C:4C 的字节反序, 旧反序分支会命中它 → TryUnpairAsync 会解掉别人的配对。
        lines.Add(!WindowsPairing.IdMatchesMac("BLE_4C-7C-D8-B5-08-C0", "C0:08:B5:D8:7C:4C")
            ? "OK 反例 别台设备(地址恰为本机字节反序)不匹配, 反序分支已删除"
            : "FAIL 反例 反序分支把别台设备命中了 —— 会解掉别人的配对");
        // 解绑汇总必须能区分"部分成功": 命中多条端点时, 一条解掉 + 一条失败不许被抹平成单值结论。
        var partial = WindowsPairing.Summarize(new[] { "Unpaired", "AccessDenied" }, new[] { "a", "b" });
        lines.Add(partial.Status == "Unpaired" && partial.Unpaired == 1 && partial.Failed == 1
            ? "OK 解绑汇总 部分成功(1 成功 + 1 失败)不被抹平"
            : $"FAIL 解绑汇总 部分成功被抹平: {partial.Status} U={partial.Unpaired} F={partial.Failed}");
        var allFail = WindowsPairing.Summarize(new[] { "AccessDenied", "Failed" }, new[] { "a", "b" });
        lines.Add(allFail.Status == "Failed" && allFail.Unpaired == 0
            ? "OK 解绑汇总 全失败 → Failed(不冒充已解绑)"
            : $"FAIL 解绑汇总 全失败却报 {allFail.Status}");
        var already = WindowsPairing.Summarize(new[] { "AlreadyUnpaired" }, new[] { "a" });
        lines.Add(already.Status == "AlreadyUnpaired" && already.Unpaired == 0 && already.Failed == 0
            ? "OK 解绑汇总 本就未配对 → AlreadyUnpaired(面板不断连不清状态)"
            : $"FAIL 解绑汇总 本就未配对却报 {already.Status}");
        lines.Add(WindowsPairing.Summarize(Array.Empty<string>(), Array.Empty<string>()).Status == "NotFound"
            ? "OK 解绑汇总 未命中 → NotFound" : "FAIL 解绑汇总 未命中却报非 NotFound");

        return lines;
    }

    /// 离线桩: 让 PostAsync/DownloadAsync 的异常分支不依赖真网络即可断言。
    sealed class StubHandler(Func<CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken) => send(cancellationToken);
    }

    static byte[] Hex(string s) => Convert.FromHexString(s.Replace("0x", "").Replace(" ", ""));

    static void CheckFrame(List<string> lines, JsonElement v)
    {
        var name = v.GetProperty("name").GetString()!;
        var payload = Hex(v.GetProperty("payload_hex").GetString()!);
        var got = BleFrame.Build((byte)v.GetProperty("cmd").GetUInt32(),
                                 (byte)v.GetProperty("key").GetUInt32(),
                                 (byte)v.GetProperty("keyflag").GetUInt32(), payload);
        var want = Hex(v.GetProperty("frame_hex").GetString()!);
        lines.Add(got.SequenceEqual(want) ? $"OK 帧 {name}"
            : $"FAIL 帧 {name}: 期望 {Convert.ToHexString(want)} 实得 {Convert.ToHexString(got)}");
    }

    static void CheckStream(List<string> lines, JsonElement v)
    {
        var name = v.GetProperty("name").GetString()!;
        var chunkBytes = Hex(v.GetProperty("chunk_hex").GetString()!);
        var got = StreamPayload.Build((byte)v.GetProperty("slot").GetUInt32(),
                                      v.GetProperty("total").GetUInt32(),
                                      v.GetProperty("offset").GetUInt32(), chunkBytes);
        var want = Hex(v.GetProperty("payload_hex").GetString()!);
        lines.Add(got.SequenceEqual(want) ? $"OK 流块 {name}"
            : $"FAIL 流块 {name}: 期望 {Convert.ToHexString(want)} 实得 {Convert.ToHexString(got)}");
    }

    static void CheckAck(List<string> lines, JsonElement v)
    {
        var name = v.GetProperty("name").GetString()!;
        var wantStatus = v.GetProperty("status").GetUInt32();
        var wantErrcode = v.GetProperty("errcode").GetUInt32();
        var wantTotal = v.GetProperty("total").GetUInt32();
        var wantCompleted = v.GetProperty("completed").GetUInt32();
        var ok = StreamPayload.TryParseAck(Hex(v.GetProperty("payload_hex").GetString()!),
            out var status, out var errcode, out var total, out var completed);
        if (!ok)
        {
            lines.Add($"FAIL 应答 {name}: 期望 TryParseAck=true " +
                      $"status={wantStatus} errcode={wantErrcode} total={wantTotal} completed={wantCompleted}，" +
                      "实得 TryParseAck=false");
            return;
        }
        var bad = status != wantStatus || errcode != wantErrcode
            || total != wantTotal || completed != wantCompleted;
        lines.Add(bad
            ? $"FAIL 应答 {name}: 期望 status={wantStatus} errcode={wantErrcode} total={wantTotal} completed={wantCompleted}，" +
              $"实得 status={status} errcode={errcode} total={total} completed={completed}"
            : $"OK 应答 {name}");
    }

    /// 短包规则（空 ACK / 短 ACK 不得当成功）：向量里既有"必须被拒"的反向用例，
    /// 也有一条 9 字节对照，证明被拒是因为长度不足而不是 TryParseAck 恒为 false。
    static void CheckShortAck(List<string> lines, JsonElement v)
    {
        var name = v.GetProperty("name").GetString()!;
        var raw = Hex(v.GetProperty("payload_hex").GetString()!);
        var expectOk = v.GetProperty("expect_ok").GetBoolean();
        var ok = StreamPayload.TryParseAck(raw, out var status, out var errcode, out var total,
            out var completed);
        if (ok != expectOk)
        {
            lines.Add(expectOk
                ? $"FAIL 短应答 {name}（{raw.Length} 字节）: 期望 TryParseAck=true，实得 false"
                : $"FAIL 短应答 {name}（{raw.Length} 字节）: 期望 TryParseAck=false（短包必须按暂态处理），" +
                  $"实得 true 且 status={status} errcode={errcode} total={total} completed={completed}");
            return;
        }
        if (!expectOk)
        {
            lines.Add($"OK 短应答 {name}（{raw.Length} 字节被拒）");
            return;
        }
        var wantStatus = v.GetProperty("status").GetUInt32();
        var wantErrcode = v.GetProperty("errcode").GetUInt32();
        var wantTotal = v.GetProperty("total").GetUInt32();
        var wantCompleted = v.GetProperty("completed").GetUInt32();
        var bad = status != wantStatus || errcode != wantErrcode
            || total != wantTotal || completed != wantCompleted;
        lines.Add(bad
            ? $"FAIL 短应答 {name}: 期望 status={wantStatus} errcode={wantErrcode} total={wantTotal} completed={wantCompleted}，" +
              $"实得 status={status} errcode={errcode} total={total} completed={completed}"
            : $"OK 短应答 {name}（9 字节对照字段正确）");
    }
}
