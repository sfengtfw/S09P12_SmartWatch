# AM05_S09 智能手表表盘逆向工程项目文档

> 本文档记录全部关键分析与操作方法，供断电后继续操作使用。
> 最后更新: 2026-10-27

---

## 一、项目目标与现状

**目标**: 逆向 `AM05_S09_*.bin` 表盘文件格式，制作 Python 解包/打包工具，并通过蓝牙直接把自制表盘发到手表。

**核心成果**:

| 模块 | 状态 |
|------|------|
| 表盘 bin 格式破解（容器+图片RLE编解码） | ✅ 完成，130/130 张图解码成功 |
| 解包工具 unpack.py（bin → PNG + JSON） | ✅ 完成 |
| 打包工具 pack.py（PNG + JSON → bin） | ✅ 完成，round-trip **字节级一致** |
| 蓝牙发送工具 send_ble.py（bleak） | ✅ **完成，2026-10-25 真机传输成功**（438,948 字节 100%，9.3KB/s，写入槽位 0） |
| C# 表盘工作室 `WatchFaceStudio/`（拖拽编辑 + 数字/指针类型 + 推送 + 时间天气） | ✅ **完成，2026-10-27 真机验证**（指针表盘 108,464 字节 100% 写入并正常显示；时间/时区/实时天气/3 天预报均被手表 ACK） |

**硬件/环境**:
- 手表: BLE 名 `S09`，MAC `C0:08:B5:D8:7C:4C`，平台 `JL`(杰理)，原型 `AM05`，固件 `AC05W_C035_S09_V2`，屏幕 466×466
- 手机: Redmi (MIUI/Android 13)，官方 APP `com.sma.jps_fit` 已装、能正常传表盘（用于抓包对照）
- 电脑: Windows，Python 3.12，已装 `bleak 3.0.2`、`PIL`、`androguard`
- adb 位置: `D:\android-sdk\platform-tools\adb.exe`

---

## 二、文件清单

### 交付工具（最终使用的就这 5 个）
| 文件 | 用途 |
|------|------|
| `watchface_codec.py` | 表盘 bin 容器 + 图片 RLE 编解码核心库（含完整格式注释） |
| `unpack.py` | 解包: `python unpack.py 表盘.bin [输出目录]` → PNG + config.json + raw/ |
| `pack.py` | 打包: `python pack.py 目录 新.bin`（未改的图用原始数据字节级还原，改过的自动重编码） |
| `verify.py` | 一键三重验证（raw 字节一致 / 重编码像素一致 / 编辑流程） |
| `send_ble.py` | 蓝牙发送/读取: 发 `--file 表盘.bin`; 读 `--read --read-key 0x0706`(设备日志); 探测 `--probe`/`--probe-rcsp` |

### 文档
| 文件 | 内容 |
|------|------|
| `README.md` | 本文档（总览+操作指引） |
| `FORMAT.md` | 表盘 bin 格式 + BLE 协议的正式格式文档 |
| `FIRMWARE_REPAIR.md` | 官方「固件修复」「UI修复」两项菜单的逆向记录 + Python 复刻用法 |

### 解包成品
- `unpacked_5401/`、`unpacked_5296/` — 两个官方表盘的解包结果（images/ 可直接编辑）

### 原始素材
- `AM05_S09_5401.bin`(172,528B,51图)、`AM05_S09_5296.bin`(438,948B,79图) — 官方表盘
- `AM05_S09_*.txt` — 表盘市场封面图 URL（下载回来用于颜色字节序验证）
- `com.sma.jps_fit.apk` — 官方安装包；`apk_extracted/` — 已解出的 classes*.dex 和 so

### 逆向中间产物（分析记录，无需再动）
- `logcat_dump.log` — **重要**：手机 APP 完整传输会话日志（17:09），BLE 协议所有结论的证据源
- `BleConnector.smali.txt`、`BleStreamPacket.smali.txt`、`BleKey.smali.txt`、`BleStreamProgress.smali.txt`、`MessageFactory.smali.txt`、`BleWritable.smali.txt`、`BleDeviceInfo.smali.txt`、`BleCache.smali.txt`、`BleMessenger*.smali.txt`、`GattCallback2.smali.txt`、`JieliConst.smali.txt` 等 — APP 关键类反编译
- `OnlineWatchFaceFragment.smali.txt`、`BaseDialCustomizeActivity.smali.txt`、`WatchFaceCustomActivity.smali.txt` — APP 发表盘的调用链
- `libsmawatchface`/`libezip` 相关 disas txt — native 库反汇编（早期分析）
- `verify_rle.py` 等杂项脚本 — 分析用，可不管
- `cover_5401.png`、`cover_5296.png` — 官方封面下载件

---

## 三、表盘 bin 格式（已完全破解并验证）

> 详细字节级文档见 `FORMAT.md`，此处为速查。

### 容器（小端）
```
u16 图片总数 | u16 0x0200|元素数 | u32 数据区偏移 | u16 0 | u16 预览宽280 | u16 预览高280 | u16 0 | u16 0
元素表: (N-1)×20字节 + 末元素6字节
  [count u8][type u8][gravity u8][ignoreBlack u8][0 u16][块结束偏移 u32][endIdx u16][w h x y u16×4]
尺寸表: 总数×u32（每项 4 的倍数）
图片数据: 按元素顺序连续存放
```
**要点**:
- 元素 type 的 bit7=1 → 该元素图片带 alpha 通道
- **条目 k 的 w/h/x/y 描述的是元素 k+1 的图片几何**（原始服务器格式如此，原样读写即可）
- 已见类型: 0x01预览(280×280) 0x02背景(466×466) 0x07/08/09/0x0a数字0-9 0x0c两态(AM/PM) 0x0d星期(SUN..SAT)

