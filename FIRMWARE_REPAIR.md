# 固件修复 / UI 修复（官方 APP 逆向 + Python 复刻）

> 目标：搞清楚 `com.sma.jps_fit`（SMA 官方 APP）里的「固件修复」和「UI修复」到底做什么，
> 并用 `firmware_repair.py` 复刻同样的能力。
> 结论全部来自 APK 反编译（`apk_extracted/classes*.dex`）与真机实测（固件 2026-10-31，UI 2026-11-02）。

---

## 一、APP 里的调用链

```
设置 → 固件修复 (SettingsActivity.firmwareRepair)
  → BaseMainActivity.onFirmwareRepair
       platform == "Nordic" → FirmwareRepairNActivity
       prototype == "R3Q"   → FirmwareRepairGQActivity
       platform == "JL"     → FirmwareRepairSearchActivity   ← AM05_S09 走这条
       其它                 → FirmwareRepairSActivity / 其它
  → FirmwareRepairSearchActivity（扫描附近设备，供用户选"设备地址"）
       ↓ toRepair(BleDevice)
       fileUrl2 非空 → FirmwareRepairJ2Activity（双文件）
       否则          → FirmwareRepairJActivity
```

`FirmwareRepairJActivity.checkFirmware()`：
```
POST {BASE_URL}/ble_firmware_version/latest
body: bleName=S09  flag=AC05W_C035_S09_V2  version=<当前版本>
      macAddress=C008B5D87C4C  projectId=66  uiPackVersion=0.0.0
      androidVersion=<APP版本>  appPlatform=0  valid=0
→ FirmwareVersion{fileName,fileSize,fileUrl,version,...}
→ 下载 .ufw 到 APP 私有目录
→ upgrade(): connectDevice(mAddress) → OTAManager.startOTA(filePath)
```

**「修复地址」不是原地址，而是 MAC+1**：
`UtilsKt.OLxO(addr)` = 去冒号当十六进制 +1 再格式化 →
`C0:08:B5:D8:7C:4C` → `C0:08:B5:D8:7C:4D`。
这正是杰理"升级模式/虚拟设备"的地址约定，也是修复页里
"搜索到设备原始地址…也可继续搜索设备OTA地址"的来源。

---

## 二、固件从哪来（真机可复现）

生产服对这台表返回空：
- `https://api.iot-solution.net/kotlinweb` / `api-c` / `api-eg` / `api-usa`
  → `{"code":0,"data":null}`

**测试服有包**（本仓库默认用它）：
```
POST https://ceshi.smawatch.cn/kotlinweb/ble_firmware_version/latest
Header: BleInfo: {"uid":"","bleName":"S09","flag":"AC05W_C035_S09_V2",
                  "pid":"66","bleVersion":"0","mac":"C008B5D87C4C",
                  "pVersion":"2.0.0","phoneOs":0}
body:   bleName=S09&flag=AC05W_C035_S09_V2&version=0&...
```
返回（2026-10-31）：
```
fileName 1772612385380_AC05W_C035_S09_V2_V206_ota_release_2603021600.ufw
fileSize 2990368        version 2.0.6
fileUrl  https://test-oss.iot-solution.net/firmwareVersion/...ufw
```
`version` 传 `0` 才能拿到"最新"，传当前版本号会返回 null。
文件是杰理 `.ufw`：头两字节 `5A 5A`，尾部有 `JLUFW` 标记。

---

## 三、两条刷写通道

### A. 官方「修复」通道：杰理 RCSP OTA（`com.jieli.jl_bt_ota`）

BLE 服务：`0000ae00`（写 `ae01`，通知 `ae02`；`ae01` 只支持 **write-without-response**）

帧格式（`ParseHelper.packSendBasePacket`）：
```
FE DC BA | type | op | len(u16 BE) | data[len] | EF
  type: bit7=1 命令 / 0 应答；bit6=1 要求应答（命令常用 0xC0）
  命令 data = [sn][param...]      （op==1 时多一个 xmOp）
  应答 data = [status][sn][param...]
```

命令字（`Command`）：
`03` GetTargetInfo、`D1` SettingsMtu、`E1` GetUpdateFileOffset、`E2` InquireUpdate、
`E3` EnterUpdateMode、`E4` ExitUpdateMode、`E5` FirmwareUpdateBlock、
`E6` FirmwareUpdateStatus、`E7` RebootDevice、`E8` NotifyUpdateContentSize。

时序（**设备反向拉取，手机只应答**，`BluetoothOTAManager`）：
1. `GetTargetInfo(03)`，param `FF FF FF FF 00` → 设备属性 TLV
   （`[len][type][data]`：0=协议版本 2=EDR地址 5=固件版本 8=双备份/OTA方式
   13=协议MTU 16=名称 17=BLE地址 …）
