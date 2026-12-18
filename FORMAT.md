# AM05_S09 表盘 bin 文件格式（逆向分析结果）

适用文件：`AM05_S09_*.bin`（手表商店表盘，由服务器生成，APP 原样下发）。
所有多字节整数均为**小端**，颜色为**字节交换的 RGB565（即大端 u16）**，
与 SiFli 平台 `reorder_color_byte_as_asic` 约定一致。

## 一、容器结构

```
偏移   大小   含义
0      u16    图片总数 totalImages (= 各元素 count 之和)
2      u16    0x0200 | 元素个数
4      u32    dataStart (图片数据区起始偏移)
8      u16    0
10     u16    预览图宽 (280)
12     u16    预览图高 (280)
14     u16    0
16     u16    0
18     ..     元素表: (N-1) × 20 字节 + 最后 6 字节
..     ..     尺寸表: totalImages × u32 (每项都是 4 的倍数)
..     ..     图片数据: 从 dataStart 起, 按元素顺序连续排列
```

### 元素表条目（前 N-1 个，20 字节）

```
u8  count        图片数
u8  type         元素类型; bit7=1 表示图片带 alpha 通道
u8  gravity
u8  ignoreBlack
u16 0
u32 blockEnd     该元素图片块在文件中的结束偏移
u16 endImageIdx  该元素最后一张图在尺寸表中的结束下标(不含)
u16 w, u16 h, u16 x, u16 y
```

最后一个元素只有 6 字节：`[count][type][gravity][ignoreBlack][u16 0]`。

**注意**：条目 k 的 `w/h/x/y` 描述的是**元素 k+1 的图片**的几何
（例：条目 0 写 466×466@(0,0)，对应的是元素 1 背景；元素 0 是预览图无几何）。
这是原始服务器格式的排布方式，保持原样读/写即可。

### 已见元素类型

| type | 含义（推断） | 例子 |
|------|--------------|------|
| 0x01 | 预览图 280×280 | 单张 |
| 0x02 | 背景 466×466 | 单张 |
| 0x07/0x08/0x09/0x0a | 数字 0-9 字形组 | 10 张 |
| 0x0c | 两态图 (如 AM/PM) | 2 张 |
| 0x0d | 星期文字 SUN..SAT | 7 张 |
| 0x0e/0x0f/0x21 等 | 其他字形组 | — |
| bit7 | 图片带 A8 alpha 通道 | |

## 二、图片数据格式（逐行 RLE）

每张图片 = 行表 + 逐行压缩数据，整体补 `0x00` 到 4 字节对齐。

### 行表

```
[u16 ts][u16 b0] + (n-1) × [u16 a][u16 b]     其中 n = ts/4 = 图片高度
```

- 行 k 的字节长度 = `b_k >> 5`，**回绕计数 = `b_k & 31`**
- `a_k` = 行 k 起始偏移 **mod 65536**（图片超过 64K 时回绕）
- **⚠ flag（`b_k & 31`）= 该行起始偏移的 64K 回绕次数，即 `pos >> 16`，不是 0/1 布尔**
  - 例：某行起始偏移 131518 (= 2×65536 + 446) → `a_k = 446`，`flag = 2`
  - 固件按 `a_k + flag×65536` 取行；**flag 写错会取到错误偏移的行数据**，
    轻则花屏，重则读到越界数据触发看门狗重启（自制表盘曾因此无限重启）
  - 已在多份官方商店表盘（`dial_samples/store/*`，图片 150~170KB，flag 出现 2）实测确认
- 解码时按 `b_k` 顺序推进（从偏移 ts 开始）即可，`a_k`/flag 仅作校验；
  `watchface_codec.check_row_tables()` 会逐行核对这条约定

### 行内记录（无 alpha，元素 type < 0x80）

```
[0x80|n][u16 color_BE]     游程: n 个相同像素 (n = code & 0x7f)
[n][n × u16 color_BE]      原始: n 个像素字面量
```

### 行内记录（带 alpha，元素 type ≥ 0x80）

```
[0x80|n][u8 A][u16 color_BE]     游程
[n][n × (u8 A, u16 color_BE)]    原始, 每像素 3 字节, alpha 在前
```

每行所有记录的像素数之和 = 图片宽度。

## 二·补充、指针元素（2026-10-27 真机验证）

指针元素类型：`0x03` 时针、`0x04` 分针、`0x05` 秒针（bit7 仍置 1，即 `0x83/0x84/0x85`）。

图片数据不走行 RLE，而是**未压缩 A8 + RGB565**：

```
行步长 stride = align4(w * 3)
共 h 行，每像素 3 字节: [u8 A][u16 color565 BE]，行尾补 0
全透明像素建议写 A=0, RGB565=0xFFFF（与官方表盘一致）
blob 大小必须等于 stride * h
```

元素几何：

- `w/h` = 指针图片宽高
- `x/y` = **支点在屏幕上的位置**（不是左上角）
- 元素条目的 `zero` 字段（u16）：**高字节 = 支点在图片内的左偏移，低字节 = 支点距图片底部的偏移**
  - 例：官方秒针 `zero=0x0D03`（图 26×166）→ 支点 (13, 163)，即底部中心
  - 手形图建议支点放底部：`zero = ((w/2)<<8) | 12`