### 图片（逐行 RLE）
```
行表: [u16 表长][u16 b0] + (行数-1)×[u16 行偏移][u16 行长×32|标志]
  行长 = b>>5, 标志 = b&31 (bit0=1 表示行起始偏移≥65536, 即 u16 回绕行)
  解码: 从表长处开始按 b 顺序推进, a[] 仅是偏移 mod 65536 的校验值
行内记录 (无alpha): [0x80|n][颜色 u16 大端]=游程 / [n][n×u16大端]=原始
行内记录 (带alpha): [0x80|n][A8][颜色 u16 大端] / [n][n×(A8, 颜色 u16 大端)]  alpha在前!
图片整体补 0x00 到 4 字节对齐
```
**坑**:
- 颜色是**字节交换的 RGB565（大端 u16）**——SiFli 的 `reorder_color_byte_as_asic` 约定。当年用官方封面 URL 逐像素比对确认（93.6% 匹配，剩余为封面有损压缩差异）
- 超过 64KB 的图片（如背景 94KB）行偏移会 u16 回绕，必须按 b 顺序解码
- 这**不是** SiFli ezip 格式（ezip.exe v2.6.4 解不开；是私有简化 RLE）

### 验证结论
- 两个 bin 共 130 张图全部解码成功（宽度自洽、行数=高度）
- unpack → pack(raw) **字节级一致**；pack(重编码) → 解码像素 100% 一致
- 视觉校验: 5401(风暴兵表盘)/5296(黑金舵轮表盘)渲染正常，数字/星期字形/抗锯齿全部正确

---

## 四、BLE 发送协议（已破解，来自 APK 逆向 + logcat 实抓）

### GATT
```
服务:   6e400001-b5a3-f393-e0a9-e50e24dcca9e  (Nordic UART)
写:     6e400002-...  (带应答写, 与APP一致)
通知:   6e400003-...
```
手表上还有 0x3802/0x4a02(Sony SDS 串口透传) 和 0xAE00/01/02(杰理 RCSP) 两组服务——**都是摆设，协议走 NUS**（手机缓存显示 `mSupportJLTransport=0`）。

### 帧格式（CRC 已用实抓帧逐字节验证）
```
[0xAB][flags|0x01][len u16大端=payload+3][CRC16 u16大端][cmd u8][key u8][keyflag u8][payload]
CRC = CRC-16/ARC (多项式 0xA001 反射, init 0, 查表法), 覆盖 cmd..payload
cmd = key值>>8, key = key值&0xff
```
flags: bit0 恒 1，bit4(0x10)=应答帧(手表回帧是 0x11)，bit5(0x20)=NACK

### 关键 key / keyflag
```
SESSION=0x0302  WATCH_FACE=0x0701  DEVICE_INFO=0x023e  TIME=0x0201  TIME_ZONE=0x0202
UPDATE=0x00  READ=0x10  READ_CONTINUE=0x17  CREATE=0x20  DELETE=0x30  RESET=0x40  NONE=0xFF
```

### 完整连接流程（★ 必须按此顺序，缺一不可）
1. 连接手表
2. **GATT 读任意可读特征**（如 0x2A00 设备名）→ 促使 Windows 完成 ATT MTU 协商（23→512；bleak 3.x 无显式 MTU API，这是唯一办法）
3. 订阅 6e400003 通知
4. **发 SESSION 握手**: `ab 01 00 07 b1 b2 03 02 20 ff ff ff ff`
   （key 0x0302 / CREATE / payload=FFFFFFFF；手表应答 `ab 11 00 04 44 b8 03 02 20 00`，末字节 00=成功）
   **不做这步手表不理任何请求！** —— 这是折腾最久的坑
5. 正常通信（读 DEVICE_INFO / 发表盘流）

### 表盘流传输（滑动窗口）
```
发: [槽位u8][文件总长 u32大端][本次偏移 u32大端][数据块]   (key 0x0701/UPDATE)
收: [status<<4|errcode][total u32大端][completed u32大端]   (flags=0x11 应答帧)
```
- status=0: 从手表报的 completed 偏移发下一块；total==completed 完成
- **★ status≠0 是"拒绝"，不是"忙"（2026-10-30 更正）**：官方 logcat 里一次健康推送
  （269492 字节）是 **266 帧全部 status=0/errcode=0**；`BleConnector.handleData` 里
  APP **只在 status==0 时才发下一包**，非 0 直接清 stream 并报失败。
  旧文档写的"status=1(errcode 3/5) 是暂态错误、等待即可"是**错的**——手表不等人，
  它只是把 completed 照样往上加，于是工具链把"每帧被拒"误读成了"传完了"。
  详见第九章 9.9。
- **分块大小 = 1018**（手机缓存 `mIOBufferSize=1018` 实锤；帧 18+1018>MTU-3 没关系，按 MTU-3 分片写，手表会重组）
- **★ 槽位字节：别信单帧的 status（2026-10-30 实测订正）**
  曾用 `probe_types.py` 逐个试探 type，得到"0/4/8 被拒、1/2/5/6/9/10 被接受"的漂亮表格，
  **那是假的**。用 `probe_noise.py` 把**完全相同的帧**连发 24 次，回应是严格的
  `4,0,0,3` 循环 6 遍 —— 说明崩溃循环里的 status/errcode 是**旋转计数器**，
  只跟"第几帧"有关，跟 type、size、内容全都无关。
  那张表只是这个 4 周期在"每 type 发一帧"时的投影（0/4/8 落在第 0 位 → errcode4，
  3/7/11 落在第 3 位 → errcode3，1/2/5/6/9/10 落在第 1/2 位 → status0）。
  **结论：不要用单帧 status 判断任何一次写入是否被接受。**