2. `GetUpdateFileOffset(E1)` → `offset u32 + len u16`（要回灌的文件片段）
3. `InquireUpdate(E2)`：param = `file[offset:offset+len]`；都为 0 时只发 `[priority]`
   → 回 1 字节 0=可升级
4. `EnterUpdateMode(E3)` → 回 1 字节 0=已进入
5. 之后设备主动发 `FirmwareUpdateBlock(E5)`：param `[offset u32][len u16]`
   → 手机用 `[status=0][sn][file[offset:offset+len]]` 应答
   → `offset==0 && len==0` 表示"要完了"：空应答后发 `FirmwareUpdateStatus(E6)`
6. `E6` 回 `0`=成功（`0x80`=bootloader 下载完成，继续）
7. `RebootDevice(E7)`，param `[0]`

配置默认值（`OTAManager.configureOTA`）：BLE 优先、不改 MTU、**不做设备认证**、
不启用库内重连（重连由 APP 的搜索页负责）。

> **真机实测（2026-10-31）**：正常固件只应答厂商 NUS，**RCSP 写入被接受但零应答**
> （FeatureMap/TargetInfo 的 0xC0/0x80 变体都试过）。也就是说这条通道只在手表
> 处于**升级模式**（长按开关键 20 秒，或 OTA 失败停在 bootloader）时才活，
> 地址通常是 MAC+1。工具保留该实现（`--method rcsp`）供该状态使用。

### B. 正常升级通道：厂商 NUS 流（`OTA_FILE = 0x070D`）

`DeviceInfoChecker.La0LL` 对 JL 平台、`fileUrl2` 为空时启动
`FirmwareUpgradeJSmaActivity`，后者把固件当成**普通文件流**发送：
```java
BleConnector.sendStream(BleKey.OTA_FILE, new File(fileName), 0);
```
NUS 流帧与发表盘完全一致：
```
[type u8][size u32 BE][index u32 BE][payload]   type=0, 分块=mIOBufferSize=1018
应答 [status<<4|errcode][total u32 BE][completed u32 BE]
```
真机上这条通道**是活的**（SESSION 握手、DEVICE_INFO 均正常），
所以 `firmware_repair.py` 默认走它（`--method nus`）。

---

## 四、Python 工具

`firmware_repair.py`：

```powershell
python firmware_repair.py --scan                 # 找手表 / 打印 MAC+1 修复地址
python firmware_repair.py --info                 # NUS 只读探测(固件版本)
python firmware_repair.py --info --rcsp-info     # 顺便探测 RCSP
python firmware_repair.py --fetch                # 查最新固件并下载到 firmware/
python firmware_repair.py --fetch --flash        # 刷写(需二次确认)
python firmware_repair.py --file firmware/xxx.ufw --flash --method nus
python firmware_repair.py --file xxx.ufw --flash --method rcsp --mode ota
```

刷写后会自动重连读 `DEVICE_INFO`，核对版本号（如 `V206`）作为**独立核实**。

安全约定（沿用本项目表盘流的教训）：
- `send_stream` 返回只代表"字节送进去了"，**必须** `clean=True` 或离线核实通过；
- 刷写前打印固件与设备信息，要求 `--yes` 或交互输入 `yes`；
- 中断可能让设备停在升级模式，电量要充足、手机蓝牙要关闭。

---

## 五、UI 修复（菜单里的另一个"修复"）

同一个设置页里还有一项 `string/ui_repair`（"UI修复"，`0x7f141151`），
官方提示文案 `ui_repair_remind` 写得很直白：
**"该功能仅用于修复设备UI显示的问题，如果您的设备运行正常，请勿使用该功能。"**

### 调用链

```
设备页 → "UI修复"  (ProductManager.xx() 按平台分流)
  → UiRepairSmaActivity
      <init>     mUiData = Gson().fromJson(SPUtils.getString(ExtraPackageData 类名))
                 ← 上一步页面查完 latest_ui 后，把数组第 0 项塞进了 SharedPreferences
      initView() 显示 version / fileSize，然后**自动**调 downloadUiPage()
      downloadUiPage()
                 NetWorkUtils.download(fileUrl, APP 私有目录, fileName, 进度回调)
      点击提示行 → upgrade() → ble.aa.x00aL(...) 回调 upgrade$1:
                 BleConnector.sendStream(BleKey.UI_FILE, File(私有目录, fileName))
```

