using System.Drawing;
using System.Text;
using WatchFaceStudio.Ble;
using WatchFaceStudio.Codec;
using WatchFaceStudio.Model;
using WatchFaceStudio.Weather;

namespace WatchFaceStudio.Editor;

public sealed class MainForm : Form
{
    private FaceDocument _doc;
    private string? _binPath;
    private WeatherNow? _weather;
    private bool _connected;
    private bool _connecting;   // 连接过程中内部会先 Disconnect(), 用来保住"连接中..."提示
    private bool _updatingUi;

    private readonly WatchBleClient _ble = new();
    private MaintenanceForm? _maint;   // 设备维护窗口：与主窗口共用 _ble，绝不另开连接
    private readonly CanvasControl _canvas = new();

    private readonly ListBox _layers = new();
    private readonly ListBox _slots = new();
    private readonly ComboBox _dialType = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly NumericUpDown _x = new(), _y = new(), _w = new(), _h = new();
    private readonly NumericUpDown _zero = new(), _gravity = new(), _ignoreBlack = new();
    private readonly Label _elemType = new() { AutoSize = true };
    private readonly TextBox _mac = new() { Text = "C0:08:B5:D8:7C:4C", Width = 180 };
    private readonly ListBox _devices = new();
    private readonly Button _btnScan = new() { Text = "扫描", Width = 70 };
    private readonly Button _btnConnect = new() { Text = "连接", Width = 70 };
    private readonly Button _btnDisconnect = new() { Text = "断开", Width = 70, Enabled = false };
    private readonly Label _connStatus = new() { Text = "未连接", AutoSize = true, ForeColor = Color.DimGray };
    private readonly NumericUpDown _slot = new() { Minimum = 0, Maximum = 9, Value = 0 };
    private readonly Button _btnPush = new() { Text = "推送表盘到手表", Height = 34, Enabled = false };
    private readonly ProgressBar _progress = new() { Minimum = 0, Maximum = 1000 };
    private readonly TextBox _city = new() { Text = "深圳", Width = 120 };
    private readonly Button _btnFetchWeather = new() { Text = "获取天气", Width = 90 };
    private readonly Label _weatherLabel = new() { AutoSize = false, Height = 62, Text = "尚未获取天气" };
    private readonly Button _btnSyncWeather = new() { Text = "同步天气到手表", Height = 30, Enabled = false };
    private readonly Button _btnSyncTime = new() { Text = "同步日期时间", Height = 30, Enabled = false };
    // 菜单与工具栏上的同名入口: 只禁右侧按钮挡不住它们再点, 推送中并发写同一条 GATT 会互相破坏。
    private ToolStripMenuItem _menuPush = null!, _menuSyncTime = null!, _menuSyncWeather = null!;
    private ToolStripButton _toolPush = null!, _toolSyncTime = null!;
    // 推送/同步进行中标记: UpdateConnectionUi 会因掉线事件重刷按钮, 不能把进行中的操作悄悄放开。
    private bool _watchOpsBusy;
    private readonly RichTextBox _log = new() { ReadOnly = true, BackColor = Color.FromArgb(24, 24, 26), ForeColor = Color.Gainsboro, Font = new Font("Consolas", 9f) };
    private readonly Label _status = new() { AutoSize = true };
    private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
    private readonly ContextMenuStrip _layerMenu = new();
    private readonly ToolStripMenuItem _addLayerItem = new("+ 新增图层...");
    private readonly ToolStripMenuItem _deleteLayerItem = new("删除图层");
    private const string LayerDragFormat = "WatchFaceStudio.LayerIndex";
    private int _dragLayerIndex = -1;
    private Point _dragStartPoint;
    private readonly CheckBox _livePreview = new() { Text = "实时预览", Checked = true, AutoSize = true };

    public MainForm()
    {
        Text = "AM05_S09 表盘工作室 — 拖拽图片 / 数字·指针类型 / 蓝牙推送";
        StartPosition = FormStartPosition.CenterScreen;
        MinimumSize = new Size(1180, 720);
        Size = new Size(1400, 880);
        Font = new Font("Microsoft YaHei UI", 9f);

        _doc = TemplateFactory.CreateDigital(null);
        BuildUi();
        _ble.Log += AppendLog;
        // 连接状态以 BLE 客户端为准: 维护面板解绑只调 _ble.Disconnect(), 主窗口必须跟着刷新。
        _ble.ConnectedChanged += OnBleConnectedChanged;
        _tick.Tick += (_, _) => { if (_livePreview.Checked) _canvas.RefreshPreview(); else UpdateStatus(); };
        _tick.Start();
        FormClosing += (_, _) =>
        {
            _tick.Stop();
            try { _ble.Dispose(); } catch { }
            try { _doc.Dispose(); } catch { }
        };
        RefreshLayers(2);
        UpdateConnectionUi();
        AppendLog("就绪。可将 PNG/JPG 拖到画布或图层上替换图片；拖动元素可改位置。");
    }

    // ---------------- UI ----------------