### 读取方向协议（2026-10-25 真机实测结论：表盘读不出来）
APP 从不读表盘（全 APK 交叉引用确认：`WATCH_FACE` 只出现在上传代码里，没有一处配 `READ`）。
真机探测结果：

| 探测 | 结果 |
|------|------|
| `WATCH_FACE(0x0701)` + READ，6 种负载 × 槽位 0/1 | 全部只回 3 字节空 ACK（`ab 11 00 03 9d b1 07 01 10`） |
| `0x0700..0x07ff` 全段 256 个 key + READ 空负载 | **只有 `0x0706` 有数据**；其余（含不存在的 key）一律空 ACK |
| `DEVICE_FILE(0x0706)` + READ | 回 BleDeviceFile：`type=0 time=now index=0 fmt=1 size=2932 off=0`，内容 1018 字节、以 `GOLD` 开头 → **设备日志** |
| `DEVICE_FILE` + READ_CONTINUE（空/u32 偏移/18字节头等 6 种负载） | 一律空 ACK，拿不到后续块 |
| JL RCSP 服务 `0xAE00`/`0x4a02` 写 SDK 自带有效帧 `FEDCBAC00600020001EF` | 无任何应答 → 杰理传输/外部 flash 读取通道未启用 |

**结论**：该固件（`AC05W_C035_S09_V2`）只实现了 DEVICE_FILE 的读，而且只读设备日志；
`WATCH_FACE` 只有 UPDATE（上传），没有 READ。所以表盘 bin 无法通过 BLE 从手表回读。
`--probe` 可完整复现上表。

BleDeviceFile 应答格式（DEVICE_FILE 用，实测与 smali 一致）：
```
[type u8][time i32][index i32][format u8][size i32][offset i32][内容...]  (18字节头, 全 BE)
offset==0 为新文件开始; size==0 为空文件; 每收一块发 key+READ_CONTINUE(0x17)+空payload
```

### 手表设备信息（手机 APP 缓存快照，logcat 20661 行）
```
mBleName='S09' mPlatform='JL' mPrototype='AM05' mFirmwareFlag='AC05W_C035_S09_V2'
mIOBufferSize=1018 mWatchFaceType=99 mSupportWatchFaceId=0(走流式) mSupportJLTransport=0
mDataKeys=[0x05FF,0x0502,0x0503,0x050D,0x0505,0x050E,0x0509,0x050B]
```

### DEVICE_INFO 应答格式（真机实测 82 字节，已正确解析）
```
"C0:08:B5:D8:7C:4C\0"   蓝牙地址(0结尾串)
"\0"                    空串
02 00 02 00 00 01 00 00 00 00   10字节二进制(含义未深究)
"S09\0" "JL\0" "AM05\0"         名字/平台/原型
"AC05W_C035_S09_V2\0"           固件标识
"AC05W_C035_S09_V2_V202\0"      固件版本
```
注意: 与 APK 中 BleDeviceInfo.decode 的字段顺序**不同**，且**不含 ioBufferSize**
（该值来自手机 APP 缓存，实测 1018，工具已固定使用；send_ble.py 的
`parse_device_info()` 按上面的实测格式解析）。

---

## 五、操作手册

### 5.1 解包/编辑/打包
```powershell
python unpack.py AM05_S09_5401.bin mydial        # 解包
# 编辑 mydial/images/*.png 和 mydial/config.json
python pack.py mydial 新表盘.bin                   # 打包
python verify.py AM05_S09_5401.bin                 # 验证工具本身
```

### 5.2 蓝牙发送
```powershell
# 前置: ①手机蓝牙整个关掉(防手表被后台占用) ②手表在蓝牙可连接状态
python send_ble.py --scan                                        # 找手表 MAC
python send_ble.py --file 新表盘.bin --addr C0:08:B5:D8:7C:4C    # 发送
# 常用参数: --slot 0 表盘槽位 | --chunk N 强制分块 | --debug 诊断模式 | --pair 先配对
```
**发送时注意看手表屏幕**——可能弹确认提示需要点掉。开头报几条 status=1 errcode=3/5 属正常（自动重试），稳定后 ~10KB/s，439KB 约需 1 分钟。

### 5.2b 从手表读取（2026-10-25 真机验证）
```powershell
# 表盘读取：会明确告诉你固件不支持（只回空 ACK），不会再假装超时
python send_ble.py --read --addr C0:08:B5:D8:7C:4C --slot 0

# 读设备日志（唯一可读的文件源，DEVICE_FILE=0x0706）：
python send_ble.py --read --read-key 0x0706 --addr C0:08:B5:D8:7C:4C --out dial_read
#   -> key0706_<时间>.bin（18 字节头之后是 GOLD 日志；size=2932 但只能拿到首块 1018）

# 协议探测（可复现“表盘不可读”的结论，只发 READ，不写设备）
python send_ble.py --probe --addr C0:08:B5:D8:7C:4C --probe-stages wf,devfile
python send_ble.py --probe --addr ... --probe-stages sweep --sweep-cmd 0x07   # 扫描 0x0700-0x07ff
python send_ble.py --probe --addr ... --probe-stages others                   # SDCARD/FAT/WATCHFACE_ID 等
python send_ble.py --probe-rcsp --addr ...                                    # 测杰理 RCSP 是否存活
```
**注意**：`--read` 之前“手表无文件应答”的真正原因是工具 bug——`connect_session()` 把通知回调注册在
SESSION sender 上，而 `run_read()` 又新建了一个 reader，reader 的队列永远收不到帧。
已改为把实际消费队列的对象直接作为 sender 创建（`connect_session(args, WatchFaceReader)`）。