即：**UI 修复 = 把整包 UI 资源当"文件流"用 key `UI_FILE` 重发一遍**，
和发表盘、发固件走的是**完全同一套** NUS 流协议（`sendStream`），只差一个 key。

### 包从哪来

```
POST {BASE}/ble_extra_pack_version/latest_ui
body: bleName=S09  flag=AC05W_C035_S09_V2
      firmwareVersion=AC05W_C035_S09_V2_V202  valid=Y
→ {"code":0,"data":[ExtraPackageData, ...]}   取第 0 项
   fileName 1772612478717_S09_V2_ui_pack__v002_20260130_163405.bin
   fileSize 11781119          version 0.0.2
```

与固件接口的**两处不同**（都是实测踩出来的）：

| | 固件 `ble_firmware_version/latest` | UI `ble_extra_pack_version/latest_ui` |
|---|---|---|
| 版本参数 | `version=0` → 返回最新 | `firmwareVersion` 必须传**设备上那串完整版本**，传 `0` 返回 `data=[]` |
| 返回 | 单个对象 | **数组**，APP 只取第 0 项 |
| `valid` | `0` | `"Y"` |

UI 包是**按固件版本精确匹配**的——这也解释了为什么官方要先读设备信息再查包：
版本串对不上就没有包。

### key 与流参数

`BleKey.UI_FILE` 在枚举里 ordinal=226、**value=1797 = `0x0705`**
（`blekey.txt:2342-2346`，`new-instance` 处第二个 `const/16` 才是值，别把 ordinal 当值）。
流帧、chunk `1018`、`size`=整包字节数、`index`=块偏移、响应 `[status<<4|errcode][total][completed]`
全部沿用表盘/固件那套（见 `FORMAT.md`），本工具只是把 `sender.key` 换成 `KEY_UI_FILE`。

### 官方怎么判断"修好了"

`UiRepairSmaActivity$O0OaxLL` 三个回调（`uis_cb.txt`）：

- `onStreamProgress(boolean, int, int total, int completed, BleKey)`：
  进度条取 `completed / total`（smali 里是 `v5 / v4`，故 `v4=total`、`v5=completed`），
  **只有 `completed == total` 才** Toast + `finish()`；否则复位 `mStarted`
  并把错误码显示成文案。第二个 int 参数在这个回调里未被使用，语义未从反编译确定。
- `onSessionStateChange(false)`（会话掉线）与 `onCommandSendTimeout(UI_FILE)`：
  复位 `mStarted` + 换提示文案，并且
  **`BleCache.remove(BleKey.UI_FILE)`** —— 把手机侧缓存的 UI 版本清掉，
  下次进页面才会重新查服务器。`onDestroy()` 里同样清一遍再 `closeConnection(true)`。

注意：**APP 全程没有回读 UI 包版本**。这不是遗漏——真机实测 `UI_PACK_VERSION = 0x0217`
（以及整个 0x02xx 读族）只回空 ACK，而空 ACK ≠ 命令受支持。
所以本工具对 UI 修复的判据退化成两级，与官方对齐但更保守：
**① 流 `clean=True` 收满；② 一次独立的重连稳定性观察（`verify_applied`）**。
没有第三条证据可用。

### UI 包文件头（`check_ui_pack` 实测布局）

```
0x00  'U' 'I' 0x00
0x03  机型串, 0x00 结尾                 → "S09_V2"
0x13  版本号 + 打包时间戳, 连写无分隔    → "0.0.2" + "20260130_163405"
      之后 0xFF 填充, 0x38 起才是资源
```

版本与时间戳连写导致 `0.0.2|20260130_163405` 有切分歧义。实测真正起拦截作用的是
**定宽第二组 `(\d{8}_\d{6})` + `$` 整段锚定**，两种失效模式要分开记：
**只删掉第二组** → 匹配失败、版本为空；**只去掉 `$`** → 版本仍正确但会吞掉尾巴（后面多出字符也不报错）；
**两者同时不存在**（无定宽组也无锚定，第三段退化成贪婪 `\d+`）才会切成 `0.0.220260130` 并把尾巴悄悄丢掉。
切出来的 `0.0.2` 与服务器 meta 的 `version=0.0.2` 一致，可互相印证。

### Python 用法

```powershell
python firmware_repair.py --fetch --pack ui                     # 读设备版本→查包→下载
python firmware_repair.py --pack ui --fetch --flash             # 下载后刷写(需交互确认)
python firmware_repair.py --pack ui --file firmware/xxx.bin --flash
python firmware_repair.py --fetch --pack ui --fw-version AC05W_C035_S09_V2_V202   # 跳过实读
```