    private void BuildUi()
    {
        var menu = new MenuStrip();
        var file = new ToolStripMenuItem("文件");
        file.DropDownItems.Add("新建数字表盘", null, (_, _) => NewDial(DialType.Digital));
        file.DropDownItems.Add("新建指针表盘", null, (_, _) => NewDial(DialType.Analog));
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("打开表盘 bin...", null, (_, _) => OpenBin());
        file.DropDownItems.Add("保存表盘 bin...", null, (_, _) => SaveBin());
        file.DropDownItems.Add(new ToolStripSeparator());
        file.DropDownItems.Add("退出", null, (_, _) => Close());
        var dial = new ToolStripMenuItem("表盘");
        dial.DropDownItems.Add("重新生成 280×280 预览图", null, (_, _) => { _doc.UpdatePreview(); RefreshLayers(); _canvas.Invalidate(); AppendLog("预览图已重新生成"); });
        dial.DropDownItems.Add("打包并查看大小", null, (_, _) => ShowPackedSize());
        var watch = new ToolStripMenuItem("手表");
        watch.DropDownItems.Add("扫描设备", null, async (_, _) => await ScanAsync());
        watch.DropDownItems.Add("连接", null, async (_, _) => await ConnectAsync());
        watch.DropDownItems.Add("断开", null, (_, _) => Disconnect());
        // 三个"手表操作"入口留字段引用: 推送/同步期间要连同工具栏按钮一起禁用。
        _menuPush = new ToolStripMenuItem("推送表盘", null, async (_, _) => await PushAsync());
        _menuSyncTime = new ToolStripMenuItem("同步日期时间", null, async (_, _) => await SyncTimeAsync());
        _menuSyncWeather = new ToolStripMenuItem("同步天气", null, async (_, _) => await SyncWeatherAsync());
        watch.DropDownItems.Add(_menuPush);
        watch.DropDownItems.Add(_menuSyncTime);
        watch.DropDownItems.Add(_menuSyncWeather);
        watch.DropDownItems.Add("设备维护（固件/UI 修复、绑定/解绑）", null, (_, _) => OpenMaintenance());
        var help = new ToolStripMenuItem("帮助");
        help.DropDownItems.Add("编解码自检（选择 bin）", null, (_, _) => SelfTest());
        help.DropDownItems.Add("关于", null, (_, _) => MessageBox.Show(this,
            "AM05_S09 表盘工作室\n\n表盘 bin 格式与 BLE 协议来自本项目逆向结论。\n数字型/指针型模板可直接推送，支持时间与天气同步。",
            "关于", MessageBoxButtons.OK, MessageBoxIcon.Information));
        menu.Items.Add(file);
        menu.Items.Add(dial);
        menu.Items.Add(watch);
        menu.Items.Add(help);

        var tool = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4) };
        tool.Items.Add(new ToolStripButton("新建数字", null, (_, _) => NewDial(DialType.Digital)));
        tool.Items.Add(new ToolStripButton("新建指针", null, (_, _) => NewDial(DialType.Analog)));
        tool.Items.Add(new ToolStripButton("打开 bin", null, (_, _) => OpenBin()));
        tool.Items.Add(new ToolStripButton("保存 bin", null, (_, _) => SaveBin()));
        tool.Items.Add(new ToolStripSeparator());
        tool.Items.Add(new ToolStripButton("重新生成预览", null, (_, _) => { _doc.UpdatePreview(); RefreshLayers(); _canvas.Invalidate(); }));
        tool.Items.Add(new ToolStripSeparator());
        _toolPush = new ToolStripButton("推送表盘", null, async (_, _) => await PushAsync());
        _toolSyncTime = new ToolStripButton("同步时间", null, async (_, _) => await SyncTimeAsync());
        tool.Items.Add(_toolPush);
        tool.Items.Add(_toolSyncTime);

        var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1, Padding = new Padding(6) };
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 300));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 390));

        root.Controls.Add(BuildLeftPanel(), 0, 0);
        _canvas.Dock = DockStyle.Fill;
        _canvas.Margin = new Padding(8, 4, 8, 4);
        _canvas.SelectionChanged += OnCanvasSelection;
        _canvas.DocumentChanged += () => { UpdatePropertiesFrom(_canvas.SelectedIndex); RefreshSelectedLayerText(); UpdateStatus(); };
        _canvas.FilesDropped += OnCanvasFilesDropped;
        root.Controls.Add(_canvas, 1, 0);
        root.Controls.Add(BuildRightPanel(), 2, 0);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 26, BackColor = SystemColors.ControlLight };
        _status.Dock = DockStyle.None;
        _status.Location = new Point(8, 5);
        bottom.Controls.Add(_status);

        Controls.Add(root);
        Controls.Add(bottom);
        Controls.Add(tool);
        Controls.Add(menu);
        MainMenuStrip = menu;
        _addLayerItem.Click += (_, _) => AddLayer();
        _deleteLayerItem.Click += (_, _) => DeleteSelectedLayer();
        _layerMenu.Items.Add(_addLayerItem);
        _layerMenu.Items.Add(new ToolStripSeparator());
        _layerMenu.Items.Add(_deleteLayerItem);
        UpdateStatus();
    }

    private Control BuildLeftPanel()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6, Padding = new Padding(0) };
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 286));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 22));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 110));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 36));

        t.Controls.Add(new Label { Text = "图层（拖图片替换 · 拖动排序 · 右键新增/删除 · 方向键微调）", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
        _layers.Dock = DockStyle.Fill;
        _layers.IntegralHeight = false;
        _layers.AllowDrop = true;
        _layers.SelectedIndexChanged += (_, _) => OnLayerSelected();
        _layers.MouseDown += OnLayerMouseDown;
        _layers.MouseMove += OnLayerMouseMove;
        _layers.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Delete) { DeleteSelectedLayer(); e.Handled = true; }
        };
        _layers.DragEnter += OnLayerDragEnter;
        _layers.DragOver += OnLayerDragOver;
        _layers.DragLeave += (_, _) => UpdateStatus();
        _layers.DragDrop += OnLayerDragDrop;
        t.Controls.Add(_layers, 0, 1);
        t.Controls.Add(BuildPropertiesGroup(), 0, 2);
        t.Controls.Add(new Label { Text = "图片槽位（数字 0-9 / 星期 / AM-PM）", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 3);
        _slots.Dock = DockStyle.Fill;
        _slots.IntegralHeight = false;
        _slots.SelectedIndexChanged += (_, _) => UpdateStatus();
        t.Controls.Add(_slots, 0, 4);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.LeftToRight, WrapContents = false };
        var import = new Button { Text = "导入图片...", Width = 110, Height = 28 };
        import.Click += (_, _) => ImportImages();
        var export = new Button { Text = "导出当前图片", Width = 110, Height = 28 };
        export.Click += (_, _) => ExportCurrentImage();
        buttons.Controls.Add(import);
        buttons.Controls.Add(export);
        t.Controls.Add(buttons, 0, 5);
        return t;
    }

    private Control BuildPropertiesGroup()
    {
        var g = new GroupBox { Text = "元素属性", Dock = DockStyle.Fill };
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 5, Padding = new Padding(6) };
        for (int i = 0; i < 4; i++) t.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 25));
        for (int i = 0; i < 5; i++) t.RowStyles.Add(new RowStyle(SizeType.Percent, 20));

        void AddNum(Control c, int col, int row, decimal min, decimal max)
        {
            ((NumericUpDown)c).Minimum = min; ((NumericUpDown)c).Maximum = max;
            ((NumericUpDown)c).ValueChanged += (_, _) => { };
            t.Controls.Add(c, col, row);
        }
        t.Controls.Add(new Label { Text = "X", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 0, 0);
        AddNum(_x, 0, 1, 0, 2000);
        t.Controls.Add(new Label { Text = "Y", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 1, 0);
        AddNum(_y, 1, 1, 0, 2000);
        t.Controls.Add(new Label { Text = "宽", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 2, 0);
        AddNum(_w, 2, 1, 1, 1024);
        t.Controls.Add(new Label { Text = "高", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 3, 0);
        AddNum(_h, 3, 1, 1, 1024);

        t.Controls.Add(new Label { Text = "类型", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 0, 2);
        _elemType.Dock = DockStyle.Fill;
        t.Controls.Add(_elemType, 1, 2);
        t.SetColumnSpan(_elemType, 3);
        t.Controls.Add(new Label { Text = "gravity", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 0, 3);
        AddNum(_gravity, 0, 4, 0, 255);
        t.Controls.Add(new Label { Text = "忽略黑", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 1, 3);
        AddNum(_ignoreBlack, 1, 4, 0, 255);
        t.Controls.Add(new Label { Text = "zero", TextAlign = ContentAlignment.MiddleCenter, Dock = DockStyle.Fill }, 2, 3);
        AddNum(_zero, 2, 4, 0, 65535);
        var apply = new Button { Text = "应用", Dock = DockStyle.Fill };
        apply.Click += (_, _) => ApplyProperties();
        t.Controls.Add(apply, 3, 4);

        var settings = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 2, Margin = new Padding(0) };
        for (int i = 0; i < 3; i++) settings.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 34));
        settings.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
        settings.RowStyles.Add(new RowStyle(SizeType.Percent, 50));

        var typeFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
        typeFlow.Controls.Add(new Label { Text = "类型", AutoSize = true, Margin = new Padding(0, 5, 2, 0) });
        _dialType.Items.AddRange(new object[] { "数字型", "指针型" });
        _dialType.Width = 72;
        _dialType.Margin = new Padding(0, 2, 0, 0);
        _dialType.SelectedIndexChanged += (_, _) => OnDialTypeChanged();
        typeFlow.Controls.Add(_dialType);
        settings.Controls.Add(typeFlow, 0, 0);

        var fit = new Button { Text = "原图尺寸", Dock = DockStyle.Fill, Margin = new Padding(2) };
        fit.Click += (_, _) => FitToImage();
        settings.Controls.Add(fit, 1, 0);
        _livePreview.Text = "实时";
        _livePreview.Dock = DockStyle.Fill;
        _livePreview.Margin = new Padding(2, 8, 2, 2);
        settings.Controls.Add(_livePreview, 2, 0);

        var pivot = new Button { Text = "支点居中", Dock = DockStyle.Fill, Margin = new Padding(2) };
        pivot.Click += (_, _) =>
        {
            if (SelectedElement is not { IsPointer: true } el) return;
            el.CenterPivot();
            RefreshLayers(_layers.SelectedIndex);
            AppendLog($"指针支点已居中（zero=0x{el.Zero:X4}）");
        };
        settings.Controls.Add(pivot, 0, 1);
        var pivotBottom = new Button { Text = "支点底部", Dock = DockStyle.Fill, Margin = new Padding(2) };
        pivotBottom.Click += (_, _) =>
        {
            if (SelectedElement is not { IsPointer: true } el) return;
            el.Zero = (ushort)(((el.W / 2) & 0xFF) << 8 | Math.Min(12, el.H / 4));
            RefreshLayers(_layers.SelectedIndex);
            AppendLog($"指针支点已设到底部（zero=0x{el.Zero:X4}）");
        };
        settings.Controls.Add(pivotBottom, 1, 1);
        var preview = new Button { Text = "生成预览", Dock = DockStyle.Fill, Margin = new Padding(2) };
        preview.Click += (_, _) => { _doc.UpdatePreview(); RefreshLayers(); _canvas.Invalidate(); };
        settings.Controls.Add(preview, 2, 1);

        var host = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2 };
        host.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        host.RowStyles.Add(new RowStyle(SizeType.Absolute, 64));
        host.Controls.Add(t, 0, 0);
        host.Controls.Add(settings, 0, 1);
        g.Controls.Add(host);
        return g;
    }

    private Control BuildRightPanel()
    {
        var t = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 240));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 150));
        t.RowStyles.Add(new RowStyle(SizeType.Absolute, 170));
        t.RowStyles.Add(new RowStyle(SizeType.Percent, 100));

        var watch = new GroupBox { Text = "手表连接（需要先关闭手机蓝牙）", Dock = DockStyle.Fill };
        var wt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 5, Padding = new Padding(6) };
        wt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        wt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        wt.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        wt.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        wt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        wt.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        wt.RowStyles.Add(new RowStyle(SizeType.Absolute, 24));
        var macFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        macFlow.Controls.Add(new Label { Text = "MAC", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        _mac.Width = 150; macFlow.Controls.Add(_mac);
        wt.Controls.Add(macFlow, 0, 0);
        wt.SetColumnSpan(macFlow, 2);
        var btnFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        _btnScan.Click += async (_, _) => await ScanAsync();
        _btnConnect.Click += async (_, _) => await ConnectAsync();
        _btnDisconnect.Click += (_, _) => Disconnect();
        btnFlow.Controls.Add(_btnScan); btnFlow.Controls.Add(_btnConnect); btnFlow.Controls.Add(_btnDisconnect);
        wt.Controls.Add(btnFlow, 0, 1); wt.SetColumnSpan(btnFlow, 2);
        _devices.Dock = DockStyle.Fill; _devices.IntegralHeight = false;
        _devices.DoubleClick += (_, _) => { if (_devices.SelectedItem is string s) { var parts = s.Split("  "); if (parts.Length > 1) _mac.Text = parts[^1]; } };
        wt.Controls.Add(_devices, 0, 2); wt.SetColumnSpan(_devices, 2);
        var statusFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        statusFlow.Controls.Add(_connStatus);
        wt.Controls.Add(statusFlow, 0, 3); wt.SetColumnSpan(statusFlow, 2);
        var hint = new Label { Text = "提示：手表上若弹确认框，请点掉；开头几条 errcode 3/5 属正常。", Dock = DockStyle.Fill, ForeColor = Color.DimGray };
        wt.Controls.Add(hint, 0, 4); wt.SetColumnSpan(hint, 2);
        watch.Controls.Add(wt);
        t.Controls.Add(watch, 0, 0);

        var push = new GroupBox { Text = "表盘推送", Dock = DockStyle.Fill };
        var pt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(6) };
        pt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 35));
        pt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 65));
        pt.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        pt.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        pt.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
        var slotFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        slotFlow.Controls.Add(new Label { Text = "槽位", AutoSize = true, Margin = new Padding(3, 8, 3, 3) });
        slotFlow.Controls.Add(_slot);
        pt.Controls.Add(slotFlow, 0, 0); pt.SetColumnSpan(slotFlow, 2);
        _btnPush.Dock = DockStyle.Fill;
        _btnPush.Click += async (_, _) => await PushAsync();
        pt.Controls.Add(_btnPush, 0, 1); pt.SetColumnSpan(_btnPush, 2);
        _progress.Dock = DockStyle.Fill;
        pt.Controls.Add(_progress, 0, 2); pt.SetColumnSpan(_progress, 2);
        push.Controls.Add(pt);
        t.Controls.Add(push, 0, 1);

        var weather = new GroupBox { Text = "天气同步（Open-Meteo，无需 Key）", Dock = DockStyle.Fill };
        var wtt = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Padding = new Padding(6) };
        wtt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 45));
        wtt.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 55));
        wtt.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        wtt.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        wtt.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        var cityFlow = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        cityFlow.Controls.Add(_city);
        _btnFetchWeather.Height = 26;
        _btnFetchWeather.Click += async (_, _) => await FetchWeatherAsync();
        cityFlow.Controls.Add(_btnFetchWeather);
        wtt.Controls.Add(cityFlow, 0, 0); wtt.SetColumnSpan(cityFlow, 2);
        _weatherLabel.Dock = DockStyle.Fill;
        wtt.Controls.Add(_weatherLabel, 0, 1); wtt.SetColumnSpan(_weatherLabel, 2);
        _btnSyncWeather.Dock = DockStyle.Fill;
        _btnSyncWeather.Click += async (_, _) => await SyncWeatherAsync();
        _btnSyncTime.Dock = DockStyle.Fill;
        _btnSyncTime.Click += async (_, _) => await SyncTimeAsync();
        var syncFlow = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        syncFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        syncFlow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        syncFlow.Controls.Add(_btnSyncWeather, 0, 0);
        syncFlow.Controls.Add(_btnSyncTime, 1, 0);
        wtt.Controls.Add(syncFlow, 0, 2); wtt.SetColumnSpan(syncFlow, 2);
        weather.Controls.Add(wtt);
        t.Controls.Add(weather, 0, 2);

        var logGroup = new GroupBox { Text = "日志", Dock = DockStyle.Fill };
        _log.Dock = DockStyle.Fill;
        logGroup.Controls.Add(_log);
        t.Controls.Add(logGroup, 0, 3);
        return t;
    }

    // ---------------- 文档操作 ----------------

    private void NewDial(DialType type)
    {
        if (MessageBox.Show(this, "新建表盘会替换当前编辑内容，继续？", "新建", MessageBoxButtons.OKCancel,
                MessageBoxIcon.Question) != DialogResult.OK) return;
        var old = _doc;
        _doc = TemplateFactory.Create(type, old.Background?.Images.FirstOrDefault()?.Bitmap);
        old.Dispose();
        _binPath = null;
        RefreshLayers(2);
        AppendLog($"已新建{(type == DialType.Analog ? "指针型" : "数字型")}表盘");
    }

    private void OpenBin()
    {
        using var dlg = new OpenFileDialog { Filter = "表盘 bin|*.bin|所有文件|*.*" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            var old = _doc;
            _doc = FaceDocument.Load(dlg.FileName);
            old.Dispose();
            _binPath = dlg.FileName;
            RefreshLayers(2);
            _canvas.Document = _doc;
            AppendLog($"已打开 {Path.GetFileName(dlg.FileName)}：{_doc.Elements.Count} 个元素，" +
                      $"{_doc.Elements.Sum(e => e.Images.Count)} 张图片，类型 {(_doc.DialType == DialType.Analog ? "指针型" : "数字型")}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打开失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SaveBin()
    {
        using var dlg = new SaveFileDialog { Filter = "表盘 bin|*.bin", FileName = "my_watchface.bin" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            _doc.SaveBin(dlg.FileName);
            _binPath = dlg.FileName;
            AppendLog($"已保存 {dlg.FileName}（{new FileInfo(dlg.FileName).Length:N0} 字节）");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "保存失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ShowPackedSize()
    {
        try
        {
            var bytes = _doc.BuildBin();
            MessageBox.Show(this, $"打包成功：{bytes.Length:N0} 字节（{bytes.Length / 1024.0:F1} KB）\n" +
                                  "未修改的图片复用原始数据，只有替换过的图片才重新编码。",
                "打包", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "打包失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void OnDialTypeChanged()
    {
        if (_updatingUi || _doc == null) return;
        var target = _dialType.SelectedIndex == 1 ? DialType.Analog : DialType.Digital;
        if (target == _doc.DialType) return;
        if (MessageBox.Show(this, $"将当前表盘切换为{(target == DialType.Analog ? "指针型" : "数字型")}？\n" +
                                  "会按模板重建图层（保留背景图），自定义的图层图片会丢失。",
                "切换表盘类型", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK)
        {
            SetDialTypeCombo(_doc.DialType);
            return;
        }
        var old = _doc;
        _doc = TemplateFactory.Create(target, old.Background?.Images.FirstOrDefault()?.Bitmap);
        old.Dispose();
        RefreshLayers(2);
        AppendLog($"表盘类型已切换为{(target == DialType.Analog ? "指针型" : "数字型")}");
    }

    private void SetDialTypeCombo(DialType type)
    {
        _updatingUi = true;
        _dialType.SelectedIndex = type == DialType.Analog ? 1 : 0;
        _updatingUi = false;
    }

    // ---------------- 图层 / 属性 ----------------

    private FaceElement? SelectedElement =>
        _layers.SelectedIndex >= 0 && _layers.SelectedIndex < _doc.Elements.Count
            ? _doc.Elements[_layers.SelectedIndex] : null;

    private void RefreshLayers(int select = -1)
    {
        _updatingUi = true;
        int keep = select >= 0 ? select : _layers.SelectedIndex;
        _layers.Items.Clear();
        for (int i = 0; i < _doc.Elements.Count; i++)
            _layers.Items.Add(FormatLayer(i));
        _layers.SelectedIndex = keep >= 0 && keep < _layers.Items.Count ? keep : (_layers.Items.Count > 1 ? 1 : 0);
        _updatingUi = false;
        SetDialTypeCombo(_doc.DialType);
        OnLayerSelected();
        _canvas.Document = _doc;
        _canvas.SelectedIndex = _layers.SelectedIndex;
        UpdateStatus();
    }

    private string FormatLayer(int i)
    {
        var e = _doc.Elements[i];
        string geo = e.IsPointer ? $"支点 {e.X},{e.Y}" : $"@{e.X},{e.Y}";
        string lockText = i == 0 ? "  · 固定首层" : "";
        return $"{i:00} {e.TypeName}  {e.Count}张  {e.W}×{e.H} {geo}{lockText}";
    }

    private void RefreshSelectedLayerText()
    {
        int i = _layers.SelectedIndex;
        if (i < 0 || i >= _doc.Elements.Count || i >= _layers.Items.Count) return;
        string text = FormatLayer(i);
        if (!Equals(_layers.Items[i], text)) _layers.Items[i] = text;
    }

    private void OnLayerMouseDown(object? sender, MouseEventArgs e)
    {
        if (_doc == null) return;
        int idx = _layers.IndexFromPoint(e.Location);
        if (e.Button == MouseButtons.Left)
        {
            _dragLayerIndex = idx > 0 ? idx : -1;
            _dragStartPoint = e.Location;
            return;
        }
        if (e.Button != MouseButtons.Right) return;
        if (idx >= 0 && idx < _doc.Elements.Count) _layers.SelectedIndex = idx;
        bool canDelete = idx > 0;
        _deleteLayerItem.Enabled = canDelete;
        _deleteLayerItem.Text = idx == 0 ? "删除图层（首层不可删）" : "删除图层";
        _layerMenu.Show(_layers, e.Location);
    }

    private void OnLayerMouseMove(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left || _dragLayerIndex <= 0 || _doc == null) return;
        int dx = e.X - _dragStartPoint.X, dy = e.Y - _dragStartPoint.Y;
        var dragSize = SystemInformation.DragSize;
        if (Math.Abs(dx) < dragSize.Width && Math.Abs(dy) < dragSize.Height) return;
        int src = _dragLayerIndex;
        _dragLayerIndex = -1;
        var data = new DataObject();
        data.SetData(LayerDragFormat, src);
        _layers.DoDragDrop(data, DragDropEffects.Move);
        UpdateStatus();
    }

    private void OnLayerDragEnter(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(LayerDragFormat) == true) e.Effect = DragDropEffects.Move;
        else if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
        else e.Effect = DragDropEffects.None;
    }

    private void OnLayerDragOver(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetDataPresent(LayerDragFormat) == true)
        {
            e.Effect = DragDropEffects.Move;
            var srcObj = e.Data.GetData(LayerDragFormat);
            var overPt = _layers.PointToClient(new Point(e.X, e.Y));
            int target = _layers.IndexFromPoint(overPt);
            if (srcObj is int src && target >= 0)
                _status.Text = $"松开鼠标把图层 {src:00} 移动到 {target:00} 附近";
            return;
        }
        if (e.Data?.GetDataPresent(DataFormats.FileDrop) == true) e.Effect = DragDropEffects.Copy;
        else e.Effect = DragDropEffects.None;
    }

    private void ReorderLayer(int src, int x, int y)
    {
        if (_doc == null) return;
        int n = _doc.Elements.Count;
        if (src <= 0 || src >= n) return;
        // DragEventArgs 的 X/Y 是屏幕坐标，IndexFromPoint 需要客户区坐标
        var pt = _layers.PointToClient(new Point(x, y));
        int target = _layers.IndexFromPoint(pt);
        int dest;
        if (target < 0) dest = n - 1;
        else
        {
            var r = _layers.GetItemRectangle(target);
            bool after = pt.Y > r.Top + r.Height / 2;
            dest = target + (after ? 1 : 0);
            if (src < dest) dest--;
        }
        dest = Math.Clamp(dest, 1, n - 1);
        if (dest == src) return;
        if (!DocumentEditor.MoveElement(_doc, src, dest)) return;
        RefreshLayers(dest);
        _canvas.Invalidate();
        AppendLog($"图层 {src:00} 已移动到 {dest:00}");
    }

    private void AddLayer()
    {
        if (_doc == null) return;
        using var dlg = new AddLayerDialog();
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var info = dlg.SelectedType;
        var el = TemplateFactory.CreateElement(info, dlg.UseAlpha);
        int insert = _layers.SelectedIndex >= 0 ? _layers.SelectedIndex + 1 : _doc.Elements.Count;
        insert = Math.Clamp(insert, 1, _doc.Elements.Count);
        _doc.Elements.Insert(insert, el);
        RefreshLayers(insert);
        _canvas.Invalidate();
        AppendLog($"已新增图层 {insert:00} {el.TypeName}（{el.Count} 张，{el.W}×{el.H}）");
    }

    private void DeleteSelectedLayer()
    {
        if (_doc == null) return;
        int idx = _layers.SelectedIndex;
        if (idx < 0 || idx >= _doc.Elements.Count) return;
        if (idx == 0)
        {
            MessageBox.Show(this, "首层（预览/系统层）固定在第一位，不能删除。", "删除图层",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var el = _doc.Elements[idx];
        if (MessageBox.Show(this, $"删除图层 {idx:00} {el.TypeName}（{el.Count} 张图片）？\n此操作不可撤销。",
                "删除图层", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        if (!DocumentEditor.DeleteElement(_doc, idx)) return;
        int newSel = Math.Min(idx, _doc.Elements.Count - 1);
        RefreshLayers(newSel);
        _canvas.Invalidate();
        AppendLog($"已删除图层 {idx:00} {el.TypeName}");
    }

    private void OnLayerSelected()
    {
        var el = SelectedElement;
        if (el == null) return;
        UpdatePropertiesFrom(_layers.SelectedIndex);
        _updatingUi = true;
        _slots.Items.Clear();
        for (int i = 0; i < el.Images.Count; i++)
            _slots.Items.Add($"{i}: {el.Images[i].Bitmap.Width}×{el.Images[i].Bitmap.Height}");
        if (_slots.Items.Count > 0) _slots.SelectedIndex = 0;
        _updatingUi = false;
        _canvas.SelectedIndex = _layers.SelectedIndex;
    }

    private void OnCanvasSelection(int index)
    {
        if (index >= 0 && index < _layers.Items.Count && _layers.SelectedIndex != index)
        {
            _updatingUi = true;
            _layers.SelectedIndex = index;
            _updatingUi = false;
            OnLayerSelected();
        }
    }

    private void UpdatePropertiesFrom(int index)
    {
        if (index < 0 || index >= _doc.Elements.Count) return;
        var el = _doc.Elements[index];
        _updatingUi = true;
        _x.Value = Math.Clamp((int)el.X, 0, 2000);
        _y.Value = Math.Clamp((int)el.Y, 0, 2000);
        _w.Value = Math.Clamp((int)el.W, 1, 1024);
        _h.Value = Math.Clamp((int)el.H, 1, 1024);
        _zero.Value = el.Zero;
        _gravity.Value = el.Gravity;
        _ignoreBlack.Value = el.IgnoreBlack;
        _elemType.Text = $"0x{el.Type:X2} {el.TypeName}" +
            (el.IsPointer ? $"（支点 zero=0x{el.Zero:X4}: 左偏{el.PivotLeft}, 上偏{el.PivotTop}）" : "");
        _updatingUi = false;
    }

    private void ApplyProperties()
    {
        var el = SelectedElement;
        if (el == null) return;
        int nw = (int)_w.Value, nh = (int)_h.Value;
        el.X = (ushort)Math.Clamp((int)_x.Value, 0, 2000);
        el.Y = (ushort)Math.Clamp((int)_y.Value, 0, 2000);
        bool sizeChanged = nw != el.W || nh != el.H;
        if (sizeChanged)
        {
            foreach (var img in el.Images)
            {
                var resized = TemplateFactory.Resize(img.Bitmap, nw, nh);
                img.Bitmap.Dispose();
                img.Bitmap = resized;
                img.Modified = true;
                img.OriginalBlob = null;
            }
            el.W = (ushort)nw;
            el.H = (ushort)nh;
        }
        el.Zero = el.IsPointer && sizeChanged ? TemplateFactory.CenterZero(nw, nh) : (ushort)_zero.Value;
        el.Gravity = (byte)_gravity.Value;
        el.IgnoreBlack = (byte)_ignoreBlack.Value;
        RefreshLayers(_layers.SelectedIndex);
        AppendLog($"元素 {_layers.SelectedIndex:00} 属性已更新（{el.W}×{el.H} @ {el.X},{el.Y}）");
    }

    private void FitToImage()
    {
        var el = SelectedElement;
        if (el == null || el.Images.Count == 0) return;
        var img = el.Images[Math.Max(0, _slots.SelectedIndex)].Bitmap;
        _w.Value = img.Width;
        _h.Value = img.Height;
        ApplyProperties();
    }

    // ---------------- 图片拖放 ----------------

    private void OnCanvasFilesDropped(List<string> files, Point point)
    {
        int idx = _canvas.HitTestAt(point);
        if (idx < 0) idx = _layers.SelectedIndex;
        if (idx < 0) idx = _doc.Elements.FindIndex(e => e.BaseType == 0x02);
        if (idx < 0) return;
        _updatingUi = true;
        _layers.SelectedIndex = idx;
        _updatingUi = false;
        OnLayerSelected();
        ReplaceImages(_doc.Elements[idx], files);
    }

    private void OnLayerDragDrop(object? sender, DragEventArgs e)
    {
        if (e.Data?.GetData(LayerDragFormat) is int src)
        {
            ReorderLayer(src, e.X, e.Y);
            UpdateStatus();
            return;
        }
        if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        var filePt = _layers.PointToClient(new Point(e.X, e.Y));
        int idx = _layers.IndexFromPoint(filePt);
        if (idx < 0) idx = _layers.SelectedIndex;
        if (idx < 0) return;
        _layers.SelectedIndex = idx;
        OnLayerSelected();
        ReplaceImages(_doc.Elements[idx], files.ToList());
    }

    private void ImportImages()
    {
        var el = SelectedElement;
        if (el == null) return;
        using var dlg = new OpenFileDialog
        {
            Filter = "图片|*.png;*.jpg;*.jpeg;*.bmp|所有文件|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
            ReplaceImages(el, dlg.FileNames.ToList());
    }

    private void ReplaceImages(FaceElement el, List<string> files)
    {
        var bitmaps = new List<Bitmap>();
        try
        {
            foreach (var f in files)
            {
                using var fs = new FileStream(f, FileMode.Open, FileAccess.Read);
                using var loaded = new Bitmap(fs);
                bitmaps.Add(new Bitmap(loaded));
            }
        }
        catch (Exception ex)
        {
            foreach (var b in bitmaps) b.Dispose();
            MessageBox.Show(this, "图片读取失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        try
        {
            int replaced = DocumentEditor.ReplaceImages(el, bitmaps, _slots.SelectedIndex);
            for (int i = replaced; i < bitmaps.Count; i++) bitmaps[i].Dispose();
            AppendLog($"图层 {_layers.SelectedIndex:00} {el.TypeName}：已替换 {replaced} 张图片");
            RefreshLayers(_layers.SelectedIndex);
            _canvas.Invalidate();
        }
        catch (Exception ex)
        {
            foreach (var b in bitmaps) b.Dispose();
            MessageBox.Show(this, "替换图片失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void ExportCurrentImage()
    {
        var el = SelectedElement;
        if (el == null || el.Images.Count == 0) return;
        int slot = Math.Clamp(_slots.SelectedIndex, 0, el.Images.Count - 1);
        using var dlg = new SaveFileDialog { Filter = "PNG|*.png", FileName = $"layer{_layers.SelectedIndex}_{slot}.png" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        el.Images[slot].Bitmap.Save(dlg.FileName, System.Drawing.Imaging.ImageFormat.Png);
        AppendLog("已导出 " + dlg.FileName);
    }

    // ---------------- 状态 ----------------

    private void UpdateStatus()
    {
        int images = _doc.Elements.Sum(e => e.Images.Count);
        string type = _doc.DialType == DialType.Analog ? "指针型" : "数字型";
        string sel = SelectedElement is { } el ? $" · 选中 {_layers.SelectedIndex:00} {el.TypeName}" : "";
        _status.Text = $"{type} · {_doc.Elements.Count} 个元素 · {images} 张图片 · " +
                       $"{(_connected ? "手表已连接" : "未连接")}{sel}";
    }

    private void UpdateConnectionUi()
    {
        // 连接进行中(握手要做几秒)按钮保持禁用: 内部 Disconnect() 会触发一次 false 事件,
        // 若只按 _connected 算, 这次事件会把「连接」按钮在握手途中重新点亮, 放任第二次并发连接。
        _btnConnect.Enabled = !_connected && !_connecting;
        _btnDisconnect.Enabled = _connected;
        // 推送/同步的三个入口(菜单 + 工具栏 + 右侧按钮)统一在这里跟着连接态走。
        SetWatchOpsEnabled(true);
        _connStatus.Text = _connected ? $"已连接 {_ble.DeviceName ?? ""} (MTU {_ble.Mtu})" : "未连接";
        _connStatus.ForeColor = _connected ? Color.SeaGreen : Color.DimGray;
        UpdateStatus();
    }

    /// 推送/同步类操作的统一开关。之前只禁右侧按钮, 菜单与工具栏仍可再点 ——
    /// 流进行中再发起一次会与当前流争同一条 GATT 特征(现已由客户端单流门兜底, 但这里也不该放开)。
    private void SetWatchOpsEnabled(bool enabled)
    {
        bool on = enabled && _connected && !_watchOpsBusy;
        _menuPush.Enabled = _menuSyncTime.Enabled = _menuSyncWeather.Enabled = on;
        _toolPush.Enabled = _toolSyncTime.Enabled = on;
        _btnPush.Enabled = _btnSyncTime.Enabled = _btnSyncWeather.Enabled = on;
    }

    /// 进入/退出"手表操作进行中"状态, 并立即刷新控件可用性。
    private void SetWatchOpsBusy(bool busy)
    {
        _watchOpsBusy = busy;
        SetWatchOpsEnabled(true);
    }

    /// BLE 连接状态变化(连接成功 / Disconnect() / 意外掉线)统一回到 UI 线程刷新。
    /// 复用 UpdateConnectionUi, 不另造一套状态; _connected 是主窗口判"能否推送/同步"的唯一依据。
    private void OnBleConnectedChanged(bool connected)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            // 事件可能来自 WinRT 线程(ConnectionStatusChanged); 窗体已销毁时 BeginInvoke 会抛。
            if (!IsHandleCreated) return;
            try { BeginInvoke(() => OnBleConnectedChanged(connected)); }
            catch (ObjectDisposedException) { }
            return;
        }
        _connected = connected;
        UpdateConnectionUi();
        // ConnectAsync 开头会先 Disconnect() 做清理, 别把刚设的"连接中..."立刻盖成"未连接"。
        if (_connecting && !connected) _connStatus.Text = "连接中...";
    }

    private void AppendLog(string msg)
    {
        if (InvokeRequired) { BeginInvoke(() => AppendLog(msg)); return; }
        _log.AppendText($"[{DateTime.Now:HH:mm:ss}] {msg}{Environment.NewLine}");
        _log.SelectionStart = _log.TextLength;
        _log.ScrollToCaret();
    }

    // ---------------- BLE ----------------

    private async Task ScanAsync()
    {
        try
        {
            _btnScan.Enabled = false;
            AppendLog("扫描 BLE 设备（6 秒）...");
            var list = await WatchBleClient.ScanAsync(TimeSpan.FromSeconds(6));
            _devices.Items.Clear();
            foreach (var (addr, name) in list)
                _devices.Items.Add($"{name}  {FormatMac(addr)}");
            AppendLog($"发现 {list.Count} 个有名字的设备");
            var s09 = list.FirstOrDefault(x => x.Name.StartsWith("S09", StringComparison.OrdinalIgnoreCase)
                                             || x.Name.Contains("AM05", StringComparison.OrdinalIgnoreCase));
            if (s09.Name != null) _mac.Text = FormatMac(s09.Address);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "扫描失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _btnScan.Enabled = true; }
    }

    private async Task ConnectAsync()
    {
        try
        {
            _btnConnect.Enabled = false;
            _btnScan.Enabled = false;
            _connecting = true;
            _connStatus.Text = "连接中...";
            await _ble.ConnectAsync(_mac.Text.Trim());
            _connected = true;
            UpdateConnectionUi();
            AppendLog("连接成功，已完成 SESSION 握手");
        }
        catch (Exception ex)
        {
            _connected = false;
            MessageBox.Show(this, "连接失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppendLog("连接失败: " + ex.Message);
        }
        finally
        {
            _connecting = false;
            _btnConnect.Enabled = !_connected;
            _btnScan.Enabled = true;
            UpdateConnectionUi();
        }
    }

    private void Disconnect()
    {
        _ble.Disconnect();
        _connected = false;
        UpdateConnectionUi();
        AppendLog("已断开手表连接");
    }

    private void OpenMaintenance()
    {
        if (_maint is { IsDisposed: false }) { _maint.BringToFront(); return; }
        var dir = Path.Combine(Environment.CurrentDirectory, "firmware");
        // Show(this) 是有主窗体归属的非模态窗口: 主窗口关闭时它一并关闭;
        // 传入同一个 _ble 实例与 AppendLog, 面板日志直接落到主窗口日志区。
        _maint = new MaintenanceForm(_ble, AppendLog, dir);
        _maint.Show(this);
    }

    private async Task PushAsync()
    {
        if (!_connected)
        {
            MessageBox.Show(this, "请先连接手表。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        // 维护面板刷写或另一次推送可能已占了文件流: 两路流会互相顶掉应答, 必须在这里就说清楚。
        if (_ble.IsStreaming)
        {
            MessageBox.Show(this, "已有文件流在进行中（维护面板刷写或另一次推送），请等它结束或先中止后再推送。",
                "正在传输", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        int slot = (int)_slot.Value;
        if (MessageBox.Show(this, $"将把当前表盘推送到手表槽位 {slot}（会覆盖手表上的自定义表盘），是否继续？",
                "确认推送", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning) != DialogResult.OK) return;
        try
        {
            // 菜单/工具栏/右侧按钮一起禁: 推送途中再点任何一个入口都会并发写同一条 GATT。
            SetWatchOpsBusy(true);
            byte[] bytes;
            try { bytes = _doc.BuildBin(); }
            catch (Exception ex) { throw new InvalidOperationException("打包失败: " + ex.Message, ex); }
            AppendLog($"开始推送：{bytes.Length:N0} 字节 → 槽位 {slot}");
            _progress.Value = 0;
            var progress = new Progress<(uint Done, uint Total)>(p =>
            {
                _progress.Value = p.Total == 0 ? 0 : (int)(p.Done * 1000L / p.Total);
                _status.Text = $"推送中 {p.Done * 100.0 / Math.Max(1, p.Total):F1}%（{p.Done:N0}/{p.Total:N0}）";
            });
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var (total, done) = await _ble.SendWatchFaceAsync(bytes, (byte)slot, progress, cts.Token);
            _progress.Value = 1000;
            AppendLog($"推送完成：{done:N0}/{total:N0} 字节");
            MessageBox.Show(this, "表盘已推送完成。\n若手表屏幕有确认提示，请点掉后查看。", "完成",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "推送失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
            AppendLog("推送失败: " + ex.Message);
        }
        finally
        {
            SetWatchOpsBusy(false);
            UpdateStatus();
        }
    }

    private async Task SyncTimeAsync()
    {
        if (!_connected)
        {
            MessageBox.Show(this, "请先连接手表。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_ble.IsStreaming)
        {
            MessageBox.Show(this, "已有文件流在进行中（推送或刷写），请等它结束或先中止后再同步时间。",
                "正在传输", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            SetWatchOpsBusy(true);
            await _ble.SyncTimeAsync(DateTime.Now);
            AppendLog("日期时间同步完成");
            MessageBox.Show(this, "日期时间和时区已同步到手表。", "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "时间同步失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { SetWatchOpsBusy(false); }
    }

    private async Task FetchWeatherAsync()
    {
        try
        {
            _btnFetchWeather.Enabled = false;
            _weatherLabel.Text = "正在获取天气...";
            _weather = await WeatherService.FetchAsync(_city.Text.Trim());
            var sb = new StringBuilder();
            sb.Append($"{_weather.City}  {_weather.TempC}°C {_weather.Description}  湿度{_weather.Humidity}%  风{_weather.WindKmh}km/h  能见度{_weather.VisibilityKm}km");
            if (_weather.Days.Count > 0)
                sb.Append("\n未来: " + string.Join("  ", _weather.Days.Select(d => $"{d.Date:MM-dd} {d.MaxC}/{d.MinC}°C {WeatherService.Describe(d.Code)}")));
            _weatherLabel.Text = sb.ToString();
            _weather.Time = DateTime.Now;
            AppendLog($"天气已获取：{_weather.City} {_weather.TempC}°C {_weather.Description}（编码 {_weather.Code}）");
            // 用统一开关刷新(而不是直接置 true): 天气拉取可能正好发生在推送/刷写期间。
            SetWatchOpsEnabled(true);
        }
        catch (Exception ex)
        {
            _weatherLabel.Text = "获取失败：" + ex.Message;
            MessageBox.Show(this, "获取天气失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _btnFetchWeather.Enabled = true; }
    }

    private async Task SyncWeatherAsync()
    {
        if (!_connected)
        {
            MessageBox.Show(this, "请先连接手表。", "提示", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_ble.IsStreaming)
        {
            MessageBox.Show(this, "已有文件流在进行中（推送或刷写），请等它结束或先中止后再同步天气。",
                "正在传输", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            SetWatchOpsBusy(true);
            if (_weather == null || (DateTime.Now - _weather.Time).TotalMinutes > 10)
                await FetchWeatherAsync();
            if (_weather == null) return;
            _weather.Time = DateTime.Now;
            await _ble.SyncWeatherAsync(_weather);
            MessageBox.Show(this, "天气已同步到手表。", "完成", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "天气同步失败：" + ex.Message, "错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { SetWatchOpsBusy(false); }
    }

    private void SelfTest()
    {
        using var dlg = new OpenFileDialog
        {
            Filter = "表盘 bin|*.bin|所有文件|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var report = CodecSelfTest.Run(dlg.FileNames);
        foreach (var line in report) AppendLog(line);
        MessageBox.Show(this, string.Join(Environment.NewLine, report.Take(30)), "编解码自检", MessageBoxButtons.OK,
            MessageBoxIcon.Information);
    }

    private static string FormatMac(ulong addr)
    {
        var hex = addr.ToString("X12");
        return string.Join(":", Enumerable.Range(0, 6).Select(i => hex.Substring(i * 2, 2)));
    }
}