### 5.3 抓手机 APP 的包（如需再次对照）
```powershell
# 手机连USB, 用官方APP连表传一个表盘, 然后:
D:\android-sdk\platform-tools\adb.exe logcat -d -v time > logcat_dump.log
# 分析: grep BaseBle, 关键字 sendData / onCharacteristicChanged / onStreamProgress / SESSION
```
MIUI 的 btsnoop_hci.log 需要 root 拿不到；**logcat 里 BaseBle 标签日志全开**（每帧完整hex），比 btsnoop 还好用。

---

## 六、调试历程与坑（防止重蹈覆辙）

1. **图片格式**: 不是 ezip（ezip.exe/`-dec_off_no_header` 都解不开）、不是 LZ4、不是标准 RLE——是私有行RLE。入口是把 692 字节小图的 30 个行块全部 hex dump 后人工拼出的记录结构
2. **颜色字节交换**: 渲染出的表盘文字正常但插画区域色块错乱 → 下载 txt 里的官方封面 URL 逐像素比对才发现是大端 RGB565
3. **u16 回绕**: 5296 的背景图 94KB 超过 64K，行表偏移回绕，必须按行长顺序解码
4. **NUS 无应答(最大坑)**: 手表三组服务(NUS/SDS/杰理RCSP)全试了都静默，MTU 修到 512 也没用——最后 logcat 实抓发现 **SESSION CREATE 握手**是缺失环节；构造帧与手机实发逐字节一致后立即打通
5. **Windows MTU**: bleak 显示 23 不是真相——GATT 读一次触发系统协商到 512
6. **bleak 3.x API 变更**: `characteristic.properties` 从位掩码改成了字符串列表（已做双兼容）
7. **errcode 3/5 ≠ 失败**: 手机实抓同样报错后等 17 秒自动恢复——是手表擦闪存/等确认的暂态
8. **排除项**(查过、无关): vtrump SDK=体脂秤、a6ed UUID=Goodix/Realtek DFU、0xAE00=杰理RCSP(手表未启用)、APP 无按机型换通道逻辑(全APK只有 sendData 一处构造消息)
9. **读取“无应答”其实是工具 bug**: `connect_session()` 把通知回调绑在内部新建的 sender 上，
   `run_read()` 又新建了 `WatchFaceReader`，回调仍写到旧对象队列 → reader 永远超时。
   `--debug` 里手表明明有回帧。修复：`connect_session(args, WatchFaceReader)` 用实际消费队列的对象建 sender。
10. **空 ACK ≠ 命令受支持**: 该固件的分发包对**任意** key 都回 `flags=0x11 + 空 payload`，
    连不存在的 0x07FF 也一样。不能用“有没有回帧”判断能力，必须看 payload 是否有数据；
    0x0700-0x07ff 全段扫描后只有 0x0706 有数据。
11. **JL RCSP 是死路**: 0xAE00/0x4a02 对 SDK 自带有效帧 `FEDCBAC00600020001EF`
    （以及 op=0/0x7F 探测帧）全无应答，说明固件的杰理传输/外部 flash 读取没有启用。
12. **行表 flag 写错导致手表无限重启**（2026-10-30，详见第九节）：
    自制表盘图片超过 128KB 时行偏移全错，固件渲染乱图→崩溃→无限重启；
    而我们自己的解码器是容错的，三项验证全过，把问题完美掩盖了。

---

## 七、当前状态与下一步

**全部核心目标已完成** ✅（2026-10-25 真机验证：4296 表盘 438,948 字节经蓝牙 100% 写入手表槽位 0，9.3KB/s）

**后续可选**:
1. [ ] 解包 → 修改图片/坐标 → pack.py 重打包 → send_ble.py 发送，制作自制表盘（完整流水线已就绪）
2. [ ] 若手表上表盘显示异常，对照 `verify.py` 的**四项**验证排查（含行表合规项，2026-10-30 新增）
3. [ ] `--slot` 其他槽位的行为试验（槽位语义来自 APP 的 mCurSyncDevicePosition）
4. [x] **--read 真机验证（2026-10-25）**: 固件没有表盘读取实现，BLE 回读表盘不可行（证据见第四节）。
   若以后需要表盘 bin：①自制表盘在 PC 侧本来就有；②商店表盘用 `*.txt` 里的服务器 URL 下载
   （项目里的 `AM05_S09_5401.bin`/`5296.bin` 就是这么来的）；③内置表盘只能从固件镜像里
   解资源（需要先拿到 OTA/固件文件，手表侧不提供读取通道）。

---

## 八、C# 表盘工作室 WatchFaceStudio（2026-10-27）

位置：`WatchFaceStudio/`（.NET 9 WinForms，Windows 10/11）。与 Python 工具共用同一套 bin 格式和 BLE 协议，但提供图形化编辑与一键推送。

