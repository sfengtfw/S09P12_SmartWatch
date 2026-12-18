using WatchFaceStudio.Ble;
using WatchFaceStudio.Services;

namespace WatchFaceStudio.Editor;

/// 设备维护: 固件修复 / UI 修复 / 绑定 / 解绑 的统一入口。
/// 与 MainForm 共用同一个 WatchBleClient 实例, 绝不开第二条 BLE 连接。
/// 上半区只读(设备信息 + 服务器包对照); 下半区是刷写动作: 预检 → 键入 YES → 流式刷写 → 重连核实。
public sealed class MaintenanceForm : Form
{
    private readonly WatchBleClient _ble;
    private readonly Action<string> _log;
    private readonly string _firmwareDir;
    // 30 秒超时是接口层契约的一部分: ExtraPackageApi 自身不设 Timeout, 由构造方给。
    // 单独持有 _http 只为了窗体关闭时能释放连接池(反复开关面板不累积 socket)。
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };
    private readonly ExtraPackageApi _api;
    // 下载必须走独立连接池: 11,781,119 字节（约 11.2 MiB）的 UI 包在慢网下会被 30 秒超时切断(实测 4-9 KB/s)。
    // 查询仍走 _api(有超时), 两条连接池互不影响。
    private readonly HttpClient _httpDownload = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ExtraPackageApi _apiDownload;

    // 刷写半区控件
    private Button _btnRefresh = null!, _btnDlFw = null!, _btnFlashFw = null!, _btnDlUi = null!, _btnFlashUi = null!, _btnAbort = null!;
    private Button _btnBind = null!, _btnUnbind = null!;
    private ProgressBar _bar = null!;
    private Label _lblPct = null!;
    // 必须是字段: 绑定/解绑按钮(本任务)与刷写按钮共用这一行, 布局在构造函数里一次搭好。
    private FlowLayoutPanel _actFlow = null!;
    private CancellationTokenSource? _cts;
    // ★ 入口重入守卫: 必须在第一个 await 之前同步置位。
    // _cts 要到"键入 YES 之后"才赋值, 只判 _cts 挡不住"预检前复读设备信息"那个让出点:
    // 双击会让第二副本也进来, 第二遍 DEVICE_INFO 5 秒超时后弹框叠在确认框上。
    private bool _flashBusy;
    // ★ 必须是字段而不是 FlashAsync 的局部变量: 版本核实发生在 ReconnectStableAsync 里。
    // 若标记只留在局部变量, 固件路径会拿空串比对 —— 空串在契约里等于"UI 包: 稳定即通过",
    // 于是固件刷写的"已核实"会变成假的。
    private string _expectToken = "";

    private readonly ListView _facts = new()
    {
        Dock = DockStyle.Fill,
        View = View.Details,
        FullRowSelect = true,
        Columns = { new ColumnHeader { Text = "项目", Width = 190 },
                    new ColumnHeader { Text = "设备侧", Width = 300 },
                    new ColumnHeader { Text = "服务器 / 本地", Width = 360 } },
    };
    private BleDeviceInfo? _dev;
    private PackageInfo? _fw, _ui;
    // "查询失败"的原因单独存, 与"服务器没有包"(null 且无错误)分开;
    // 不要为了少两个字段把错误塞进包对象, 否则 Describe 就无法二分。
    private string _fwErr = "", _uiErr = "";
    // 刷新重入守卫: 只挡住并发的第二次刷新, 不阻塞 UI 线程(所以不用锁/Lock)。
    private bool _refreshing;

    public MaintenanceForm(WatchBleClient ble, Action<string> log, string firmwareDir)
    {
        _ble = ble; _log = log; _firmwareDir = firmwareDir;
        _api = new ExtraPackageApi(_http);
        _apiDownload = new ExtraPackageApi(_httpDownload);
        Text = "设备维护（固件修复 / UI 修复 / 绑定 / 解绑）";
        Width = 940; Height = 560; StartPosition = FormStartPosition.CenterParent;
        var top = new GroupBox { Text = "只读信息（打开面板即刷新，不做任何写入）", Dock = DockStyle.Fill };
        top.Controls.Add(_facts);
        Controls.Add(top);

        // ★ 停靠顺序不能换: WinForms 按 z 序**逆序**布局, 最后加入的控件最先停靠。
        // act(Bottom) 必须加在 top(Fill) 之后, 否则 Fill 先占满整块、act 被挤成 0 高。
        var act = new GroupBox { Text = "维护动作（刷写/绑定/解绑，均需确认）", Dock = DockStyle.Bottom };
        _actFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        // 「刷新」是 Load 之外唯一的重新查询入口: 刷完固件/换连另一块表后, _dev/_facts/_fw/_ui
        // 都会停在旧值上, 没有它就只能关掉面板重开。
        _btnRefresh = new Button { Text = "刷新", AutoSize = true };
        _btnDlFw = new Button { Text = "下载固件", AutoSize = true };
        _btnFlashFw = new Button { Text = "刷固件", AutoSize = true };
        _btnDlUi = new Button { Text = "下载 UI 包", AutoSize = true };
        _btnFlashUi = new Button { Text = "刷 UI 包", AutoSize = true };
        _btnAbort = new Button { Text = "中止", AutoSize = true, Enabled = false };
        // 进度条从 420 收到 300: 动作区多了一个「刷新」按钮, 420 会让整行溢出而把绑定/解绑挤到第三行。
        _bar = new ProgressBar { Width = 300, Minimum = 0, Maximum = 1000 };
        _lblPct = new Label { AutoSize = true, Text = "空闲" };
        _actFlow.Controls.AddRange(new Control[] { _btnRefresh, _btnDlFw, _btnFlashFw, _btnDlUi, _btnFlashUi, _btnAbort, _bar, _lblPct });
        // 绑定/解绑不是"刷写": 前者只发一帧, 后者一帧都不发(纯本机), 所以排在刷写动作之后。
        _btnBind = new Button { Text = "绑定（发 IDENTITY 帧）", AutoSize = true };
        _btnUnbind = new Button { Text = "解绑（仅本机）", AutoSize = true };
        _actFlow.Controls.AddRange(new Control[] { _btnBind, _btnUnbind });
        act.Controls.Add(_actFlow);
        // 实测(无窗口构造 + 布局): 第一行是 6 个动作按钮 + 进度条 + 百分比, 第二行是绑定/解绑,
        // 控件底边到 71px; 原来 96 减掉标题与内边距只剩 ~68, 会把第二行裁掉一截, 所以加到 132。
        act.Height = 132;
        _btnRefresh.Click += async (_, _) => await GuardAsync(RefreshSafely);
        _btnDlFw.Click += async (_, _) => await GuardAsync(() => DownloadAsync(_fw, "固件"));
        _btnDlUi.Click += async (_, _) => await GuardAsync(() => DownloadAsync(_ui, "UI 包"));
        // 刷写也必须走 GuardAsync: 事件处理器是 async void, 异常逃逸会直接崩进程(Program 没有
        // Application.ThreadException 兜底)。Path.Combine/File.ReadAllBytes/确认框/收尾 MessageBox
        // 都在 RunAsync 护栏之外, 任何一处抛都不能放任它逃出事件。
        _btnFlashFw.Click += async (_, _) => await GuardAsync(() => FlashAsync(false, CancellationToken.None));
        _btnFlashUi.Click += async (_, _) => await GuardAsync(() => FlashAsync(true, CancellationToken.None));
        _btnBind.Click += async (_, _) => await GuardAsync(BindAsync);
        _btnUnbind.Click += async (_, _) => await GuardAsync(UnbindAsync);
        // 中止只置位令牌(不自己造中断): 由 SendStreamAsync 在块边界检查令牌、等应答时也会随之退出,
        // 半截的写入分片不在这里强行打断。
        _btnAbort.Click += (_, _) => _cts?.Cancel();
        Controls.Add(act);

        // 打开面板的 async void 事件: 异常必须被 RefreshSafely 吃干净, 不许逃逸崩进程。
        Load += async (_, _) => await RefreshSafely();
    }

    /// 所有异常在此收口: GUI 的 async 事件里异常逃逸会直接崩进程。
    public async Task RefreshSafely()
    {
        try { await RefreshAsync(); }
        catch (Exception ex)
        {
            TryLog("维护面板刷新失败: " + ex.Message);
            // 等待期间窗口可能已被关闭: 对已释放的窗体弹 MessageBox 会再抛一次, 必须挡住。
            if (!IsDisposed && IsHandleCreated)
                MessageBox.Show(this, ex.Message, "刷新失败");
        }
    }

    public async Task RefreshAsync(CancellationToken ct = default)
    {
        // 重入守卫: 两次并发刷新会交错 Clear/AddRow 拼出重复行, 更糟的是 _fwErr/_uiErr 只在开头清一次,
        // 于是能拼出违反二分约束的状态 —— 刷新 B 清空 _fwErr, 刷新 A 的 Guard 写入"查询失败"并返回 null,
        // 刷新 B 再成功赋 _fw → 行上写"查询失败"但 FirmwareInfo 非 null。
        // 已在刷新时直接放弃本次请求(第二次刷新没有新信息可拿), 用 try/finally 复位, 不用锁阻塞 UI 线程。
        if (_refreshing) { TryLog("维护面板正在刷新, 忽略重复的刷新请求"); return; }
        _refreshing = true;
        try
        {
            // 每次刷新先清掉上一轮结果: 断开后若保留旧包信息, 后续刷写会拿到与当前设备无关的包。
            _dev = null; _fw = _ui = null; _fwErr = _uiErr = "";
            _facts.Items.Clear();
            // 连接状态只取一次: 读数途中若掉线, 本行仍如实反映"当时已连接"，
            // 不会出现"未连接"下面却列着设备信息。
            bool connected = _ble.Connected;
            _dev = connected ? await _ble.ReadDeviceInfoParsedAsync(ct) : null;
            AddRow("连接", connected ? "已连接" : "未连接（请先在主界面连接）", "");
            // 用局部变量承接: 字段可能被别的路径改写, 也让下面两个 lambda 捕获到已判空的值。
            var dev = _dev;
            if (dev == null) { AddRow("提示", "读不到设备信息，无法核对机型与查包", ""); return; }
            AddRow("机型/平台", $"{dev.BleName} / {dev.Platform}", dev.Prototype);
            AddRow("固件标识", dev.FirmwareFlag, "");
            AddRow("固件版本", dev.FirmwareVersion, "");

            _fw = await GuardUiOrFw(isUi: false,
                () => _api.GetFirmwareAsync(dev.BleName, dev.FirmwareFlag, "0", dev.BleAddress, ct));
            AddRow("官方固件", Describe(_fw, _fwErr), LocalState(_fw));

            // UI 包按固件版本精确匹配: 这里必须传完整版本串, 传 "0" 会得到空数组
            _ui = await GuardUiOrFw(isUi: true,
                () => _api.GetUiPackAsync(dev.BleName, dev.FirmwareFlag, dev.FirmwareVersion, ct));
            AddRow("官方 UI 包", Describe(_ui, _uiErr), LocalState(_ui));
            TryLog($"维护面板已刷新: fw={_fw?.Version ?? "-"} ui={_ui?.Version ?? "-"}");
        }
        finally { _refreshing = false; }
    }

    // "查询失败"与"服务器没有包"是两件事, 必须分得开: 前者显示原因, 后者显示"无匹配包"。
    // internal 是为了让 MaintenanceSelfTest 能离线断言这条二分不变式。
    internal static string Describe(PackageInfo? info, string err) => err != "" ? "查询失败: " + err
        : info == null ? "无匹配包" : $"{info.Version}  {info.FileSize:N0} 字节";

    /// 用显式的 isUi 参数分流错误落在哪个字段; 不要用委托 ToString() 之类的字符串嗅探来判断来源。
    /// 只有"没有包"(null 且无错误文案)才允许走到 Describe 的"无匹配包"分支。
    private async Task<PackageInfo?> GuardUiOrFw(bool isUi, Func<Task<PackageInfo?>> f)
    {
        try { return await f(); }
        catch (OperationCanceledException) { throw; }   // 调用方取消: 原样上抛, 不冒充"查询失败"
        catch (Exception ex)
        {
            // 接口层契约上网络/HTTP/响应结构错误都已转成 ApiException; 读响应体等边角仍可能
            // 漏出别的异常类型 —— 同样只算"这一列查询失败", 不能让整个面板的刷新一起作废。
            var msg = ExtraPackageApi.DescribeError(ex);
            if (isUi) _uiErr = msg; else _fwErr = msg;
            TryLog("接口查询失败: " + msg);
            return null;
        }
    }

    string LocalState(PackageInfo? info)
    {
        if (info == null) return "";
        var p = Path.Combine(_firmwareDir, info.FileName);
        return File.Exists(p) && new FileInfo(p).Length == info.FileSize ? "本地已有" : "本地无";
    }

    void AddRow(string k, string a, string b) =>
        _facts.Items.Add(new ListViewItem(new[] { k, a, b }));

    /// 重连核实读到的设备信息回写: _dev 与表格的设备行都要跟着变, 不能停在刷写前的快照。
    /// 只改"设备侧"那一列, 不重查服务器 —— 那要用户显式点「刷新」(避免刷完自动发一次网络请求)。
    private void UpdateDeviceRow(BleDeviceInfo dev)
    {
        _dev = dev;
        foreach (ListViewItem item in _facts.Items)
        {
            switch (item.Text)
            {
                case "连接": item.SubItems[1].Text = "已连接"; break;
                case "机型/平台": item.SubItems[1].Text = $"{dev.BleName} / {dev.Platform}"; break;
                case "固件标识": item.SubItems[1].Text = dev.FirmwareFlag; break;
                case "固件版本": item.SubItems[1].Text = dev.FirmwareVersion; break;
            }
        }
    }

    /// 固件刷写后面板里这份 UI 包信息已失效(UI 包按固件版本精确匹配)。
    /// 表格里必须写明原因, 不能继续展示旧包的名字与大小。
    private void MarkUiStale()
    {
        foreach (ListViewItem item in _facts.Items)
        {
            if (item.Text != "官方 UI 包") continue;
            item.SubItems[1].Text = "（已失效）";
            item.SubItems[2].Text = "固件已变，请刷新重查 UI 包";
            return;
        }
    }

    public string? FirmwarePath => _fw == null ? null : Path.Combine(_firmwareDir, _fw.FileName);
    public string? UiPath => _ui == null ? null : Path.Combine(_firmwareDir, _ui.FileName);
    public PackageInfo? UiInfo => _ui;
    public PackageInfo? FirmwareInfo => _fw;
    // 语义: 非空 = 该列查询失败(文案即原因); 空 + 对应 Info 为 null = 服务器没有包。
    // 只读暴露给 T8: 仅凭 FirmwarePath/UiPath 同为 null 分不清这两件事, 不该让调用方去解析表格文本。
    public string FirmwareError => _fwErr;
    public string UiError => _uiErr;
    public BleDeviceInfo? Device => _dev;
    public ExtraPackageApi Api => _api;
    public void AppendLog(string s) => TryLog(s);

    /// 日志委托来自 MainForm: 主窗口已关闭时它的 BeginInvoke 会抛。
    /// 面板的异常处理路径本身就在报错, 不许再因为写日志炸第二次。
    void TryLog(string s) { try { _log(s); } catch { } }

    // ---------------- 绑定 / 解绑 ----------------

    /// 官方"绑定"在 UI 层只有一帧: IDENTITY(0x0301)/UPDATE + 单字节 0x10, 随后刷新界面。
    /// 该固件对任意 key 都回空 ACK, 所以这里只记录应答, 绝不据此宣称"绑定成功"。
    private async Task BindAsync()
    {
        // 本面板的刷写在跑, 或主窗口正在推表盘/刷写: 两路写同一条 GATT 会互相破坏。
        if (_flashBusy || _cts != null || _ble.IsStreaming)
        {
            MessageBox.Show(this, "正在刷写/已有文件流在进行中，先等它结束再发绑定帧（两路写同一条 GATT 会互相破坏）。", "绑定");
            return;
        }
        if (!_ble.Connected) { MessageBox.Show(this, "请先在主界面连接手表。"); return; }
        var rep = await _ble.BindAsync();
        var msg = rep.Payload.Length == 0
            ? "手表回了空 ACK —— 这不证明绑定成功（该固件对任意 key 都回空 ACK）。"
            : $"手表应答 {Convert.ToHexString(rep.Payload)}（仍不构成成功证据）。";
        AppendLog("绑定: " + msg);
        if (IsDisposed || !IsHandleCreated) return;
        MessageBox.Show(this,
            msg + "\n\n真正的身份协商(IDENTITY/CREATE + 随机 int32，需在手表上点确认)本项目有意不实现：\n" +
            "手表一旦存下手机身份，现在这条 FF FF FF FF 匿名会话是否还能用没有任何证据。",
            "绑定帧已发出", MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    /// 官方 unbind **不给手表发任何帧**: 手机侧 removeBond + 清 identity 缓存 + 断连。
    /// Windows 上等价的只有"取消系统配对"; 找不到就如实说无需解绑, 不许编一个成功出来。
    /// 解绑对象必须优先取 _ble.CurrentMac: _dev.BleAddress 只是刷新时的快照,
    /// 面板是非模态的, 主窗口完全可能已经换连另一块表。
    private async Task UnbindAsync()
    {
        // 解绑会断连: 任何在跑的文件流(本面板刷写或主窗口推送)都会因此留下半写状态。
        if (_flashBusy || _cts != null || _ble.IsStreaming)
        {
            MessageBox.Show(this, "正在刷写/已有文件流在进行中，此时断开会留下半写状态，先等它结束。", "解绑");
            return;
        }
        var mac = _ble.CurrentMac ?? _dev?.BleAddress;
        if (string.IsNullOrWhiteSpace(mac))
        {
            MessageBox.Show(this, "先连接手表，或在面板刷新出设备信息（需要 MAC 才能在系统配对列表里找到这台表）。", "解绑");
            return;
        }
        // 本机实测这台表确实已配对, 所以这个确认不是摆设; 默认按钮是"取消"(下一步就动系统配对)。
        if (MessageBox.Show(this,
                $"将取消设备 {mac} 在 Windows 上的配对（官方 unbind 也不向手表发帧），继续？",
                "确认解绑", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
                MessageBoxDefaultButton.Button2) != DialogResult.OK)
        {
            AppendLog("解绑: 已取消（未改动系统配对）");
            return;
        }

        var r = await WindowsPairing.TryUnpairAsync(mac);
        var text = r.Status switch
        {
            "NotFound" => $"系统配对列表里没有 {mac} —— 无需解绑（本机从未配对过这台表）。",
            "AlreadyUnpaired" => $"该设备本就未配对（{r.Counts}）—— 无需解绑。",
            "Unpaired" when r.Failed == 0 => $"已取消系统配对（{r.Counts}）：{r.Id}",
            // 部分成功: 至少解掉一条(通常 BLE 那条已断), 但还有失败项, 必须点明需要手动删。
            "Unpaired" => $"部分成功（{r.Counts}）：{r.Id}\n失败项请到「设置 → 蓝牙」手动删除。",
            "Failed" => $"取消配对失败（{r.Counts}）：{r.Id} —— 请到「设置 → 蓝牙」手动删除。",
            _ => $"取消配对返回 {r.Status}（{r.Counts}，id={r.Id}）",
        };
        AppendLog("解绑: " + text);

        // 只有真正解绑了(哪怕部分)才断连+清设备信息: 官方 unbind 同样是"清缓存 + 关连接 + 不发帧"。
        // NotFound / AlreadyUnpaired 时系统配对状态没变, 面板保持原样(不清 _dev, 不丢已读到的信息)。
        if (r.Unpaired > 0)
        {
            _ble.Disconnect();
            _dev = null; _fw = _ui = null; _fwErr = _uiErr = "";
            _facts.Items.Clear();
            AppendLog("已断开并清除本次设备信息（对齐官方 unbind: 清缓存 + 关连接，不发帧给手表）。");
            await RefreshSafely();
        }
        if (IsDisposed || !IsHandleCreated) return;
        // 无需解绑与全成功都用 Information; 只有失败/部分成功才用 Warning。
        bool info = r.Status is "NotFound" or "AlreadyUnpaired" || (r.Unpaired > 0 && r.Failed == 0);
        MessageBox.Show(this, text, "解绑", MessageBoxButtons.OK,
            info ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    // ---------------- 刷写动作 ----------------

    /// 刷写/下载进行中禁用所有动作按钮, 防并发写同一条 GATT 特征。
    /// 绑定/解绑也在内: 刷写中发绑定帧会与流交错, 解绑断连更会留下半写状态。
    /// 中止按钮不在这里管: 它由 FlashAsync 自己开关。
    private void SetButtons(bool enabled)
    {
        _btnRefresh.Enabled = _btnDlFw.Enabled = _btnFlashFw.Enabled = _btnDlUi.Enabled = _btnFlashUi.Enabled = enabled;
        _btnBind.Enabled = _btnUnbind.Enabled = enabled;
    }

    /// GUI 的 async 事件里异常逃逸会崩进程, 所有按钮回调统一走这个收口。
    private async Task GuardAsync(Func<Task> body)
    {
        try { await body(); }
        catch (OperationCanceledException) { AppendLog("操作已取消"); }
        catch (Exception ex)
        {
            AppendLog("操作失败: " + ex.Message);
            // 等待期间窗口可能已被关闭: 对已释放窗体弹框会再抛一次。
            if (!IsDisposed && IsHandleCreated) MessageBox.Show(this, ex.Message, "失败");
        }
    }

    /// 下载走 _apiDownload(无超时): 查询用的 30 秒超时会切断 11,781,119 字节（约 11.2 MiB）的 UI 包。
    /// 下载期间同样禁按钮 —— 两个下载并发会往同一个 .part 里互相写。
    private async Task DownloadAsync(PackageInfo? info, string label)
    {
        if (info == null) { MessageBox.Show(this, "先点刷新/查询, 拿到包信息。"); return; }
        AppendLog($"开始下载{label}: {info.FileName}（{info.FileSize:N0} 字节）");
        var p = new Progress<long>(n =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            _lblPct.Text = $"下载{label} {n / 1024.0 / 1024.0:F1} MB";
        });
        SetButtons(false);
        // 约 11.2 MiB 在慢网下要 20 分钟以上: 必须给一个令牌, 让关面板能打断在途下载,
        // 而不是让续体带着已释放的窗体继续跑(Dispose 里释放 _httpDownload 只覆盖连接层)。
        using var cts = new CancellationTokenSource();
        void OnDisposed(object? s, EventArgs e) { try { cts.Cancel(); } catch (ObjectDisposedException) { } }
        Disposed += OnDisposed;
        try
        {
            var path = await _apiDownload.DownloadAsync(info, _firmwareDir, p, cts.Token);
            AppendLog($"{label}已就位: {path}");
            // 下载期间窗口可能已被关闭: 对已释放窗体写控件同样要挡。
            if (!IsDisposed) _lblPct.Text = $"{label}已就位";
        }
        finally
        {
            Disposed -= OnDisposed;
            if (!IsDisposed) SetButtons(true);
        }
    }

    /// 官方对 UI 修复的原文提示就是"设备运行正常请勿使用"，所以这里用键入 YES 而不是 OK。
    /// MessageBox 给不了输入框, 只能自己搭一个: 输入框内容(去空格、忽略大小写)严格等于 YES 才放行。
    private bool ConfirmFlash(string title, string details)
    {
        using var f = new Form
        {
            Text = title, FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false,
            MinimizeBox = false, StartPosition = FormStartPosition.CenterParent, Width = 540, Height = 300,
        };
        var lbl = new Label { Text = details, Dock = DockStyle.Fill, Padding = new Padding(12), AutoSize = false };
        var box = new TextBox { Dock = DockStyle.Top, Width = 220, PlaceholderText = "输入 YES" };
        var ok = new Button { Text = "开始刷写", DialogResult = DialogResult.OK, Enabled = false };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel };
        box.TextChanged += (_, _) => ok.Enabled = box.Text.Trim().ToUpperInvariant() == "YES";
        var panel = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft };
        panel.Controls.Add(ok); panel.Controls.Add(cancel);
        f.Controls.Add(lbl); f.Controls.Add(panel); f.Controls.Add(box);
        f.AcceptButton = ok;
        f.CancelButton = cancel;   // 没输入 YES 时 Esc 也能退出, 不让人卡在对话框里
        return f.ShowDialog(this) == DialogResult.OK;
    }

    /// 刷写入口: 只做"同步置位的重入守卫", 真正的流程在 FlashCoreAsync。
    /// ★ 守卫必须写在第一个 await 之前: 第一次 DEVICE_INFO 复读要等最多 5 秒, 这期间 _cts 还是 null
    /// (要到键入 YES 之后才赋值), 双击会让第二副本进来并发读/并发写同一条 GATT, 最后弹框叠在确认框上。
    /// 用独立的 _flashBusy 而不是只看 _cts, 就是为了覆盖这段"已进流程但还没开始刷"的窗口。
    private async Task FlashAsync(bool isUi, CancellationToken externalCt)
    {
        if (_flashBusy || _cts != null) { AppendLog("已有刷写在进行中，忽略重复点击"); return; }
        _flashBusy = true;
        try { await FlashCoreAsync(isUi, externalCt); }
        finally { _flashBusy = false; }
    }

    /// 预检 → 键入 YES → 状态机(流式发送 + 重连核实)。中止只置位令牌, 不自己造中断信号。
    /// 本方法整体由按钮侧的 GuardAsync 收口: 这里任何 IO/对话框异常都不许从 async void 事件逃逸。
    private async Task FlashCoreAsync(bool isUi, CancellationToken externalCt)
    {
        var info = isUi ? _ui : _fw;
        if (info == null || _dev == null) { MessageBox.Show(this, "先刷新出包信息再刷写。"); return; }
        if (!_ble.Connected) { MessageBox.Show(this, "请先在主界面连接手表。"); return; }
        // 主窗口的推送/另一次刷写可能正占着文件流: SendStreamAsync 的单流门会抛,
        // 在这里先挡并说人话(自己的流还没开始, 不会把自己挡住)。
        if (_ble.IsStreaming)
        {
            MessageBox.Show(this, "已有文件流在进行中（主窗口推送表盘或另一次刷写），请等它结束或先中止后再刷。",
                "正在传输");
            return;
        }

        // ★ 预检前必须**复读**一次设备信息: _dev 只是刷新那一刻的快照。
        // 刷新之后换表/重连到另一块表时, 快照里的机型标识会让 Preflight 形同虚设,
        // ReconnectStableAsync 也会拿旧地址连回旧表。核对与重连一律以现读到的为准。
        try { _dev = await _ble.ReadDeviceInfoParsedAsync(externalCt); }
        catch (OperationCanceledException) { throw; }   // 调用方取消: 原样上抛, 不冒充"读不到设备信息"
        catch (Exception ex)
        {
            MessageBox.Show(this, "读不到设备信息，无法核对机型。\n" + ex.Message, "无法刷写");
            return;
        }

        var path = Path.Combine(_firmwareDir, info.FileName);
        if (!File.Exists(path)) { MessageBox.Show(this, $"本地还没有包文件，先点「下载{info.FileName}」。"); return; }

        var bytes = File.ReadAllBytes(path);
        // 交叉校验: 本地文件与服务器记录的大小不符时一律不刷。
        // 32 字节的 "UI\0S09_V2\0" 偏偏能过 CheckUiPack 与机型门, 拿它当整包写会把分区冲成垃圾。
        if (bytes.Length != info.FileSize)
        {
            MessageBox.Show(this,
                $"本地包与服务器记录大小不符（本地 {bytes.Length:N0} 字节 / 期望 {info.FileSize:N0} 字节），请重新下载。",
                "包大小不符");
            return;
        }
        string hint;
        if (isUi)
        {
            // 机型 × 设备标识的核对在 Preflight 里(CheckUiPack 的 Ok 只代表头两字节是 "UI");
            // 读不到设备信息时 Preflight 一律不放行。
            var chk = PackageFormat.CheckUiPack(bytes[..Math.Min(64, bytes.Length)], bytes.Length);
            var pre = FlashWorkflow.Preflight(chk, _dev, true);
            if (!pre.Ok) { MessageBox.Show(this, pre.Error, "预检未通过"); return; }
            hint = $"将把官方 UI 资源包整包重发到设备。\n包: {info.FileName}\n" +
                   $"版本: {info.Version} 大小: {bytes.Length:N0} 字节\n" +
                   $"设备当前版本: {_dev.FirmwareVersion}\n" +
                   $"预计耗时: {pre.EstDurationHint}\n" +
                   "设备信息读不回 UI 版本，判据只到『收满 + 重连稳定』。\n官方提示: 设备运行正常请勿使用本功能。";
        }
        else
        {
            // tail 必须是**文件末 64 字节**: 传错位置等于没校验尾部 JLUFW。
            var chk = PackageFormat.CheckUfw(bytes[..Math.Min(16, bytes.Length)],
                bytes[Math.Max(0, bytes.Length - 64)..], bytes.Length);
            if (!chk.Ok) { MessageBox.Show(this, chk.Error, "预检未通过"); return; }
            hint = $"将刷写官方固件包。\n包: {info.FileName}\n版本: {info.Version} 大小: {bytes.Length:N0} 字节\n" +
                   $"设备当前: {_dev.FirmwareVersion}\n" +
                   $"预计耗时: {FlashWorkflow.Estimate(bytes.Length)}\n";
        }
        if (!ConfirmFlash(isUi ? "UI 修复" : "固件刷写", hint + "\n确认请输入 YES")) return;

        byte cmd = isUi ? WatchBleClient.KeyUiFileCmd : WatchBleClient.KeyOtaFileCmd;
        byte key = isUi ? WatchBleClient.KeyUiFileKey : WatchBleClient.KeyOtaFileKey;
        string label = isUi ? "UI 包" : "固件";
        // 存字段而不是局部变量: ReconnectStableAsync 也要用它做核实。
        // 取不到标记时必须喊出来, 否则固件刷写的"已核实"会是假的(空串=稳定即通过)。
        _expectToken = isUi ? "" : FlashWorkflow.ExpectTokenFromName(info.FileName);
        if (!isUi && _expectToken == "") AppendLog("警告: 包名里取不到版本标记, 刷完无法核实固件版本");

        var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
        // 90 分钟上限: 11,781,119 字节（约 11.2 MiB）/ 4-9 KB/s 的慢端约 48 分钟, 留一倍余量;
        // 到点走的是取消路径(Aborted), 不会伪装成成功。
        cts.CancelAfter(TimeSpan.FromMinutes(FlashWorkflow.DefaultTimeoutMinutes));
        _cts = cts;
        // ★ 刷写期间禁用 Owner(主窗口): 面板是非模态的(Show(this)), 主窗口「推送表盘」只判
        // MainForm._connected, 与 _ble.Connected 是两套状态, 挡不住刷写期间的并发操作 ——
        // 两路流交错写同一条 GATT 特征会互相破坏, 或把本刷写静默打断。
        // 中止键在本窗口, 不受 Owner 禁用影响, 保持可用。
        var owner = Owner;
        if (owner != null)
        {
            try { owner.Enabled = false; } catch (ObjectDisposedException) { }
        }
        AppendLog(owner != null
            ? "刷写期间主窗口已禁用，避免并发写同一条 GATT"
            : "刷写期间主窗口未禁用（面板没有 Owner），请勿在主窗口发起推送");
        _btnAbort.Enabled = true;
        SetButtons(false);
        _bar.Value = 0;
        _lblPct.Text = "准备中…";
        var progress = new Progress<(uint Done, uint Total)>(p =>
        {
            if (IsDisposed || !IsHandleCreated) return;
            _bar.Value = p.Total == 0 ? 0 : (int)(p.Done * 1000L / p.Total);
            _lblPct.Text = $"{p.Done * 100.0 / Math.Max(1, p.Total):F1}%（{p.Done:N0}/{p.Total:N0}）";
        });
        var wf = new FlashWorkflow
        {
            StreamCore = (prg, ct) => _ble.SendStreamAsync(cmd, key, bytes, 0, label, prg, ct),
            ReconnectStable = async ct => await ReconnectStableAsync(ct),
            ExpectVersionToken = _expectToken,
            // Done 文案按包类型分支: 固件缺版本标记时 token 也是空串, 不能靠它推断包类型。
            IsUiPack = isUi,
            Log = AppendLog,
        };
        FlashResult r;
        try { r = await wf.RunAsync(progress, cts.Token); }
        finally
        {
            // 无论状态机怎么结束(含意外异常), 都必须把界面恢复成可操作,
            // 否则面板会停在全禁用状态, 只能关掉重开。
            _cts = null;
            cts.Dispose();
            _btnAbort.Enabled = false;
            SetButtons(true);
            // 恢复主窗口: Owner 可能已被释放(主窗口关闭会连带关闭本面板), 恢复失败不许再抛。
            if (owner != null)
            {
                try { if (!owner.IsDisposed) owner.Enabled = true; }
                catch (ObjectDisposedException) { }
            }
        }
        AppendLog($"[{r.Phase}] {r.Message}");
        // UI 包按固件版本精确匹配: 固件刷写流程一跑, 面板里这份 _ui 就只对应旧版本了。
        // 置 null 挡住再次刷写, 同时把表格里的旧包替换成原因 —— 否则界面还在展示无关的旧包。
        if (!isUi)
        {
            _ui = null; _uiErr = "";
            MarkUiStale();
            AppendLog("固件已变，请刷新重查 UI 包");
        }
        // 结果对话框标题用中文: 英文枚举名直接摆到标题上对使用者没有意义。
        string title = r.Phase switch
        {
            FlashPhase.Done => "完成",
            FlashPhase.Failed => "失败",
            FlashPhase.Aborted => "已中止",
            _ => r.Phase.ToString(),
        };
        if (!IsDisposed && IsHandleCreated)
        {
            _lblPct.Text = title;
            MessageBox.Show(this, r.Message, title, MessageBoxButtons.OK,
                r.Phase == FlashPhase.Done ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
        }
    }

    /// 断开 → 等待落盘 → 重连并观察稳定 → 回读设备信息核对版本。
    /// 与 Python --wait/--settle/--tries 对齐的默认值。
    /// ★ 取消必须原样上抛(放在第一个 catch), 否则"收满后被取消"会被状态机判成核实失败。
    private async Task<bool> ReconnectStableAsync(CancellationToken ct)
    {
        const double waitSeconds = 12, settleSeconds = 25;
        const int tries = 10;
        var dev0 = _dev;
        if (dev0 == null) return false;   // FlashAsync 已挡过; 这里返回 false 比抛异常噪声小
        _ble.Disconnect();
        AppendLog($"等待 {waitSeconds:F0}s 让手表落盘/重启…");
        await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
        for (int i = 1; i <= tries; i++)
        {
            try
            {
                await _ble.ConnectAsync(dev0.BleAddress, ct);
                var start = DateTime.UtcNow;
                while ((DateTime.UtcNow - start).TotalSeconds < settleSeconds)
                {
                    if (!_ble.Connected) throw new IOException("连接已断");
                    await Task.Delay(1000, ct);
                }
                var dev = await _ble.ReadDeviceInfoParsedAsync(ct);
                AppendLog($"重连稳定（第 {i} 次），版本: {dev.FirmwareVersion}");
                // 回写设备信息: _dev 与表格里的设备行不能停在刷写前的快照上
                // (固件版本尤其重要, 它是本次刷写最直接的旁证)。
                UpdateDeviceRow(dev);
                // 固件路径: 版本串里必须出现新版本的标记; token 为空(UI 包, 或固件包名取不到标记)
                // 只能判稳定 —— 状态机的 Done 文案会按 IsUiPack 自曝判据边界(未核对 / 版本读不回来)。
                if (_expectToken != "" && !dev.FirmwareVersion.Contains(_expectToken))
                {
                    AppendLog($"版本串不含 {_expectToken}，视为未核实");
                    return false;
                }
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                AppendLog($"第 {i} 次重连失败: {ex.Message}");
                try { _ble.Disconnect(); } catch { }
                // 退避等待期间的取消同样原样上抛(不吞在这里)。
                await Task.Delay(3000, ct);
            }
        }
        return false;
    }

    /// 刷写中关面板等于"中止 + 可能半写", 必须先问一句; 取消则不关(由 _cts 是否为 null 判定是否在刷写)。
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_cts != null)
        {
            var ans = MessageBox.Show(this,
                "正在刷写，关闭将中止且设备可能处于半写状态，确定关闭？", "确认关闭",
                MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (ans != DialogResult.OK) { e.Cancel = true; return; }
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // 关面板时若还在刷写: 先置位令牌让流退出(只在块边界/等应答时生效),
            // 否则流会带着一条已释放的窗体继续跑, 半写状态也没人看得到。
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            _cts?.Dispose();
            // 两条连接池各自释放: 面板反复开关不累积 socket。
            _http.Dispose();
            _httpDownload.Dispose();
        }
        base.Dispose(disposing);
    }
}