- `ignoreBlack = 0`（官方指针均如此）
- **指针图高度必须 ≤ 240 px 左右**：实测 320 px 高时手表完全不显示指针，180~240 px 正常
- 元素顺序需在背景之后；最后一个元素的几何由前一条目提供

## 三、工具

```bash
# 解包: bin -> 目录 (PNG + config.json + raw 原始块)
python unpack.py AM05_S09_5401.bin unpacked_5401

# 打包: 目录 -> bin (未修改的图用 raw 原始数据, 修改过的自动重编码)
python pack.py unpacked_5401 new_5401.bin

# 一键验证 (字节级 round-trip / 重编码像素一致 / 编辑流程)
python verify.py AM05_S09_5401.bin AM05_S09_5296.bin
```

## 四、蓝牙发送协议（逆向自 APK smable3 库）

**BLE GATT**（Nordic UART 服务）：
- 服务：`6e400001-b5a3-f393-e0a9-e50e24dcca9e`
- 写（手机→手表）：`6e400002-b5a3-f393-e0a9-e50e24dcca9e`
- 通知（手表→手机）：`6e400003-b5a3-f393-e0a9-e50e24dcca9e`

**帧格式**（帧可跨多个 BLE 写分片，按长度+CRC 重组）：
```
u8  0xAB        magic
u8  flags|0x01  bit0=1 恒定; bit4(0x10)=应答帧; bit5(0x20)=NACK
u16 BE          len = payload + 3
u16 BE          crc16 = CRC-16/ARC (多项式 0xA001 反射, init 0), 覆盖 cmd..payload
u8  cmd         = key >> 8
u8  key         = key & 0xff
u8  keyflag     UPDATE=0, READ=0x10, CREATE=0x20, DELETE=0x30
u8[] payload
```

**关键 key**：SESSION=0x0302（**必须先握手**）、WATCH_FACE=0x0701、DEVICE_INFO=0x023e。

**连接流程**（logcat 实测）：
1. 连接 → 订阅 6e400003 通知 → MTU 交换到 512
2. **发送 `SESSION/CREATE`：payload = `FF FF FF FF`**，手表应答 payload `[00]` = 成功
   （不做这步手表不回应任何请求！）
3. 之后正常读写（同步时间、发表盘等）

**表盘流传输**（watch face 分块滑动窗口）：
1. 手机发 `WATCH_FACE/UPDATE`，payload = `[槽位u8][文件总长 u32 BE][本次偏移 u32 BE][数据块]`
2. 手表应答同 key，payload = `[status<<4|errcode][total u32 BE][completed u32 BE]`
3. status≠0 出错；否则从 `completed` 偏移发下一块，`total==completed` 完成
4. 分块大小 = 手表通过 DEVICE_INFO 报告的 ioBufferSize（实测本表为 **1018**）；
   帧可超过 MTU，按 MTU-3 分多次写入手表会重组

**DEVICE_INFO (0x023e) READ 应答 payload**：
`u32 BE id` + `u16 BE × N 支持的key` + `0x00` + `5 个 0 结尾字符串
(bleName/bleAddress/platform/prototype/firmwareFlag)` + `u8 agpsType` + `u16 BE ioBufferSize` + ...

### 时间 / 时区 / 天气（2026-10-27 真机 ACK）

| key | keyflag | payload |
|-----|---------|---------|
| TIME `0x0201` | UPDATE `0x00` | 6 字节：年-2000, 月, 日, 时, 分, 秒（各 u8） |
| TIME_ZONE `0x0202` | UPDATE | 1 字节：UTC 偏移 / 15 分钟（s8，如 UTC+8 → 32） |
| HOUR_SYSTEM `0x020E` | UPDATE | 1 字节：0=24 小时制，1=12 小时制 |
| WEATHER_REALTIME `0x0404` | UPDATE | 6 字节 BleTime + 10 字节 BleWeather = **16 字节** |
| WEATHER_FORECAST `0x0405` | UPDATE | 6 字节 BleTime + 3×10 字节 BleWeather = **36 字节** |

BleTime 与上表 TIME 相同。BleWeather（10 字节）：
`i8 当前温度, i8 最高温, i8 最低温, i8 天气码, i8 风速(km/h), i8 湿度%, i8 能见度(km), i8 紫外线, i16 LE 降水量(mm)`。
预报的 3 个 BleWeather 用最高/最低温，当前温度填 0。

天气码（APK 常量）：OTHER=0, SUNNY=1, CLOUDY=2, OVERCAST=3, RAINY=4, THUNDER=5,
THUNDERSHOWER=6, HIGH_WINDY=7, SNOWY=8, FOGGY=9, SAND_STORM=10, HAZE=11。
APP 的映射表把 OpenWeatherMap 风格代码（200-804）转换为上表；C# 版用 Open-Meteo WMO 代码做等价映射。

## 五、验证结论

- `AM05_S09_5401.bin`：51 张图全部解码成功；解包→打包(raw) **字节级一致**；
  全部重编码后再解码，像素 100% 一致。
- `AM05_S09_5296.bin`：79 张图（含 alpha 通道字形、>64K 回绕图片）全部解码成功；
  解包→打包(raw) **字节级一致**；重编码后像素 100% 一致。
- 封面对比：下载官方 txt 中的封面 URL 与解码出的背景图逐像素比对，
  确认颜色为字节交换 RGB565（93.6% 严格/近似匹配，其余为封面有损压缩差异）。