### 功能
- 打开/保存 `.bin`；新建 **数字型** 或 **指针型** 表盘；随时切换类型（保留背景图，按模板重建图层）
- 图层列表 + 画布实时预览；把 PNG/JPG **拖到画布或图层行**即可替换图片；拖动元素改位置
- 图层**右键/Delete 删除**（首层预览受保护）；在画布选中元素后**方向键微调**（Shift=10px；背景层不可移动）
- 图层右键**“+ 新增图层…”**：可从 24 种官方实测类型（0x01~0x2D）中选择，自动生成默认数字/指针/占位图，并可选择透明通道；插入到当前图层之后
- 图层**拖动排序**；首层预览按格式要求固定在首位；新增/删除/排序后的 bin 均通过字节级自检
- 指针元素可设支点（居中/底部），自定义指针图自动缩放到最长边 240 px
- 蓝牙：扫描/连接（自动 SESSION 握手）、推送表盘（1018 分块、暂态错误自动续传）
- 同步：时区、日期时间、实时天气、3 天预报（Open-Meteo 获取，无需 API Key）
- 内置编解码自检：字节级 round-trip + 全部图片重编码像素一致

### 运行
```powershell
cd WatchFaceStudio
dotnet build -c Release
# 图形界面
.\bin\Release\net9.0-windows10.0.19041.0\WatchFaceStudio.exe
# 自检（任意 bin）
...\WatchFaceStudio.exe --selftest AM05_S09_5260.bin ...
# 生成模板 / 替换图片 / 连接推送 / 同步
...\WatchFaceStudio.exe --new analog samples\analog_demo.bin
...\WatchFaceStudio.exe --replace samples\digital_demo.bin 1 -1 out.bin mybg.png
...\WatchFaceStudio.exe --push samples\analog_demo.bin --slot 0
...\WatchFaceStudio.exe --sync --city 深圳
```
CLI 的运行记录同时写入当前目录 `watchface_cli.log`。

### 指针元素关键结论（真机踩坑）
- 类型：`0x03` 时针 / `0x04` 分针 / `0x05` 秒针（bit7 仍需置 1，如 `0x83/0x84/0x85`）
- 图片：**未压缩 A8+RGB565**（3 字节/像素，行尾补 0 到 4 字节对齐），透明像素写 `A=0, RGB565=0xFFFF`
- `zero` 字段：**高字节 = 支点在图片内的左偏移，低字节 = 支点距图片底部的偏移**；`x/y` 是支点在屏幕上的位置（不是左上角）
- `ignoreBlack` 用 **0**（真实指针表盘均如此）
- **指针图片高度不能太大**：320 px 高时手表完全不显示；≤240 px 正常。自制手形图建议支点放底部（如 `zero = (宽/2)<<8 | 12`），这样 180~240 px 的图片也能画出长指针
- 指针必须排在背景之后；预览图需要重新生成才能反映指针
- 官方机械表盘（`dial_samples/store/pT6ULSNL_60009.bin`，双圆盘）可作为指针渲染的对照样本

### 验证结果（2026-10-27）
- `AM05_S09_5260/5401/5296` + 3 个商店指针样本：重打包**字节级一致**；361 张图重编码后像素 100% 一致；文档层重打包也字节一致
- 数字模板 146,540 字节 / 指针模板 108,464 字节，均能通过自检并被手表接受
- 真机：指针模板 108,464 字节 100% 写入槽位 0 并正常显示/走动；时区、时间、实时天气、预报均收到手表 ACK

---

## 九、事故复盘（2026-10-30）：自制表盘刷入后手表无限重启

> 一句话：`AM05_S09_rolex_1.bin` 刷进 AM05_S09 后手表无限重启。**根因不在表盘内容，
> 而在图片行表的一个字段被我写错了**；更值得记的是——**我们自己的整套验证工具没能发现它**。

### 9.1 现象

- 自制表盘 `oem_make/1/AM05_S09_rolex_1.bin` 刷入后，手表反复重启（屏幕一闪一闪）。
- BLE 表现：能连上，但 `start_notify` 经常报 `Unreachable`、SESSION 握手无应答；
  偶尔能握手成功，手表会收下第一块 1018 字节并回 `status=1 errcode=4`，随后断连。
- 后期手表甚至从蓝牙列表里完全消失（后经确认是**没电关机**，不是死机）。

### 9.2 排查过程（按排除顺序）

| 怀疑方向 | 怎么验的 | 结论 |
|---|---|---|
| 表盘内容本身坏了 | 与上一版 `rolex.bin` 逐字节 diff：22 张图里**只有预览图**不同，其余 21 张完全一致；元素表只差日期/星期两个 x/y | 排除 |
| 文件超过 512KB 写爆槽位 | 翻官方商店表盘体积，最大的 `FA1PJcRE_10014.bin` 有 **941,340 字节** | 排除（但留下教训，见 9.7） |
| 元素排布越界导致越界写 | 官方样本同样"越界"（多图元素本来就是按格铺排，运行时只显示其中几张） | 排除 |
| 预览图编码异常 | 与旧版预览行表逐项比对，结构一致 | 排除 |
| **图片行表的 flag 字段** | 对 20+ 份官方商店表盘**逐行核对**行表字段 | **真凶** |

### 9.3 真凶：`flag` 是 64K 回绕次数，不是布尔值

官方约定（已在多份商店表盘上实测确认）：

```
行表项 a_k = 该行起始偏移 mod 65536          (pos & 0xffff)
行表项 b_k = (行长 << 5) | 回绕次数          低 5 位 = pos >> 16
```