UI 修复**只有 NUS 一条通道**（官方就这么做），传 `--method rcsp` 会被强制改回 `nus`。

风险与规矩：
- 包 **11,781,119 字节（约 11.2 MiB）**，本项目实测流速率 ~4–9 KB/s ⇒ **21–48 分钟**，
  所以 `--max-seconds` 默认放到 5400；中途断连只能整体重来。
- 手表现在能正常显示就别刷——官方文案本身就是这个意思。
- 本次**没有**对真机执行过 UI 包刷写（`--fetch --pack ui` 全程只读+下载已实测通过）。

### WatchFaceStudio 用法

C# 工作室（`WatchFaceStudio/`）已把同样四条能力接到 CLI，与 GUI 共用同一套 `Services/` 实现，
协议结论与 Python 侧完全一致（`vectors/frames.json` 做逐字节一致性断言）：

```powershell
WatchFaceStudio.exe --fw-check                                  # 只读: 读设备信息 + 查固件与 UI 包（不改设备状态；连接本身只有 SESSION 握手 + 读 DEVICE_INFO；不下载）
WatchFaceStudio.exe --ui-check                                  # 与 --fw-check 完全等价(两条查询本来就一起打印)
WatchFaceStudio.exe --fw-flash --yes [--file 固件.ufw] [--outdir 目录]   # 刷固件(需 --yes)
WatchFaceStudio.exe --ui-flash --yes [--file UI包.bin] [--outdir 目录]   # 刷 UI 包(需 --yes)
```

- 不加 `--yes` 直接拒绝（退出码 2），和 Python 侧同口径；刷写前会做包校验
  （固件查头两字节 `5A 5A` + 文件末 64 字节里有 `JLUFW`；UI 包查 `'U''I'` 头 + 机型与设备标识匹配）。
- 判据与 Python 相同：固件"收满 + 重连稳定 + 版本串含包名里的 `Vxxx`"，UI 包"收满 + 重连稳定"
  （UI 版本读不回来，没有第三种证据）；中止与掉线都不续传。
- `--fw-flash` 默认要求固件包名里带 `Vxxx` 版本标记；取不到就拒绝（退出码 2，**不建立刷写连接、不写设备**：
  `--file` 固件路径完全不连接；服务器查包路径要先读 bleName/标识/版本串，因此会先做一次**只读探测**
  （SESSION + DEVICE_INFO）再拒绝），须显式加 `--accept-unverified` 才继续，且日志与 Done 文案都会写明
  "本次不做版本核实/固件版本未核对"。
- **未真机验证的部分**（与 Python 侧同一批空白）：**没有执行过 UI 包刷写**（Studio 的 `--ui-flash` 同样未跑），
  **没有执行过绑定帧**（`--bind`），**没有执行过解绑**（`--unbind`，它只动 Windows 系统配对列表、不给手表发帧）。
  `--fw-flash` 的 CLI 路径同样未在真机跑过。**`--fw-check`/`--ui-check` 也从未在真机上成功跑通**
  （2026-11-03 三次尝试均 `Unreachable`，手表当时不可连接）；只读路径可随时安全重跑。
  **GUI 交互（停靠/确认框/中止/进度条）与 GUI 刷固件均未验证**。

---

## 六、证据文件（都已入库或可复现）

| 文件 | 用途 |
|------|------|
| `dexfind.py` | 按常量/字符串反查 dex 里的类与方法 |
| `dexconst.py` | 打印静态字段常量（命令字/错误码等） |
| `instrstr.py` | 指令级反查：谁 `const-string` 了某个字符串 |
| `probe_rcsp.py` | 独立 RCSP 探针（AE00 上发合法帧，看是否应答） |
| `jl_*.txt`、`sota_mgr.txt`、`jsm*.txt` 等 | 本次反编译的类转储 |
| `uisma.txt` | `UiRepairSmaActivity` 全文（UI 修复页主体） |
| `uis_upg1.txt` | `upgrade$1` → `BleConnector.sendStream(UI_FILE, file)` |
| `uis_cb.txt` | UI 修复的 `BleHandleCallback`（`onStreamProgress`/`onSessionStateChange`/`onCommandSendTimeout`） |
| `uirep_cb.txt`、`uirep_cb2.txt` | 设备页 → `UiRepairSmaActivity` 的路由分流 |
| `blekey.txt` | `BleKey` 枚举构造段（ordinal / value，`UI_FILE=1797=0x0705`） |
| `firmware/*.ufw` | 官方固件包（V206，2.99MB） |
| `firmware/*_ui_pack_*.bin` | 官方 UI 资源包（v002，11,781,119 字节 / 约 11.2 MiB，按固件版本匹配） |

