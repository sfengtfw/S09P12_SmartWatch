using System.Runtime.InteropServices;
using System.Text;
using WatchFaceStudio.Ble;
using WatchFaceStudio.Editor;
using WatchFaceStudio.Model;
using WatchFaceStudio.Services;
using WatchFaceStudio.Weather;

namespace WatchFaceStudio;

static class Program
{
    private static readonly StringBuilder Report = new();
    private static string _logPath = "";

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 0)
        {
            ApplicationConfiguration.Initialize();
            Application.Run(new MainForm());
            return 0;
        }
        AttachConsole(-1);
        _logPath = Path.Combine(Environment.CurrentDirectory, "watchface_cli.log");
        try
        {
            int code = RunCli(args).GetAwaiter().GetResult();
            return code;
        }
        catch (Exception ex)
        {
            Out("ERROR " + ex);
            return 1;
        }
        finally
        {
            try { File.WriteAllText(_logPath, Report.ToString(), Encoding.UTF8); } catch { }
        }
    }

    private static async Task<int> RunCli(string[] args)
    {
        string cmd = args[0].ToLowerInvariant();
        var opt = ParseOptions(args.Skip(1).ToArray());
        switch (cmd)
        {
            case "--selftest-sniff":
            {
                var lines = CodecSelfTest.RunSniffSelfTest();
                foreach (var l in lines) Out(l);
                return lines.Any(l => l.StartsWith("FAIL")) ? 1 : 0;
            }
            case "--selftest-cover":
            {
                var f = opt.Positional.FirstOrDefault();
                if (f == null || !File.Exists(f)) { Out("用法: --selftest-cover <表盘bin路径>"); return 1; }
                using var cover = GifCover.TryLoad(f);
                if (cover == null) { Out("封面: 无"); return 0; }
                Out($"封面: 已加载 {cover.Width}x{cover.Height} {cover.FrameCount}帧 " +
                    $"首帧时长 {cover.CurrentDelayMs}ms 动画={cover.IsAnimated} 文件={cover.SourceFile}");

                // 帧间像素差断言: 证实封面确为逐帧动画, 而非静态首帧的 N 份副本。
                // 首帧另存一份独立副本作基准, 避免 SamePixels 对同一 Bitmap 重复 LockBits(GDI+ 会抛异常);
                // CurrentFrame 是 GifCover 内部持有、循环复用的帧, 全程只读、绝不 Dispose。
                using var firstFrame = new System.Drawing.Bitmap(cover.CurrentFrame);
                int distinct = 0;
                for (int k = 0; k < cover.FrameCount; k++)
                {
                    if (!CodecSelfTest.SamePixels(firstFrame, cover.CurrentFrame)) distinct++;
                    cover.Advance();   // 走满 FrameCount 步恰好回到首帧, 帧索引复原到 0, 不影响后续使用
                }

                if (cover.FrameCount == 1)
                {
                    Out("帧差异: 单帧(静态封面)");
                    return 0;
                }
                Out($"帧差异: {distinct}/{cover.FrameCount} 帧与首帧不同");
                if (distinct >= 1)
                {
                    Out("PASS 帧间存在像素差异，动画非静态首帧");
                    return 0;
                }
                Out("FAIL 帧内容相同，动画实为静态首帧");
                return 1;
            }
            case "--selftest-load":
            {
                var f = opt.Positional.FirstOrDefault();
                if (f == null || !File.Exists(f)) { Out("用法: --selftest-load <表盘bin路径>"); return 1; }
                try
                {
                    var data = File.ReadAllBytes(f);
                    using var doc = FaceDocument.Load(f);
                    int imgs = doc.Elements.Sum(e => e.Images.Count);
                    Out($"打开成功: {doc.Elements.Count} 元素, {imgs} 张图");
                    Out(doc.Cover == null
                        ? "封面: 无"
                        : $"封面: 已加载 {doc.Cover.Width}x{doc.Cover.Height} {doc.Cover.FrameCount}帧 {doc.Cover.SourceFile}");

                    var rebuilt = doc.BuildBin(false);
                    bool eq = rebuilt.AsSpan().SequenceEqual(data);
                    Out($"{(eq ? "PASS" : "FAIL")} 未修改帧原样回写字节级一致 ({rebuilt.Length:N0} 字节)");

                    // 覆盖 Studio 真实保存路径: SaveBin -> BuildBin(true) -> UpdatePreview。
                    var saved = doc.BuildBin(true);
                    bool ok = eq;
                    var ph = doc.Elements.SelectMany(e => e.Images).FirstOrDefault(i => i.IsPlaceholder);
                    if (ph != null)
                    {
                        // 含占位帧: UpdatePreview 必须早退, 保存结果必须与原文件字节级一致, 绝不静默重编码。
                        bool saveEq = saved.AsSpan().SequenceEqual(data);
                        Out($"{(saveEq ? "PASS" : "FAIL")} 保存路径 BuildBin(true) 字节级一致 ({saved.Length:N0} 字节, 占位帧未被重编码)");
                        ok = ok && saveEq;
                        // 占位帧一旦被标脏, BuildBin 必须明确拒绝, 不静默把占位像素编码写回。
                        ph.Modified = true;
                        bool rejected = false;
                        try { doc.BuildBin(true); }
                        catch (InvalidDataException) { rejected = true; }
                        ph.Modified = false;
                        Out($"{(rejected ? "PASS" : "FAIL")} 占位帧被改脏时明确拒绝重编码（不静默丢帧）");
                        ok = ok && rejected;
                    }
                    else
                    {
                        // 纯 RLE / 指针表盘: 原有预览重生成路径不受影响, 只确认保存路径可正常完成。
                        Out($"PASS 保存路径 BuildBin(true) 正常完成 ({saved.Length:N0} 字节, 无占位帧)");
                    }
                    return ok ? 0 : 1;
                }
                catch (Exception ex) { Out("FAIL 打开失败: " + ex.Message); return 1; }
            }
            case "--selftest":
            {
                var files = opt.Positional.Count > 0
                    ? opt.Positional
                    : Directory.GetFiles(Environment.CurrentDirectory, "*.bin").Concat(
                        Directory.GetFiles(Environment.CurrentDirectory, "*.bin", SearchOption.AllDirectories)).Distinct().ToList();
                if (files.Count == 0) { Out("没有找到 bin 文件"); return 1; }
                Out($"自检 {files.Count} 个 bin 文件");
                var lines = CodecSelfTest.Run(files);
                foreach (var l in lines) Out(l);
                return lines.Any(l => l.StartsWith("FAIL")) ? 1 : 0;
            }
            case "--selftest-templates":
            {
                var dir = Path.Combine(Environment.CurrentDirectory, "selftest_out");
                var lines = CodecSelfTest.RunTemplates(dir);
                foreach (var l in lines) Out(l);
                return lines.Any(l => l.StartsWith("FAIL")) ? 1 : 0;
            }
            case "--selftest-maintenance":
            {
                var path = Path.Combine(Environment.CurrentDirectory, "vectors", "frames.json");
                var lines = await MaintenanceSelfTest.Run(path);
                foreach (var l in lines) Out(l);
                return lines.Any(l => l.StartsWith("FAIL")) ? 1 : 0;
            }
            case "--new":
            {
                var type = opt.Positional.FirstOrDefault() == "analog" ? WatchFaceStudio.Model.DialType.Analog : WatchFaceStudio.Model.DialType.Digital;
                var outp = opt.Positional.ElementAtOrDefault(1) ?? (type == WatchFaceStudio.Model.DialType.Analog ? "new_analog.bin" : "new_digital.bin");
                using var doc = WatchFaceStudio.Model.TemplateFactory.Create(type, null);
                doc.SaveBin(outp);
                Out($"已生成 {outp} ({new FileInfo(outp).Length:N0} 字节, {(type == WatchFaceStudio.Model.DialType.Analog ? "指针型" : "数字型")})");
                return 0;
            }
            case "--add":
            {
                if (opt.Positional.Count < 5)
                {
                    Out("用法: --add <输入.bin> <类型如0x0D> <alpha 0|1> <插入到第几层之后，-1=末尾> <输出.bin>");
                    return 1;
                }
                string inPath = opt.Positional[0];
                string hex = opt.Positional[1].Replace("0x", "", StringComparison.OrdinalIgnoreCase);
                byte baseType = Convert.ToByte(hex, 16);
                int alpha = int.Parse(opt.Positional[2]);
                int after = int.Parse(opt.Positional[3]);
                string outPath = opt.Positional[4];
                var info = WatchFaceStudio.Model.LayerCatalog.Find(baseType);
                if (info == null) { Out($"未知类型 0x{baseType:X2}"); return 1; }
                using var doc = WatchFaceStudio.Model.FaceDocument.Load(inPath);
                var el = WatchFaceStudio.Model.TemplateFactory.CreateElement(info, alpha != 0);
                int insert = after < 0 ? doc.Elements.Count : Math.Clamp(after + 1, 1, doc.Elements.Count);
                doc.Elements.Insert(insert, el);
                doc.SaveBin(outPath);
                Out($"已新增图层 {insert} -> {outPath}（{new FileInfo(outPath).Length:N0} 字节，type=0x{el.Type:X2}，{el.Count} 张）");
                return 0;
            }
            case "--move":
            {
                if (opt.Positional.Count < 4)
                {
                    Out("用法: --move <输入.bin> <源图层> <目标下标> <输出.bin>");
                    return 1;
                }
                using var doc = WatchFaceStudio.Model.FaceDocument.Load(opt.Positional[0]);
                int src = int.Parse(opt.Positional[1]);
                int dest = int.Parse(opt.Positional[2]);
                if (!WatchFaceStudio.Editor.DocumentEditor.MoveElement(doc, src, dest))
                {
                    Out("移动失败：首层固定，源/目标序号必须 ≥1 且不越界");
                    return 1;
                }
                doc.SaveBin(opt.Positional[3]);
                Out($"已移动图层 {src} -> {dest} -> {opt.Positional[3]}（{new FileInfo(opt.Positional[3]).Length:N0} 字节）");
                return 0;
            }
            case "--delete":
            {
                if (opt.Positional.Count < 3)
                {
                    Out("用法: --delete <输入.bin> <图层序号> <输出.bin>");
                    return 1;
                }
                using var doc = WatchFaceStudio.Model.FaceDocument.Load(opt.Positional[0]);
                int idx = int.Parse(opt.Positional[1]);
                if (!WatchFaceStudio.Editor.DocumentEditor.DeleteElement(doc, idx))
                {
                    Out("删除失败：序号越界或该图层是预览图层");
                    return 1;
                }
                doc.SaveBin(opt.Positional[2]);
                Out($"已删除图层 {idx} -> {opt.Positional[2]}（{new FileInfo(opt.Positional[2]).Length:N0} 字节，剩余 {doc.Elements.Count} 个元素）");
                return 0;
            }
            case "--replace":
            {
                if (opt.Positional.Count < 5)
                {
                    Out("用法: --replace <输入.bin> <图层序号> <槽位序号或-1> <输出.bin> <图片...>");
                    return 1;
                }
                string inp = opt.Positional[0];
                int layer = int.Parse(opt.Positional[1]);
                int slot = int.Parse(opt.Positional[2]);
                string outp = opt.Positional[3];
                var pngs = opt.Positional.Skip(4).ToList();
                using var doc = WatchFaceStudio.Model.FaceDocument.Load(inp);
                if (layer < 0 || layer >= doc.Elements.Count) { Out("图层序号越界"); return 1; }
                var bmps = new List<System.Drawing.Bitmap>();
                foreach (var f in pngs)
                {
                    using var fs = File.OpenRead(f);
                    using var tmp = new System.Drawing.Bitmap(fs);
                    bmps.Add(new System.Drawing.Bitmap(tmp));
                }
                int n = WatchFaceStudio.Editor.DocumentEditor.ReplaceImages(doc.Elements[layer], bmps, slot);
                for (int i = n; i < bmps.Count; i++) bmps[i].Dispose();
                doc.SaveBin(outp);
                Out($"已替换图层 {layer} 的 {n} 张图片 -> {outp} ({new FileInfo(outp).Length:N0} 字节)");
                return 0;
            }
            case "--crc":
            {
                var data = Convert.FromHexString(string.Concat(opt.Positional));
                Out("table[1]=" + WatchFaceStudio.Ble.BleFrame.CrcTable[1].ToString("X2"));
                Out("crc=" + WatchFaceStudio.Ble.BleFrame.Crc16Arc(data).ToString("X4"));
                return 0;
            }
            case "--debugimg":
            {
                var f = opt.Positional[0];
                int ei = int.Parse(opt.Positional.ElementAtOrDefault(1) ?? "0");
                int ii = int.Parse(opt.Positional.ElementAtOrDefault(2) ?? "0");
                var c = WatchFaceStudio.Codec.WatchFaceCodec.Parse(File.ReadAllBytes(f));
                int gi = 0;
                for (int e = 0; e < ei; e++) gi += c.Elements[e].Count;
                gi += ii;
                var el = c.Elements[ei];
                var blob = c.Blobs[gi];
                int ts = blob[0] | (blob[1] << 8);
                int b0 = blob[2] | (blob[3] << 8);
                Out($"elem {ei} type=0x{el.Type:X2} count={el.Count} img={ii} size={blob.Length} ts={ts} height={ts/4} b0={b0} ln={b0>>5} flag={b0&31}");
                Out("first 32: " + Convert.ToHexString(blob.AsSpan(0, Math.Min(32, blob.Length))));
                Out("data @ts: " + Convert.ToHexString(blob.AsSpan(ts, Math.Min(24, blob.Length - ts))));
                try
                {
                    if (WatchFaceStudio.Codec.WatchFaceCodec.IsPointerType(el.Type))
                    {
                        using var bmp = WatchFaceStudio.Codec.WatchFaceCodec.DecodePointerImage(blob, el.W, el.H);
                        Out($"pointer decode OK {bmp.Width}x{bmp.Height}");
                    }
                    else
                    {
                        using var bmp = WatchFaceStudio.Codec.WatchFaceCodec.DecodeImage(blob, (el.Type & 0x80) != 0, out int w, out int h);
                        Out($"decode OK {w}x{h}");
                    }
                }
                catch (Exception ex) { Out("decode ERR " + ex.Message); }
                return 0;
            }
            case "--scan":
            {
                var list = await WatchBleClient.ScanAsync(TimeSpan.FromSeconds(8));
                foreach (var (addr, name) in list)
                    Out($"{name}\t{addr:X12}");
                return list.Count > 0 ? 0 : 1;
            }
            case "--push":
            case "--sync":
            {
                string mac = opt.Get("--mac", "C0:08:B5:D8:7C:4C");
                string? file = cmd == "--push" ? opt.Positional.FirstOrDefault() : null;
                if (cmd == "--push" && (file == null || !File.Exists(file)))
                {
                    Out("用法: --push <表盘.bin> [--slot 0] [--mac MAC] [--sync]");
                    return 1;
                }
                using var ble = new WatchBleClient();
                ble.VerboseFrames = opt.Has("--verbose");
                ble.Log += Out;
                Out($"连接 {mac} ...");
                await ble.ConnectAsync(mac);
                Out("连接成功");
                if (file != null)
                {
                    int slot = int.Parse(opt.Get("--slot", "0"));
                    var bytes = File.ReadAllBytes(file);
                    Out($"推送 {file} ({bytes.Length:N0} 字节) -> 槽位 {slot}");
                    var progress = new Progress<(uint Done, uint Total)>(p =>
                    {
                        if (p.Done == p.Total || p.Done % 51200 < 1018)
                            Out($"  {p.Done * 100.0 / Math.Max(1, p.Total):F1}%  {p.Done:N0}/{p.Total:N0}");
                    });
                    using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
                    await ble.SendWatchFaceAsync(bytes, (byte)slot, progress, cts.Token);
                    Out("表盘推送完成");
                }
                bool doSync = cmd == "--sync" || opt.Has("--sync");
                if (doSync)
                {
                    await ble.SyncTimeAsync(DateTime.Now);
                    string city = opt.Get("--city", "深圳");
                    WeatherNow weather;
                    if (opt.Has("--lat") && opt.Has("--lon"))
                        weather = await WeatherService.FetchAsync(double.Parse(opt.Get("--lat", "22.54")),
                            double.Parse(opt.Get("--lon", "114.06")), city);
                    else
                        weather = await WeatherService.FetchAsync(city);
                    Out($"天气: {weather.City} {weather.TempC}°C {weather.Description} 湿度{weather.Humidity}% 风{weather.WindKmh}km/h");
                    await ble.SyncWeatherAsync(weather);
                    Out("时间与天气同步完成");
                }
                ble.Disconnect();
                return 0;
            }
            case "--fw-check":
            // 同义分支: 一次查询本来就同时打印固件与 UI 包两行, 分开写两套只会让文案漂移。
            case "--ui-check":
            {
                // 30 秒超时是接口层契约的一部分: ExtraPackageApi 自身不设 Timeout, 由构造方给。
                using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                var (ble, dev) = await ConnectForMaint(opt);
                try
                {
                    var api = new ExtraPackageApi(http, opt.Get("--server", ExtraPackageApi.DefaultServer));
                    var fw = await api.GetFirmwareAsync(dev.BleName, dev.FirmwareFlag, "0", dev.BleAddress);
                    Out(fw == null ? "官方固件: 无返回" : $"官方固件: {fw.Version} {fw.FileSize} 字节 {fw.FileName}");
                    var ui = await api.GetUiPackAsync(dev.BleName, dev.FirmwareFlag, dev.FirmwareVersion);
                    Out(ui == null ? "官方 UI 包: 无匹配（版本串没对上）"
                                   : $"官方 UI 包: {ui.Version} {ui.FileSize} 字节 {ui.FileName}");
                    return 0;
                }
                catch (ApiException ex)
                {
                    // "查询失败"与"服务器没有包"是两件事: 前者走这里并返回非 0, 不冒充没有包。
                    Out("查询失败: " + ExtraPackageApi.DescribeError(ex));
                    return 1;
                }
                finally { ble.Dispose(); }
            }
            case "--fw-flash":
            case "--ui-flash":
            {
                bool isUi = cmd == "--ui-flash";
                // 和 Python 侧同口径: 没有 --yes 一律不写设备(拒绝是免费的, 误刷不是)。
                if (!opt.Has("--yes"))
                {
                    Out($"{cmd} 需要 --yes 才会真的刷写（" +
                        (isUi ? "UI 包 11,781,119 字节（约 11.2 MiB）/ 11573 帧 / 21–48 分钟" : "固件约 2.99MB") +
                        "；中止与掉线均不续传，重跑只能从头开始）");
                    return 2;
                }
                // --accept-unverified 只在 --fw-flash 生效: UI 包本来就没有可读回的版本,
                // 这个开关改变不了它的任何判据, 给了也不该被当真。
                bool acceptUnverified = !isUi && opt.Has("--accept-unverified");
                // 30 秒超时是接口层契约的一部分: ExtraPackageApi 自身不设 Timeout, 由构造方给。
                using var httpQuery = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                // 下载单独一个 HttpClient: 30 秒超时覆盖整个响应体, 会把 11.2 MiB 的传输砍断。
                using var httpDownload = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                // 固件版本闸门: 包名里取不到 Vxxx 就无法核实"设备真在跑新固件"。
                // 默认在**任何刷写连接之前**拒绝(退出码 2); --accept-unverified 才放行, 且必须自曝不核实。
                string token = "";
                bool TokenGate(string fileName)
                {
                    if (isUi) return true;   // UI 包没有可读回的版本, 这道闸门对它无意义
                    token = FlashWorkflow.ExpectTokenFromName(fileName);
                    if (token != "") return true;
                    if (!acceptUnverified)
                    {
                        Out("包名里取不到版本标记（应形如 ..._V206_...），无法核实固件版本；" +
                            "确认无误可加 --accept-unverified 强制继续");
                        return false;
                    }
                    Out("警告: --accept-unverified 已生效，本次不做版本核实（包名里取不到版本标记）");
                    return true;
                }
                try
                {
                    // ① 定位包: 查包 → 下载 → 包预检 —— 全程不占 BLE 链路(11.2 MiB 下载可能十几分钟);
                    //    刷写连接放到最后(②)。--file 的存在性也在这里(连接之前)判掉。
                    string path;
                    PackageInfo? info = null;
                    BleDeviceInfo? dev = null;
                    if (opt.Has("--file"))
                    {
                        // 本地包直刷: 与 Python 的 --file 对齐, 省掉重复下载。
                        path = opt.Get("--file", "");
                        if (!File.Exists(path)) { Out("--file 指向的文件不存在: " + path); return 1; }
                        // 体积下限: 32 字节的 "UI\0S09_V2\0" 能过 CheckUiPack 与机型门,
                        // 真拿去刷会把分区冲成垃圾; 这类占位/头文件必须在连接之前拒掉。
                        long len = new FileInfo(path).Length;
                        long floor = isUi ? 1L << 20 : 100L * 1024;
                        if (len < floor)
                        {
                            Out($"{(isUi ? "UI 包" : "固件")}只有 {len:N0} 字节，低于下限 " +
                                $"{(isUi ? "1 MB" : "100 KB")}：这不可能是完整包，已拒绝刷写");
                            return 2;
                        }
                        // ★ 版本标记闸门放在任何连接之前: 取不到标记就退出 2, 一次连接都不建立。
                        if (!TokenGate(Path.GetFileName(path))) return 2;
                        // UI 包预检必须核对机型, 只能先读一次设备信息(读完立即断开);
                        // 固件 --file 连设备信息都不需要, 所以全程只在刷写时连一次。
                        if (isUi) dev = await ProbeDeviceThenDisconnect(opt);
                    }
                    else
                    {
                        // 查服务器包必须带设备信息(bleName/标识/固件版本串都来自手表), 只能先连一次读数;
                        // 读完立刻断开, 后面的查询/下载/预检都不占 BLE 链路。
                        dev = await ProbeDeviceThenDisconnect(opt);
                        var api = new ExtraPackageApi(httpQuery, opt.Get("--server", ExtraPackageApi.DefaultServer));
                        info = isUi
                            ? await api.GetUiPackAsync(dev.BleName, dev.FirmwareFlag, dev.FirmwareVersion)
                            : await api.GetFirmwareAsync(dev.BleName, dev.FirmwareFlag, "0", dev.BleAddress);
                        if (info == null) { Out("服务器没有匹配的包"); return 1; }
                        // 同样在刷写连接之前拒掉: 免得白下载几 MB 才发现无法核实版本。
                        if (!TokenGate(info.FileName)) return 2;
                        var dir = opt.Get("--outdir", Path.Combine(Environment.CurrentDirectory, "firmware"));
                        var downloader = new ExtraPackageApi(httpDownload, opt.Get("--server", ExtraPackageApi.DefaultServer));
                        path = await downloader.DownloadAsync(info, dir, null);
                    }
                    var bytes = File.ReadAllBytes(path);
                    Out($"{(isUi ? "UI 包" : "固件")} 已就位: {path} ({bytes.Length:N0} 字节" +
                        (info == null ? "" : $", 版本 {info.Version}") + ")");

                    // 写设备前的包校验。UI 包的 Ok 只代表头两字节是 "UI", 真正的安全门是
                    // Preflight 里的机型 × 设备标识核对; 固件的 tail 必须是**文件末 64 字节**,
                    // 传成文件开头等于没校验尾部。
                    PackageFormat.UiPackCheck preChk;
                    if (isUi)
                    {
                        preChk = PackageFormat.CheckUiPack(bytes[..Math.Min(64, bytes.Length)], bytes.Length);
                        var pre = FlashWorkflow.Preflight(preChk, dev, true);
                        if (!pre.Ok) { Out("预检未通过: " + pre.Error); return 1; }
                        Out("预计耗时: " + pre.EstDurationHint);
                    }
                    else
                    {
                        var chk = PackageFormat.CheckUfw(bytes[..Math.Min(16, bytes.Length)],
                            bytes[Math.Max(0, bytes.Length - 64)..], bytes.Length);
                        if (!chk.Ok) { Out("预检未通过: " + chk.Error); return 1; }
                        // 固件不看机型, 但仍包成 UiPackCheck: "以 devNow 复检"只有一套实现。
                        preChk = new PackageFormat.UiPackCheck(chk.Ok, "", "", "", chk.Error, bytes.Length);
                        Out("预计耗时: " + FlashWorkflow.Estimate(bytes.Length));
                    }

                    // ② 包已预检通过, 这时才建立刷写连接。
                    var (ble, devNow) = await ConnectForMaint(opt);
                    try
                    {
                        // ★ 上面的预检用的是查询时那份设备信息(可能已经过了一整轮下载)。
                        // 刷写连接刚重读过 DEVICE_INFO, 机型门必须以 devNow 为准 —— 否则中途
                        // 换表/重连到另一块表时, 旧快照会让 Preflight 形同虚设。
                        var recheck = FlashWorkflow.Preflight(preChk, devNow, isUi);
                        if (!recheck.Ok)
                        {
                            Out("刷写前复检未通过（以刚读到的设备信息为准）: " + recheck.Error);
                            return 2;
                        }
                        var wf = new FlashWorkflow
                        {
                            StreamCore = (prg, ct) => ble.SendStreamAsync(
                                isUi ? WatchBleClient.KeyUiFileCmd : WatchBleClient.KeyOtaFileCmd,
                                isUi ? WatchBleClient.KeyUiFileKey : WatchBleClient.KeyOtaFileKey,
                                bytes, 0, isUi ? "UI 包" : "固件", prg, ct),
                            // token 非空时这个探测必须核对版本串, 否则"没核实"会被状态机当成 Done。
                            ReconnectStable = ct => BleStableProbe(ble, devNow, token, ct),
                            ExpectVersionToken = token,
                            // Done 文案按包类型分支: 固件缺版本标记时 token 也是空串, 不能靠它推断。
                            IsUiPack = isUi,
                            Log = Out,
                        };
                        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(FlashWorkflow.DefaultTimeoutMinutes));
                        var r = await wf.RunAsync(new PctProgress(Out), cts.Token);
                        Out($"[{r.Phase}] {r.Message}");
                        return r.Phase == FlashPhase.Done ? 0 : 1;
                    }
                    finally { ble.Dispose(); }
                }
                catch (ApiException ex)
                {
                    Out("查询/下载失败: " + ExtraPackageApi.DescribeError(ex));
                    return 1;
                }
            }
            case "--bind":
            {
                var (ble, _) = await ConnectForMaint(opt);
                try
                {
                    var rep = await ble.BindAsync();
                    Out(rep.Payload.Length == 0
                        ? "手表回了空 ACK —— 不证明绑定成功（该固件对任意 key 都回空 ACK）"
                        : $"手表应答 {Convert.ToHexString(rep.Payload)}（同样不构成成功证据）");
                    return 0;
                }
                finally { ble.Dispose(); }
            }
            case "--unbind":
            {
                var mac = opt.Get("--mac", "C0:08:B5:D8:7C:4C");
                var r = await WindowsPairing.TryUnpairAsync(mac);
                Out(r.Status == "NotFound"
                    ? $"系统配对列表里没有 {mac} —— 无需解绑（官方 unbind 也不向手表发帧）"
                    : $"取消配对: {r.Status}（{r.Counts}；id={r.Id}）");
                // 退出码: 无需解绑 / 全部成功 = 0; 全部失败或部分成功 = 1 ——
                // 只要还有失败项, 用户就必须去「设置 → 蓝牙」手动删, 不能报成功。
                return r.Failed > 0 ? 1 : 0;
            }
            case "--help":
            {
                PrintUsage();
                return 0;
            }
            default:
                PrintUsage();
                return 1;
        }
    }

    /// 连上手表并读一次 DEVICE_INFO。调用方负责最终 Dispose。
    /// 连接/读信息失败时必须自己 Dispose —— 否则异常路径会把一条已建立的连接留在那里。
    static async Task<(WatchBleClient Ble, BleDeviceInfo Dev)> ConnectForMaint(Options opt)
    {
        var ble = new WatchBleClient();
        // 把连接过程写进 CLI 日志(含"正在连接 …"): 失败时能看出到底有没有尝试过连接。
        ble.Log += Out;
        try
        {
            var mac = opt.Get("--mac", "C0:08:B5:D8:7C:4C");
            await ble.ConnectAsync(mac);
            var dev = await ble.ReadDeviceInfoParsedAsync();
            Out($"设备: {dev.BleName} 标识 {dev.FirmwareFlag} 版本 {dev.FirmwareVersion}");
            return (ble, dev);
        }
        catch
        {
            ble.Dispose();
            throw;
        }
    }

    /// 只读一次 DEVICE_INFO 就断开: 查服务器包与 UI 包预检都需要设备信息,
    /// 但下载/预检期间不该占用 BLE 链路(刷写前会再 ConnectForMaint 一次)。
    static async Task<BleDeviceInfo> ProbeDeviceThenDisconnect(Options opt)
    {
        var (ble, dev) = await ConnectForMaint(opt);
        ble.Dispose();
        Out("已读取设备信息并断开（下载/预检期间不占用 BLE 链路）");
        return dev;
    }

    /// 刷完的重连核实: 断开 → 等待落盘 → 重连并观察 25 秒 → 回读 DEVICE_INFO。
    /// expectToken 非空(固件)时必须核对版本串, 不含即返回 false —— 状态机据此判 Failed,
    /// 否则"版本没核实"会被当成 Done 报出去。UI 包版本读不回来, 只做稳定性观察。
    static async Task<bool> BleStableProbe(WatchBleClient ble, BleDeviceInfo dev, string expectToken,
        CancellationToken ct)
    {
        ble.Disconnect();
        Out("等待 12s 让手表落盘/重启…");
        await Task.Delay(TimeSpan.FromSeconds(12), ct);
        for (int i = 1; i <= 10; i++)
        {
            try
            {
                await ble.ConnectAsync(dev.BleAddress, ct);
                var start = DateTime.UtcNow;
                while ((DateTime.UtcNow - start).TotalSeconds < 25)
                {
                    if (!ble.Connected) throw new IOException("连接已断");
                    await Task.Delay(1000, ct);
                }
                var d2 = await ble.ReadDeviceInfoParsedAsync(ct);
                Out($"重连稳定（第 {i} 次）: {d2.FirmwareVersion}");
                if (expectToken != "" && !d2.FirmwareVersion.Contains(expectToken))
                {
                    Out($"版本串不含 {expectToken}，视为未核实");
                    return false;
                }
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                Out($"第 {i} 次重连失败: {ex.Message}");
                try { ble.Disconnect(); } catch { }
                await Task.Delay(3000, ct);
            }
        }
        return false;
    }

    /// 控制台进度: 每涨 1% 打一行(UI 包上万帧, 逐帧打会把日志冲爆), 且同步执行保证顺序。
    private sealed class PctProgress(Action<string> log) : IProgress<(uint Done, uint Total)>
    {
        private double _last = -1;
        public void Report((uint Done, uint Total) value)
        {
            double pct = value.Total == 0 ? 100 : value.Done * 100.0 / value.Total;
            if (pct - _last < 1 && value.Done != value.Total) return;
            _last = pct;
            log($"  {pct:F1}% ({value.Done:N0}/{value.Total:N0})");
        }
    }

    static void PrintUsage()
    {
        Out("用法: WatchFaceStudio <命令> [参数]");
        Out("  --selftest [bin...]            逐图解码/编码 round-trip 自检");
        Out("  --selftest-templates           模板生成自检（产物在 selftest_out/）");
        Out("  --selftest-maintenance         维护链路自检（读 vectors/frames.json 与 api_*.json）");
        Out("  --new <digital|analog> [out]   新建表盘");
        Out("  --add <in> <类型> <alpha> <插入位置> <out>");
        Out("  --move <in> <源> <目标> <out>  调整图层顺序");
        Out("  --delete <in> <序号> <out>     删除图层");
        Out("  --replace <in> <图层> <槽位> <out> <图片...>");
        Out("  --push <表盘.bin> [--slot N] [--mac MAC] [--sync]");
        Out("  --sync [--city 城市] [--mac MAC]  同步时间/时区/天气");
        Out("  --scan                         扫描附近的 BLE 设备");
        Out("  --fw-check | --ui-check        只读查询：连手表读 DEVICE_INFO，再查官方固件与 UI 包");
        Out("                                 （两条命令等价，都会打印固件+UI 两行；不改设备状态、不下载）");
        Out("  --fw-flash --yes [--accept-unverified]  刷官方固件（约 2.99MB；不加 --yes 直接拒绝）");
        Out("                                 --accept-unverified: 包名里取不到 Vxxx 时仍强制刷写，");
        Out("                                 本次不做版本核实（只对 --fw-flash 生效）");
        Out("  --ui-flash --yes               刷官方 UI 资源包（11,781,119 字节 / 约 11.2 MiB / 11573 帧 /");
        Out("                                 21–48 分钟；中止与掉线均不续传；未在真机执行过，");
        Out("                                 官方提示“设备运行正常请勿使用”）");
        Out("  --bind                         复刻官方“绑定”：只发一帧 IDENTITY/UPDATE，空 ACK 不证明成功");
        Out("  --unbind [--mac MAC]           取消 Windows 系统配对（官方 unbind 也不向手表发帧）");
        Out("  --help                         显示本帮助");
        Out("公共参数: --mac MAC | --server URL | --outdir 目录 | --file 本地包（跳过下载）");
    }

    private sealed class Options
    {
        public List<string> Positional = new();
        public Dictionary<string, string> Values = new(StringComparer.OrdinalIgnoreCase);
        public HashSet<string> Flags = new(StringComparer.OrdinalIgnoreCase);
        public bool Has(string k) => Flags.Contains(k) || Values.ContainsKey(k);
        public string Get(string k, string def) => Values.TryGetValue(k, out var v) ? v : def;
    }

    private static Options ParseOptions(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a.StartsWith("--"))
            {
                if (i + 1 < args.Length && !args[i + 1].StartsWith("--"))
                {
                    // 仅把已知需要值的选项吃掉下一个参数
                    if (a is "--slot" or "--mac" or "--city" or "--lat" or "--lon"
                        or "--file" or "--server" or "--outdir")
                    {
                        o.Values[a] = args[++i];
                        continue;
                    }
                }
                o.Flags.Add(a);
            }
            else o.Positional.Add(a);
        }
        return o;
    }

    private static void Out(string msg)
    {
        Report.AppendLine(msg);
        try { Console.WriteLine(msg); } catch { }
    }
}