实例：某行起始偏移 131518 = 2×65536 + 446 → `a_k = 446`、`flag = 2`；
偏移 65618 → `flag = 1`；偏移 65378 → `flag = 0`。

我们原来写的是：

```python
flag = 1 if pos >= 0x10000 else 0     # ❌ 只区分"有没有超过 64K"
```

**后果链**（凡图片超过 128KB 的表盘必中，466×466 背景图必然超过）：

```
第 128K 之后的行 → flag 应为 2/3/4，我们写成 1
   → 固件按 a_k + flag×65536 取行，指向错误偏移
   → 渲染出乱图 → 表盘任务崩溃 → 看门狗复位 → 无限重启
```

为什么官方表盘一直没出事：商店表盘的图片要么小于 128KB，要么本来就是官方编码器写的
（flag 正确）。**只有自制表盘会中招。**

### 9.4 为什么整套工具链没拦住（本次最值得记的一条）

我的解码器是"顺序推进"读的（`pos = ts; pos += ln`），**根本不看 `a_k`/`flag`**，
所以：解码永远成功 → 像素永远一致 → 验证永远通过。

也就是说，`verify.py` 的三项验证本质是**"自己解自己"的同源往返比对**：
只要编码和解码错得一致，它就发现不了。**同源错误必须靠"按官方约定反向核对字段"来兜底。**

落地措施：

```python
# watchface_codec.check_row_tables(data)  → 逐行核对 a_k == pos & 0xffff
#                                         且 flag == pos >> 16
# verify.py 第 [0] 项：打包后自动跑这项，任何不符直接 FAIL
```

### 9.5 修复清单

| 文件 | 改动 |
|------|------|
| `watchface_codec.py` `encode_image()` | `flag = 1 if pos >= 0x10000 else 0` → `flag = pos >> 16` |
| `watchface_codec.py` | 新增 `check_row_tables()`（逐行核对偏移/回绕计数/尾部填充） |
| `verify.py` | 新增第 [0] 项行表合规校验（原三项 → **四项**） |
| `WatchFaceStudio/Codec/WatchFaceCodec.cs` | 同一个 bug，一并修复；`dotnet build` 通过 |
| `FORMAT.md` | 订正行表字段说明（原文把 flag 记成"bit0 布尔"，正是误解来源） |
| 全部自制表盘 | 重新打包，17 个 bin 全部 **4/4** 校验通过 |

### 9.6 手表恢复实况（设备已崩溃时怎么救）

| 手段 | 效果 |
|------|------|
| 常规 `send_ble.py` | 连上即掉，`start_notify` 报 `Unreachable`（UI 崩溃把 BLE 任务饿死了） |
| **裸写 GATT 帧**（不订阅通知，直接 `write_gatt_char`） | ✅ 能在重启间隙连上并存活 4~8 秒，用它下发 `WATCH_FACE/DELETE`（key 0x0701，keyflag 0x30，payload=[槽位]） |
| `WATCH_FACE_SWITCH` / `WATCHFACE_ID` / `WATCHFACE_INDEX` 轮询 | 切内置表盘，效果不确定 |
| **断点续传**（`flash_resume.py`） | 手表应答里的 `completed` 就是它的写入位置，重连后接着写；实测每轮都停在第 1018 字节（擦闪存期间设备重启） |
| **应急小表盘**（`make_rescue_face.py`，11KB 纯色） | 先用一张渲染正常的表盘占位，设备脱离崩溃循环后再刷正式表盘 |
| 200 轮自动重试（`auto_restore.py`） | 握手偶尔成功，但传输始终被重启打断——**BLE 窗口只有 1~8 秒，物理上塞不进一次完整传输** |

**最终结论：这类"设备自己把自己搞崩"的情况，纯 BLE 救不回来，必须人工介入一次**——
长按电源键重启，或用官方 APP 下发任意表盘冲掉槽位 0 的坏文件。

### 9.7 附带教训

1. **体积红线**：真机验证过的最大表盘是 438,948 字节（官方 5296）。自制表盘的
   466×466 背景图 RLE 后普遍 300KB+，再加 280×280 预览（120KB+）很容易冲到 520KB+
   ——一旦超出槽位容量，槽位会被写坏，表盘再也起不来。
   **对策**：新增 `slim_preview.py`，所有自制表盘预览统一缩到 160×160，
   体积全部压到 500KB 以内（1 号 443KB / 2 号 500KB / 3 号 411KB / 4 号 469KB …）。
   预览只是 APP 表盘列表的缩略图，160×160 绰绰有余。
2. **自证式验证有盲区**：任何"用同一套代码解自己编的东西"的校验，都挡不住同源错误。
   格式类逆向项目，必须额外写一条**按官方约定反向核对字段**的检查。
3. **文档里的"想当然"会变成 bug**：FORMAT.md 里那句「flag bit0 = 1 表示该行起始偏移
   ≥ 65536」写得越自然，代码就错得越彻底。逆向出来的字段，**必须在多份官方样本上
   交叉验证再写进文档**。

### 9.8 下次做自制表盘的检查清单

- [ ] 图片行表用 `check_row_tables()` 核对过（`verify.py` 第 [0] 项）
- [ ] 预览图缩到 160×160，**整个 bin < 500KB**
- [ ] 指针图高度 ≤ 240px（官方样本实测：320px 完全不显示）
- [ ] `zero` 字段：高字节=支点距左边，低字节=支点距**图底**
- [ ] 用 `slim` 版先刷，再刷正式版（传输时间短，中断概率低）
- [ ] 真机上确认显示正常后，再去刷下一个表盘


### 9.9 第二个坑（2026-10-30 晚）：脚本"没连上却显示推送完成"

继 `flag` 之后，同一天夜里在真机上又挖出一个更隐蔽的假成功。

**现象**：脚本打印"已经推送完成"，但手表一个字节都没写进去。

**根因**：`WatchFaceSender.send_stream()` 旧实现只要手表回报的
`completed >= total` 就返回成功。而这块表在 `status=1 errcode=3/4/5` 时
**同样会把 completed 报成 total** —— 一帧错误应答被当成推送完成。
更糟的是它连带着让上层以为"已经刷好了"，掩盖了真正的问题。

**怎么确认的**：
1. 写回归测试 `test_send_stream.py`（6 项），并用 git 里的旧版跑同一套：
   第 1 项直接 FAIL —— 旧实现在"手表全程报错"时返回 3072 表示成功。
2. 翻官方 logcat：一次健康推送 269492 字节，**266 帧全部 status=0/errcode=0**。
3. 反编译 `BleConnector.handleData`：APP **只在 status==0 时才发下一包**，
   status≠0 就清 stream 并向上报失败 —— 所以 status≠0 = 拒绝，不是忙。

**曾经以为的"第三个坑"，已被证伪（同夜稍后）**：一度以为流帧首字节 `type` 不能填 0
（`probe_types.py` 试出"0/4/8 被拒、1/2/5/6/9/10 被接受"）。随后 `probe_noise.py`
把同一个帧连发 24 次，回应是严格循环的 `4,0,0,3` —— **status/errcode 是旋转计数器，
与 type、size、内容无关**。那张表只是 4 周期在"每 type 一帧"时的投影。
教训记在下面第 5 条：单帧的状态码不能当证据。

**修复**：
- `send_stream()` 只负责把字节送进去，返回 ≠ 成功；`clean=True` 才表示会话内收到 status=0 收满
- 新增 `send_ble.verify_applied()`：断开 → 等 8~12 秒 → 重连握手 → 静观 20~25 秒，断线即判失败
- `watch_and_restore.py` / `flash_watch.py` / `run_send` 全部改成"必须离线核实通过才算成功"，
  且每步失败都打印**具体阶段**（建立连接 / MTU 协商 / 订阅通知 / 会话握手 / 写入 / 离线核实）
- `push()` 补上 MTU 协商（23→512）；忙帧有进展时也留日志，避免再出现"看不见进度"的假象
- 崩溃循环里每轮只能写约 25 帧（25KB）且每次重连从头开始，大文件先瘦身

**第五条教训（最容易被骗的一条）**：
- 单帧的 status/errcode 可能是噪声（实测是 4 周期旋转），**不能据此判断写入是否被接受**
- 要确认"真的写进去了"，只能靠能复现的旁证：重连后进度是否保留、
  或 `verify_applied()` 离线核实（重连握手 + 观察期不掉线）

**检查清单补充**：
- [ ] 别用"每槽位发一帧"的方式试探协议（会被旋转计数器骗出一张假表）；
      要先把**同一个帧**连发若干次，确认状态码稳定后再谈结论
- [ ] 只有"会话内确认收满 + 离线核实通过"才能算刷成功

### 9.10 第三个坑（2026-10-30 深夜）：bleak 的"幽灵设备"，以及被它污染的一批结论

这是本次事故里**最贵的一个坑**：它不只会让脚本失败，还会让脚本
**一本正经地给出错误结论**，而我们拿着错误结论去写文档、去定方案。

**现象**：`BleakScanner.find_device_by_address()` 返回一个 `name=None` 的设备；
`client.connect()` 也"成功"；但 `start_notify()` 必定抛：

```
OSError:      [WinError -2147023673] 操作已被用户取消。
BleakError:   Could not start notify on 0007: Unreachable
```

**根因**：Windows 版 bleak 会返回**缓存中的历史设备**。手表那会儿根本没在广播，
我们却"连"上了它。这种连接上做的任何读写都是空转，
**"没收到应答"被我们记成了"固件没实现这条命令"**。

**判据（以后一律照做）**：

1. 真机在线时广播名是 `S09`；`name=None` 的一律当幽灵丢弃。
2. 只用 `BleakScanner` 的**回调**模式，收到目标广播就**立刻**连。
   不要用 `discover(timeout=N)` 先攒 N 秒再连 —— 手表重启周期实测约 7.5 秒，
   攒 8 秒拿到的那条广播早就过期了，连上去必是幽灵。
3. 连上后必须 `start_notify` 成功，且用 **`client.is_connected`** 主动轮询
   静观若干秒，才算"这条连接可信"。

**⚠️ 别用断连回调验活**：`set_disconnected_callback` 在手表静默断链时
**不一定及时触发**。本次就因为它误判出"静默连接存活 120 秒"，
差点得出"手表没在重启、是我们写入触发崩溃"的错误结论；
换成 `is_connected` 轮询后立刻测出真值 —— **静默连接 7.7 秒就断**。
（`is_connected` 直接读 WinRT `GattSessionStatus`，可信。）

**被这条坑污染、现已更正的结论**：

| 旧结论（错） | 实测真值 |
|---|---|
| 固件只实现 UPDATE，DELETE/RESET 无应答，路由 C 不可行 | `WATCH_FACE/DELETE`(flag 0x30)、`RESET`(0x40) **都应答**；`FACE_ID/READ`、`FACE_INDEX/READ`、`SWITCH/READ` 也都有应答（0 字节） |
| 写入不落盘、每次重连从 0 开始 | 需重测（旧数据同样不可信） |

**工具**：这些判据已固化进 `liveconn.py` 的 `wait_for_ad()` / `acquire()`，
新脚本一律走它，不要再各自手写建连。

### 9.11 写入通道的实测带宽（2026-10-30）

| 方式 | 实测 | 备注 |
|---|---|---|
| `response=True` + 每帧等手表应答（旧 `send_stream`） | 约 25 KB / 窗口 | 瓶颈在 ATT 回执往返，不是固件 |
| `response=False` 无应答狂灌 | 172 KB / **0.98 秒**（175 KB/s） | `NUS_TX` 属性确认支持 `write-without-response` |
| 但狂灌的**有效**吞吐 | 只认下约 5 KB | 灌太快把手表 RX 缓冲冲垮，170 帧里只回了 5 帧进度（completed 每帧 +1018） |

**结论**：不能狂灌，要**发一帧等一帧的可控节奏**；也不能太慢，窗口只有 ~7 秒。
单窗口能"被手表确认收下"的量约 25 KB 量级，所以救援表盘要尽量小
（7~11 KB 的自制小盘可以在一个窗口内灌完）。

**窗口的硬约束**：手表约 **7.5 秒重启一次**（静默连接实测 7.7s 断，
被动监听广播也看到 3.5~16 秒的周期性空窗）。任何需要跨窗口续传的方案，
前提是进度能跨窗口保留 —— 这点尚未证实。

### 9.12 已验证救砖流程（2026-11-01 真机）

§9.6 下结论说"纯 BLE 救不了、必须人工介入"，但没说清"人工介入"具体怎么操作。
下面是**在真机上完整跑通**的流程，比 9.6 里那些 BLE 硬推可靠得多，下次直接照做。

**进入恢复模式（关键前提）**
- 把手表**放在充电座上充电**，同时**长按侧键 / 电源键 15 秒以上**。
- 之后手表会广播一个与日常不同的蓝牙地址 **`EC:B1:D6:00:50:F8`**（广播名 `BT_ECB1D60050F8`），
  这是一个**稳定可连接**的恢复地址，区别于崩溃循环的 S09 主地址 `C0:08:B5:D8:7C:4C`。
- 该地址在"充电 + 长按 15s"后稳定出现，手机 / 电脑都能扫到（普通 BLE 工具连上后
  GATT 枚举会卡死，见 9.10；官方 APP 走自己的通道能正常连）。

**恢复步骤（按序）**
1. 用**官方 APP**（`com.sma.jps_fit`）连接 `EC:B1:D6:00:50:F8`。
2. 在 APP 里**解绑手表**（设备解绑 / 取消绑定）。
3. 解绑后手表**不再无限重启**——崩溃循环被解除。
4. 手表上**下滑**出控制中心，进入**手表设置 → 恢复出厂设置**。
5. 恢复出厂后，**自定义（坏）表盘被清除**，手表回到正常状态。

**要点**
- 这是目前**最省事、最可靠**的救砖方式：不必自己逆向协议，也不必在 7.5 秒窗口里抢推表盘。
- 恢复出厂会清掉所有自定义表盘与绑定关系，但能彻底干掉槽位 0 的坏文件——那正是崩溃根因。
- 本次真机恢复**没有走固件刷写（"固件修复"菜单）**，而是"APP 解绑 + 手表恢复出厂"，
  说明坏表盘导致的崩溃靠清零绑定状态 + 恢复出厂即可解开，不必重刷固件。
- 若以后要做真正的固件升级，仍走 `firmware_repair.py` 的 NUS 流 `OTA_FILE=0x070D` 通道；
  `EC:B1` 的 SiFli DFU GATT 服务 UUID 已在 `apk_extracted/classes5.dex` 的
  `com/sifli/siflidfu/constants/SerialTrans` 确认
  （`SERIAL_TRAM_SERVICE=00000000-0000-0000-6473-5f696c666973`、
   `SERIAL_TRAM_DATA=00000000-0000-0200-6473-5f696c666973`），
  Windows 上 `get_gatt_services_async` 对该 bootloader 会挂起，需 Bleak
  `winrt={"use_cached_services": False, "address_type": "random"}` 才能枚举。

## 十、固件修复 / UI 修复（2026-10-31、2026-11-02）

菜单里这两项都已逆向并用 `firmware_repair.py` 复刻，**细节全部写在 `FIRMWARE_REPAIR.md`**，
这里只留三条最容易记错的：

- **两条功能共用同一套流协议**，只差 key：固件 `OTA_FILE=0x070D`、UI 包 `UI_FILE=0x0705`
  （`--pack ui`）；官方 RCSP 那条通道只在手表处于升级模式时才应答，正常固件走不通。
- **UI 包按固件版本精确匹配**：`latest_ui` 的 `firmwareVersion` 必须传设备上那串完整版本
  （`AC05W_C035_S09_V2_V202`），传 `0` 返回空数组——这点和固件接口恰好相反。
- **UI 包版本读不回来**（`0x0217` 恒空 ACK），官方 APP 自己也只判 `completed==total`，
  所以刷 UI 包的成败只能靠"流收满 + 重连稳定性"，不要拿空 ACK 当证据。
- C# **Studio 已内置同样四项能力**（查固件、查 UI 包、刷固件、刷 UI 包，外加绑定/解绑）（GUI 交互未真机验证），
  与 Python 侧共用同一份协议结论；设计与实施计划见
  `docs/superpowers/plans/2026-11-02-studio-maintenance.md`。

