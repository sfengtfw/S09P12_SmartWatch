#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""AM05_S09 固件修复 / UI 修复 —— 复刻官方 APP (com.sma.jps_fit) 的「固件修复」「UI修复」。

原理（全部来自 APK 反编译 + 真机协议帧核对）:
--------------------------------------------------------------------------
入口: 设置 → 固件修复 → FirmwareRepairSearchActivity
      → FirmwareRepairJActivity (杰理分支; 有 fileUrl2 时走 J2)
  1) POST {BASE_URL}/ble_firmware_version/latest
     body: bleName / flag(=固件标识 AC05W_C035_S09_V2) / version / macAddress
           / projectId=66 / uiPackVersion / androidVersion / appPlatform=0 / valid
     返回 FirmwareVersion{fileName,fileSize,fileUrl,version,...}，下载 .ufw
  2) 用杰理 OTA SDK (com.jieli.jl_bt_ota) 刷写，通道是 RCSP BLE 服务:
       服务 0000ae00 / 写 0000ae01 / 通知 0000ae02
  3) 「修复地址」= 原 MAC + 1 (UtilsKt.OLxO: 去冒号当十六进制 +1 再格式化)

RCSP 帧:  FE DC BA | type | op | len(u16 BE) | data[len] | EF
  命令(type=1,需要应答→0xC0):  data = [sn][param...]      (op==1 时多一个 xmOp)
  应答(type=0):                data = [status][sn][param...](op==1 时多一个 xmOp)

升级时序（设备反向拉取, 手机只负责应答）:
  GetTargetInfo(0x03)              → 设备信息(版本/bleAddr/是否双备份…)
  GetUpdateFileOffset(0xE1)        → FileOffset{offset,len} (要回灌的文件片段)
  InquireUpdate(0xE2)              → param = file[offset:offset+len] 或 [priority]; 回 1 字节 0=可升级
  EnterUpdateMode(0xE3)            → 回 1 字节 0=已进入
  {设备主动} FirmwareUpdateBlock(0xE5)  param = [offset u32][len u16]
       → 手机用 [status=0][sn][file[offset:offset+len]] 应答
       → offset==0 && len==0 表示"要完了": 空应答后发 FirmwareUpdateStatus(0xE6)
  FirmwareUpdateStatus(0xE6)       → 1 字节: 0=成功, 0x80=bootloader 下载完成(继续)
  RebootDevice(0xE7)               → param [0]

用法:
  python firmware_repair.py --scan                     # 看手表/OTA 地址在不在
  python firmware_repair.py --info                     # 只读探测(GetTargetInfo)
  python firmware_repair.py --fetch                    # 查最新固件并下载
  python firmware_repair.py --file firmware/xxx.ufw --flash    # 刷写(会二次确认)
  python firmware_repair.py --fetch --flash            # 一条龙

  UI 修复(官方菜单里的另一项, 走 NUS 流 key 0x0705):
  python firmware_repair.py --pack ui --fetch                  # 查/下 UI 包
  python firmware_repair.py --pack ui --fetch --flash          # 下载并修复

安全提示:
  * OTA 中断可能让手表停留在升级模式，请保证电量充足、手机蓝牙关闭。
  * 刷写前工具会打印固件版本与设备信息，必须加 --yes 或交互确认才会写。

两条刷写通道 (2026-10-31 真机实测):
  --method nus   走厂商 NUS 流 (key 0x070D OTA_FILE, 和发表盘同一套流协议)。
                 这是 APP 里 FirmwareUpgradeJSmaActivity 的"正常升级"路径,
                 本机固件正常应答 —— 默认。
  --method rcsp  走官方"固件修复"的杰理 RCSP OTA (AE00/AE01/AE02, 设备反向拉块)。
                 正常固件不应答 RCSP; 只有手表处于升级模式(长按开关键 20 秒,
                 或 OTA 失败停在 bootloader)时才可用, 地址通常是 MAC+1。

UI 修复 (--pack ui) 原理 (2026-11-02 APK + 真机核对):
  UiRepairSmaActivity: 上一步页面查 latest_ui → 存 SPUtils(ExtraPackageData)
    → initView 自动 downloadUiPage() 下载到 APP 私有目录
    → 点击后 upgrade$1: BleConnector.sendStream(BleKey.UI_FILE, file)
  即"把整包 UI 资源当文件流重发一遍", 与表盘/固件共用 sendStream,
  key = UI_FILE = 0x0705 (BleKey 枚举 value 1797)。只有 NUS 这一条通道。
  接口 POST {BASE}/ble_extra_pack_version/latest_ui
    body: bleName / flag / firmwareVersion / valid=Y
    返回数组, APP 取第 0 项。firmwareVersion 必须是设备上那串完整版本
    (UI 包按固件版本精确匹配; 传 "0" 返回 data=[], 与固件接口相反)。
  成功判据: 官方只判 onStreamProgress 里 completed==total 就 finish,
    并在收尾/掉线时 BleCache.remove(UI_FILE) 清手机侧缓存版本 —— 它从不回读
    UI 版本。真机实测 UI_PACK_VERSION=0x0217 恒空 ACK(空 ACK ≠ 支持),
    所以本工具的判据 = 流 clean=True + 一次独立重连稳定性观察。
  包 11.26MB, 实测流速 ~4-9KB/s ⇒ 20-45 分钟, 故 --max-seconds 默认 5400。
"""
import argparse
import asyncio
import json
import os
import re
import struct
import sys
import time
import urllib.parse
import urllib.request

from bleak import BleakClient, BleakScanner

# ---------------------------------------------------------------- 常量

RCSP_SERVICE = '0000ae00-0000-1000-8000-00805f9b34fb'
RCSP_WRITE = '0000ae01-0000-1000-8000-00805f9b34fb'
RCSP_NOTIFY = '0000ae02-0000-1000-8000-00805f9b34fb'
DEVICE_NAME_CHAR = '00002a00-0000-1000-8000-00805f9b34fb'

DEFAULT_ADDR = 'C0:08:B5:D8:7C:4C'
DEFAULT_NAME = 'S09'
DEFAULT_FLAG = 'AC05W_C035_S09_V2'
DEFAULT_FW_VERSION = 'AC05W_C035_S09_V2_V202'
DEFAULT_API = 'https://ceshi.smawatch.cn/kotlinweb'

# 命令字 (com.jieli.jl_bt_ota.constant.Command)
CMD_DATA = 0x01
CMD_FEATURE_MAP = 0x02
CMD_GET_TARGET_INFO = 0x03
CMD_DISCONNECT_CLASSIC = 0x06
CMD_NOTIFY_COMM_WAY = 0x0B
CMD_SETTINGS_MTU = 0xD1
CMD_GET_DEV_MD5 = 0xD4
CMD_GET_FILE_OFFSET = 0xE1
CMD_INQUIRE = 0xE2
CMD_ENTER_UPDATE = 0xE3
CMD_EXIT_UPDATE = 0xE4
CMD_UPDATE_BLOCK = 0xE5
CMD_UPDATE_STATUS = 0xE6
CMD_REBOOT = 0xE7
CMD_CONTENT_SIZE = 0xE8
CMD_RCSP = 0xF0

# TargetInfo 属性号 (AttrAndFunCode)
ATTR_NAMES = {
    0: 'protocol_version', 1: 'power_up_sys_info', 2: 'edr_addr',
    4: 'function_info', 5: 'firmware_info', 6: 'sdk_type',
    7: 'uboot_version', 8: 'support_double_backup', 9: 'mandatory_upgrade',
    10: 'vid_pid', 11: 'auth_key', 12: 'project_code', 13: 'protocol_mtu',
    14: 'allow_connect', 16: 'name', 17: 'ble_addr',
    19: 'dev_support_func', 31: 'custom_version',
}

INQUIRE_RESULT = {
    0: '可以升级', 1: '低电量', 2: '固件信息错误', 3: '版本相同',
    4: 'TWS 未连接', 5: '耳机不在充电仓', 6: '设备正在 OTA', 7: '双连接冲突',
}


def log(*a):
    print(*a, flush=True)


def be16(b, off=0):
    return (b[off] << 8) | b[off + 1]


def be32(b, off=0):
    return struct.unpack_from('>I', b, off)[0]


def plus_one_addr(addr):
    """官方「修复地址」: MAC 去冒号按十六进制 +1 (UtilsKt.OLxO)。"""
    hexs = addr.replace(':', '').upper()
    val = (int(hexs, 16) + 1) & 0xFFFFFFFFFFFF
    s = '%012X' % val
    return ':'.join(s[i:i + 2] for i in range(0, 12, 2))


# ---------------------------------------------------------------- 固件查询/下载

def fetch_firmware(api, ble_name, flag, cur_version, project_id, mac, outdir,
                   timeout=30):
    """POST /ble_firmware_version/latest, 返回 (meta, local_path 或 None)。

    注意: 生产服 (api.iot-solution.net / api-c...) 对该机型返回 data=null,
    只有测试服 ceshi.smawatch.cn 有包, 所以默认用它。
    """
    body = {
        'bleName': ble_name,
        'flag': flag,
        'version': cur_version or '0',
        'androidVersion': '2.0.0',
        'appPlatform': '0',
        'macAddress': mac.replace(':', '').upper(),
        'projectId': str(project_id),
        'uiPackVersion': '0.0.0',
        'valid': '0',
    }
    bleinfo = {
        'uid': '', 'bleName': ble_name, 'flag': flag, 'pid': str(project_id),
        'bleVersion': cur_version or '0', 'mac': mac.replace(':', '').upper(),
        'pVersion': '2.0.0', 'phoneOs': 0,
    }
    url = api.rstrip('/') + '/ble_firmware_version/latest'
    req = urllib.request.Request(
        url, data=urllib.parse.urlencode(body).encode('utf-8'),
        headers={
            'accept-language': 'zh',
            'BleInfo': json.dumps(bleinfo, ensure_ascii=False),
            'Content-Type': 'application/x-www-form-urlencoded',
        })
    log('查询固件: %s' % url)
    with urllib.request.urlopen(req, timeout=timeout) as r:
        js = json.loads(r.read().decode('utf-8'))
    if js.get('code') != 0:
        raise RuntimeError('接口返回 code=%s mesg=%s'
                           % (js.get('code'), js.get('mesg')))
    data = js.get('data')
    if not data:
        raise RuntimeError('没有该机型的固件 (data=null)，'
                           '换个 --server 或检查 flag/bleName')

    os.makedirs(outdir, exist_ok=True)
    return data, _download(data, outdir)


def fetch_ui_pack(api, ble_name, flag, firmware_version, outdir, valid='Y',
                  timeout=30):
    """POST /ble_extra_pack_version/latest_ui → ExtraPackageData[]，取第 0 项。

    这是官方「UI修复」的查询 (SettingsActivity.uiRepair → DeviceInfoChecker
    .toUIRepair → UiRepairSmaActivity)。注意两点与固件接口不同:
      * `firmwareVersion` 必须传设备上那串完整版本 (如 AC05W_C035_S09_V2_V202)，
        传 "0" 会返回空数组 —— 它是按版本精确匹配的。
      * 修复路径把 `valid` 传 "Y"。
    """
    body = {'bleName': ble_name, 'flag': flag,
            'firmwareVersion': firmware_version, 'valid': valid}
    bleinfo = {'uid': '', 'bleName': ble_name, 'flag': flag, 'pid': '66',
               'bleVersion': firmware_version, 'pVersion': '2.0.0',
               'phoneOs': 0}
    url = api.rstrip('/') + '/ble_extra_pack_version/latest_ui'
    req = urllib.request.Request(
        url, data=urllib.parse.urlencode(body).encode('utf-8'),
        headers={'accept-language': 'zh',
                 'BleInfo': json.dumps(bleinfo, ensure_ascii=False),
                 'Content-Type': 'application/x-www-form-urlencoded'})
    log('查询 UI 包: %s  (%s)' % (url, body))
    with urllib.request.urlopen(req, timeout=timeout) as r:
        js = json.loads(r.read().decode('utf-8'))
    if js.get('code') != 0:
        raise RuntimeError('接口返回 code=%s mesg=%s'
                           % (js.get('code'), js.get('mesg')))
    rows = js.get('data') or []
    if not rows:
        raise RuntimeError('没有匹配的 UI 包 (data=[])，检查 --fw-version 是否为'
                           '设备上报的完整版本串 (--info 可查)')
    meta = rows[0]
    os.makedirs(outdir, exist_ok=True)
    return meta, _download(meta, outdir)


def _download(meta, outdir):
    path = os.path.join(outdir, meta['fileName'])
    if os.path.exists(path) and os.path.getsize(path) == meta['fileSize']:
        log('已存在且大小一致: %s' % path)
    else:
        log('下载 %s (%d 字节) ...' % (meta['fileUrl'], meta['fileSize']))
        tmp = path + '.part'
        urllib.request.urlretrieve(meta['fileUrl'], tmp)
        os.replace(tmp, path)
    return path


def check_ui_pack(path):
    """UI 资源包头部自检。真机包实测布局(firmware/*_ui_pack_*.bin 前 64 字节):

        0x00  'U' 'I' 0x00
        0x03  机型串, 0x00 结尾            (如 "S09_V2")
        0x13  版本串 + 打包时间戳, 连写无分隔 (如 "0.0.2" + "20260130_163405")
        之后 0xFF 填充到 0x38 起才是资源内容

    版本和时间戳连在一起是文件本身的写法, 用 `\\d+\\.\\d+\\.\\d+` 切出版本号;
    权威版本仍以服务器 latest_ui 返回的 meta.version 为准, 这里只是防拿错机型。
    """
    with open(path, 'rb') as f:
        head = f.read(64)
    if head[:2] != b'UI':
        raise RuntimeError('不是 UI 包: 头两字节 %r (应为 b"UI")' % head[:2])
    model = head[3:].split(b'\0')[0].decode('latin1')
    rest = head[0x13:0x30]
    runs = ''.join(chr(c) for c in rest if 0x20 <= c < 0x7f)
    # 第三段版本号必须惰性匹配: "0.0.2"+"20260130_163405" 连写时,
    # 贪婪的 \d+ 会把日期整串吞进版本号 (实测错成 0.0.220260130)。
    # `$` 锚定整段, 保证不会把切剩下的尾巴悄悄丢掉。
    m = re.match(r'(\d+\.\d+\.\d+?)(\d{8}_\d{6})$', runs)
    if m:
        version, stamp = m.group(1), m.group(2)
    else:
        m = re.match(r'([\d.]+)', runs)
        version, stamp = (m.group(1) if m else runs), ''
    size = os.path.getsize(path)
    log('UI 包: 机型=%s  版本=%s  打包时间=%s  大小=%d'
        % (model, version, stamp, size))
    return size


def check_ufw(path):
    with open(path, 'rb') as f:
        head = f.read(16)
        f.seek(0, os.SEEK_END)
        size = f.tell()
        f.seek(max(0, size - 64))
        tail = f.read()
    if head[:2] != b'\x5a\x5a':
        raise RuntimeError('不是杰理 .ufw: 头两字节 %s (应为 5a5a)'
                           % head[:2].hex())
    if b'JLUFW' not in tail:
        log('警告: 文件尾没找到 JLUFW 标记，仍按原样刷写')
    return size


# ---------------------------------------------------------------- RCSP 协议

class Packet:
    __slots__ = ('is_cmd', 'has_resp', 'op', 'sn', 'status', 'param')

    def __init__(self, is_cmd, has_resp, op, sn, status, param):
        self.is_cmd = is_cmd
        self.has_resp = has_resp
        self.op = op
        self.sn = sn
        self.status = status
        self.param = param

    def __repr__(self):
        return ('Packet(%s op=0x%02X sn=%d status=%d len=%d)'
                % ('cmd' if self.is_cmd else 'resp', self.op, self.sn,
                   self.status, len(self.param)))


def encode_command(op, param=b'', sn=0):
    data = bytes([sn]) + param
    type_byte = 0xC0  # bit7=命令 bit6=要应答
    return (b'\xfe\xdc\xba' + bytes([type_byte, op])
            + struct.pack('>H', len(data)) + data + b'\xef')


def encode_response(op, sn, status=0, data=b''):
    payload = bytes([status, sn]) + data
    return (b'\xfe\xdc\xba' + bytes([0x00, op])
            + struct.pack('>H', len(payload)) + payload + b'\xef')


def parse_packet(frame):
    type_byte, op = frame[3], frame[4]
    ln = be16(frame, 5)
    data = frame[7:7 + ln]
    is_cmd = bool(type_byte & 0x80)
    has_resp = bool(type_byte & 0x40)
    if is_cmd:
        sn = data[0] if ln >= 1 else 0
        idx, status = 1, 0
    else:
        status = data[0] if ln >= 1 else 0
        sn = data[1] if ln >= 2 else 0
        idx = 2
    if op == CMD_DATA and ln > idx:
        idx += 1  # xmOpCode
    return Packet(is_cmd, has_resp, op, sn, status, bytes(data[idx:]))


def extract_packets(buf):
    """从粘包缓冲里切出完整帧; 就地消费 buf。"""
    out = []
    while True:
        i = buf.find(b'\xfe\xdc\xba')
        if i < 0:
            if len(buf) > 2:
                del buf[:-2]
            break
        if i:
            del buf[:i]
        if len(buf) < 8:
            break
        ln = be16(buf, 5)
        total = 8 + ln
        if len(buf) < total:
            break
        if buf[total - 1] != 0xEF:
            del buf[:3]  # 假帧头, 继续找
            continue
        frame = bytes(buf[:total])
        del buf[:total]
        out.append(parse_packet(frame))
    return out


class Session:
    """一条 RCSP 连接: 收发、SN、命令/应答匹配、设备反向命令处理。"""

    def __init__(self, client, logf=log):
        self.client = client
        self.log = logf
        self.buf = bytearray()
        self.pending = {}
        self.inbox = asyncio.Queue()
        self.command_handler = None
        self.chunk = 20
        self.lock = asyncio.Lock()
        self.worker = None
        self.sn = 0x2A
        self.rx_packets = 0
        self.tx_frames = 0
        self.allow_pair = True
        self._pair_tried = False

    async def start(self):
        await self.client.start_notify(RCSP_NOTIFY, self._on_notify)
        self.chunk = max(20, (getattr(self.client, 'mtu_size', 23) or 23) - 3)
        self.log('已订阅 %s, MTU=%s (写入分片 %d)'
                 % (RCSP_NOTIFY, getattr(self.client, 'mtu_size', '?'),
                    self.chunk))
        self.worker = asyncio.create_task(self._run())

    def _on_notify(self, _sender, data):
        self.buf += data
        for pkt in extract_packets(self.buf):
            self.rx_packets += 1
            self.inbox.put_nowait(pkt)

    async def _run(self):
        while True:
            pkt = await self.inbox.get()
            try:
                if pkt.is_cmd:
                    if self.command_handler is not None:
                        await self.command_handler(pkt)
                    else:
                        self.log('  ?? 未知命令 %r' % pkt)
                else:
                    key = (pkt.op, pkt.sn)
                    fut = self.pending.pop(key, None)
                    if fut and not fut.done():
                        fut.set_result(pkt)
            except Exception as e:  # 单帧处理失败不能拖死整条连接
                self.log('  !! 处理 %r 出错: %r' % (pkt, e))

    def next_sn(self):
        self.sn = (self.sn + 1) & 0xFF
        return self.sn

    async def _write_chunk(self, data):
        """写一个 ATT 分片。

        AE01 可能要求配对/加密后再写 (官方 SDK 连接后会 bond, 见
        BluetoothBle.startBleBond), 未配对时手表回 Write Not Permitted;
        另外部分固件的写特征只允许 write-without-response。这里逐级回退。
        """
        try:
            await self.client.write_gatt_char(RCSP_WRITE, data, response=True)
            return
        except Exception as e:
            msg = str(e)
            denied = ('Not Permitted' in msg or 'not permitted' in msg
                      or 'Insufficient' in msg or 'Authentication' in msg)
            if not (denied and self.client.is_connected):
                raise
            if self.allow_pair and not self._pair_tried:
                self._pair_tried = True
                self.log('写 AE01 被拒(多半需要配对/加密), 尝试系统配对 ...')
                try:
                    await self.client.pair()
                    self.log('配对完成')
                except Exception as e2:
                    self.log('配对失败: %r' % e2)
                await asyncio.sleep(0.5)
                try:
                    await self.client.write_gatt_char(RCSP_WRITE, data,
                                                      response=True)
                    return
                except Exception:
                    pass
            await self.client.write_gatt_char(RCSP_WRITE, data, response=False)

    async def _write(self, frame):
        async with self.lock:
            for i in range(0, len(frame), self.chunk):
                await self._write_chunk(frame[i:i + self.chunk])
                await asyncio.sleep(0.004)
            self.tx_frames += 1

    async def send_command(self, op, param=b'', timeout=5.0, retries=1):
        last = None
        for _ in range(retries + 1):
            sn = self.next_sn()
            fut = asyncio.get_running_loop().create_future()
            self.pending[(op, sn)] = fut
            try:
                await self._write(encode_command(op, param, sn))
                return await asyncio.wait_for(fut, timeout)
            except asyncio.TimeoutError:
                last = '超时'
                self.pending.pop((op, sn), None)
            except Exception as e:
                last = repr(e)
                self.pending.pop((op, sn), None)
                break
        raise RuntimeError('命令 0x%02X 失败: %s' % (op, last))

    async def send_response(self, op, sn, status=0, data=b''):
        await self._write(encode_response(op, sn, status, data))


# ---------------------------------------------------------------- 设备信息

def parse_target_info(param):
    """[len][type][data...] 重复; 返回 dict。"""
    info = {}
    i, n = 0, len(param)
    while i + 2 <= n:
        ln, typ = param[i], param[i + 1]
        if ln < 1:
            break
        val = param[i + 2:i + 1 + ln]
        i += 1 + ln
        info[typ] = val

    out = {}
    if 0 in info and len(info[0]) >= 1:
        b = info[0][0]
        out['protocol_version'] = '%d.%d' % (b >> 4, b & 0x0F)
    if 2 in info and len(info[2]) >= 6:
        out['edr_addr'] = ':'.join('%02X' % x for x in info[2][:6])
    if 5 in info and len(info[5]) >= 2:
        v = be16(info[5])
        out['firmware_version'] = '%d.%d.%d.%d' % (
            (v >> 12) & 0xF, (v >> 8) & 0xF, (v >> 4) & 0xF, v & 0xF)
        out['firmware_version_code'] = v
        if len(info[5]) > 4:
            out['firmware_version_str'] = info[5][2:].split(b'\0')[0].decode(
                'utf-8', 'replace')
    if 6 in info and len(info[6]) >= 1:
        out['sdk_type'] = info[6][0]
    if 8 in info:
        v = info[8]
        out['support_double_backup'] = bool(v[0]) if len(v) > 0 else False
        out['need_bootloader'] = bool(v[1]) if len(v) > 1 else False
        out['single_backup_ota_way'] = v[2] if len(v) > 2 else 0
    if 9 in info and len(info[9]) >= 2:
        out['mandatory_upgrade'] = bool(info[9][0])
        out['request_ota_flag'] = info[9][1]
    if 13 in info and len(info[13]) >= 2:
        out['communication_mtu'] = be16(info[13], 0)
        out['receive_mtu'] = be16(info[13], 2) if len(info[13]) >= 4 else None
    if 16 in info:
        out['name'] = info[16].split(b'\0')[0].decode('utf-8', 'replace')
    if 17 in info and len(info[17]) >= 6:
        out['ble_addr'] = ':'.join('%02X' % x for x in info[17][:6])
    if 31 in info:
        out['custom_version'] = info[31].split(b'\0')[0].decode(
            'utf-8', 'replace')
    out['_raw'] = {ATTR_NAMES.get(k, 'attr%d' % k): v.hex() for k, v in info.items()}
    return out


async def get_target_info(sess):
    r = await sess.send_command(CMD_GET_TARGET_INFO, b'\xff\xff\xff\xff\x00',
                                timeout=6.0)
    if r.status != 0:
        raise RuntimeError('GetTargetInfo 状态码 %d' % r.status)
    return parse_target_info(r.param)


async def get_file_offset(sess):
    r = await sess.send_command(CMD_GET_FILE_OFFSET, b'', timeout=6.0)
    if r.status != 0:
        raise RuntimeError('GetUpdateFileOffset 状态码 %d' % r.status)
    if len(r.param) >= 6:
        return be32(r.param, 0), be16(r.param, 4)
    return 0, 0


# ---------------------------------------------------------------- BLE 连接

async def scan_once(seconds=6.0, match_addr=None, match_name=None):
    hits = {}

    def cb(dev, adv):
        name = adv.local_name or dev.name or ''
        addr = dev.address.upper()
        if match_addr and addr != match_addr.upper():
            return
        if match_name and match_name.lower() not in name.lower():
            return
        hits[addr] = name

    scanner = BleakScanner(detection_callback=cb)
    await scanner.start()
    try:
        await asyncio.sleep(seconds)
    finally:
        await scanner.stop()
    return hits


async def wait_device(addr=None, name=None, timeout=25.0, logf=log):
    """等目标广播, 命中立刻返回地址。优先精确地址, 其次名字包含。"""
    hit = asyncio.Event()
    found = {}

    def cb(dev, adv):
        nm = adv.local_name or dev.name or ''
        ok = False
        if addr and dev.address.upper() == addr.upper():
            ok = True
        elif name and name.lower() in nm.lower():
            ok = True
        if ok and not hit.is_set():
            found['addr'] = dev.address
            found['name'] = nm
            hit.set()

    scanner = BleakScanner(detection_callback=cb)
    await scanner.start()
    try:
        await asyncio.wait_for(hit.wait(), timeout=timeout)
        return found['addr'], found.get('name', '')
    except asyncio.TimeoutError:
        return None, None
    finally:
        await scanner.stop()


async def connect_session(addr, logf=log, timeout=20.0, chunk=0,
                          pair_mode='auto'):
    client = BleakClient(addr, timeout=timeout)
    await client.connect()
    if pair_mode == 'always':
        try:
            logf('主动配对 ...')
            await client.pair()
        except Exception as e:
            logf('配对失败: %r' % e)
    # 触发 Windows 的 ATT MTU 协商 (bleak 3.x 无显式 API)
    try:
        await client.read_gatt_char(DEVICE_NAME_CHAR)
    except Exception:
        pass
    await asyncio.sleep(0.3)
    sess = Session(client, logf)
    sess.allow_pair = pair_mode != 'never'
    await sess.start()
    if chunk:
        sess.chunk = chunk
    return sess


async def close_session(sess):
    if sess is None:
        return
    if sess.worker:
        sess.worker.cancel()
    try:
        await sess.client.stop_notify(RCSP_NOTIFY)
    except Exception:
        pass
    try:
        await sess.client.disconnect()
    except Exception:
        pass


# ---------------------------------------------------------------- NUS 固件流

def _nus_ns(args, addr):
    import types
    return types.SimpleNamespace(addr=addr, slot=0, chunk=args.chunk,
                                 pair=(args.pair == 'always'))


def _expect_token(path, override):
    if override:
        return override
    import re
    m = re.search(r'_(V\d{3,4})_', os.path.basename(path))
    return m.group(1) if m else None


async def probe_nus(addr, args):
    """通过 NUS 读设备信息(固件标识/版本), 这是刷写后核实的独立信号。"""
    import send_ble as sb
    client, sender = await sb.connect_session(_nus_ns(args, addr))
    try:
        info = await sender.read_device_info()
    finally:
        try:
            await client.__aexit__(None, None, None)
        except Exception:
            pass
    return info or {}


async def flash_nus(addr, data, args, key=None, label='固件'):
    """把整包文件当作 NUS 流发给手表 (与 APP sendStream 同款)。

    key=None → OTA_FILE(0x070D) 固件；UI 修复传 UI_FILE(0x0705)。"""
    import send_ble as sb
    key = key or sb.KEY_OTA_FILE
    log('连接 %s (NUS) ...' % addr)
    client, sender = await sb.connect_session(_nus_ns(args, addr))
    res = None
    try:
        sender.key = key
        sender.slot = 0
        if args.chunk:
            sender.chunk = args.chunk
        log('开始推送%s流 key=0x%02X%02X, 分块 %d, 共 %d 字节 ...'
            % (label, key[0], key[1], sender.chunk, len(data)))
        res = await sender.send_stream(data, max_seconds=args.max_seconds)
        log('\n推送结束: sent=%s/%s clean=%s (%s)'
            % (res.get('sent'), res.get('total'), res.get('clean'),
               res.get('note', '')))
    finally:
        try:
            await client.__aexit__(None, None, None)
        except Exception:
            pass
    return res


async def verify_stable(addr, args):
    """UI/资源包没有可读回的版本 (0x0217 只回空 ACK, 空 ACK ≠ 证据),
    所以判据退化为官方同款 "流收满" + 一次独立的重连稳定性观察。"""
    import send_ble as sb
    log('等待 %.0f 秒让手表落盘/重启 ...' % args.wait)
    v = await sb.verify_applied(addr, 0, wait=args.wait, settle=args.verify,
                                tries=args.tries, log=log)
    log(('稳定性核实通过: %s' % v['reason']) if v['ok']
        else ('!! %s —— 不能确认已生效' % v['reason']))
    return v['ok']


async def verify_nus(addr, args, expect):
    log('等待 %.0f 秒让手表校验/重启 ...' % args.wait)
    await asyncio.sleep(args.wait)
    for i in range(args.tries):
        try:
            info = await probe_nus(addr, args)
            flag = info.get('firmwareFlag', '')
            ver = info.get('firmwareVersion', '')
            log('核实: %s / %s' % (flag, ver))
            if expect and expect.lower() not in (flag + ver).lower():
                log('警告: 版本里没出现 %s, 不能确认刷写生效' % expect)
                return False
            log('核实通过: 固件版本已更新')
            return True
        except Exception as e:
            log('  第%d次核实未连上: %r' % (i + 1, e))
            await asyncio.sleep(3)
    log('!! 核实失败, 请用 --info 手动确认')
    return False


# ---------------------------------------------------------------- 刷写主流程

class Aborted(Exception):
    pass


async def ota_round(addr, data, args, state, logf=log):
    """连上 addr, 走完 目标信息→文件偏移→询问→进入升级模式, 然后等设备拉块。
    返回时 state['done'] 或抛异常/断连。"""
    logf('连接 %s ...' % addr)
    sess = await connect_session(addr, logf, chunk=args.chunk,
                                pair_mode=args.pair)
    try:
        info = await get_target_info(sess)
        logf('设备: name=%s fw=%s protocol=%s ble_addr=%s double_backup=%s '
             'ota_way=%s sdk=%s mtu=%s'
             % (info.get('name'), info.get('firmware_version'),
                info.get('protocol_version'), info.get('ble_addr'),
                info.get('support_double_backup'),
                info.get('single_backup_ota_way'), info.get('sdk_type'),
                info.get('communication_mtu')))
        state['info'] = info

        off, ln = await get_file_offset(sess)
        logf('升级文件偏移: offset=%d len=%d' % (off, ln))
        if ln > 0:
            if off + ln > len(data):
                raise RuntimeError('设备要求的文件片段越界: %d+%d > %d'
                                   % (off, ln, len(data)))
            param = data[off:off + ln]
        else:
            param = bytes([args.priority])
        r = await sess.send_command(CMD_INQUIRE, param, timeout=6.0)
        code = r.param[0] if r.param else r.status
        logf('InquireUpdate → %d (%s)' % (code, INQUIRE_RESULT.get(code, '未知')))
        if code != 0:
            raise RuntimeError('设备拒绝升级: %s' % INQUIRE_RESULT.get(code, code))

        r = await sess.send_command(CMD_ENTER_UPDATE, b'', timeout=6.0)
        can = r.param[0] if r.param else r.status
        logf('EnterUpdateMode → %d' % can)
        if can != 0:
            raise RuntimeError('设备未允许进入升级模式 (%d)' % can)

        async def on_command(pkt):
            if pkt.op == CMD_UPDATE_BLOCK:
                if len(pkt.param) < 6:
                    await sess.send_response(CMD_UPDATE_BLOCK, pkt.sn, 1, b'')
                    return
                off_, ln_ = be32(pkt.param, 0), be16(pkt.param, 4)
                if ln_ == 0:
                    logf('设备报告数据已收完, 查询升级结果 ...')
                    await sess.send_response(CMD_UPDATE_BLOCK, pkt.sn, 0, b'')
                    res = await sess.send_command(CMD_UPDATE_STATUS, b'',
                                                  timeout=8.0)
                    code_ = res.param[0] if res.param else res.status
                    logf('FirmwareUpdateStatus → %d' % code_)
                    if code_ == 0:
                        state['done'] = True
                    elif code_ == 0x80:
                        logf('bootloader 下载完成, 继续 ...')
                    else:
                        state['error'] = '升级结果 %d' % code_
                    return
                blk = data[off_:off_ + ln_]
                if len(blk) != ln_:
                    await sess.send_response(CMD_UPDATE_BLOCK, pkt.sn, 1, b'')
                    state['error'] = ('设备请求越界: offset=%d len=%d 文件=%d'
                                      % (off_, ln_, len(data)))
                    return
                await sess.send_response(CMD_UPDATE_BLOCK, pkt.sn, 0, blk)
                state['progress'] = off_ + ln_
                state['last_activity'] = time.monotonic()
                pct = (off_ + ln_) * 100.0 / len(data)
                if pct - state.get('last_pct', -10) >= 1.0:
                    state['last_pct'] = pct
                    logf('  进度 %.1f%%  (offset=%d, %d 字节/块)'
                         % (pct, off_, ln_))
                return
            if pkt.op == CMD_CONTENT_SIZE:
                content = be32(pkt.param, 0) if len(pkt.param) >= 4 else 0
                prog = be32(pkt.param, 4) if len(pkt.param) >= 8 else 0
                logf('设备通知内容大小=%d 进度=%d' % (content, prog))
                await sess.send_response(CMD_CONTENT_SIZE, pkt.sn, 0, b'')
                return
            logf('  设备命令 0x%02X sn=%d len=%d, 回空应答'
                 % (pkt.op, pkt.sn, len(pkt.param)))
            await sess.send_response(pkt.op, pkt.sn, 0, b'')

        sess.command_handler = on_command

        # 等设备拉块; 断线的话让上层重连
        deadline = time.monotonic() + args.idle_timeout
        while not state.get('done') and not state.get('error'):
            if not sess.client.is_connected:
                raise ConnectionError('连接断开')
            if time.monotonic() > deadline:
                raise TimeoutError('%.0fs 内设备没有请求数据' % args.idle_timeout)
            if state.get('last_activity'):
                deadline = max(deadline,
                               state['last_activity'] + args.idle_timeout)
            await asyncio.sleep(0.2)
        if state.get('error'):
            raise RuntimeError(state['error'])
    finally:
        sess.command_handler = None
        await close_session(sess)


async def flash(addr, data, args):
    total = len(data)
    ota_addr = args.ota_addr or plus_one_addr(addr)
    log('固件 %d 字节; 修复(OTA)地址 = %s' % (total, ota_addr))

    state = {'progress': 0, 'last_activity': time.monotonic()}
    round_no = 0
    last_pct = -1
    while round_no < args.rounds and not state.get('done'):
        round_no += 1
        # 第一轮先试正常地址; 之后优先 OTA 地址
        if args.mode == 'ota':
            targets = [ota_addr]
        elif round_no == 1:
            targets = [addr]
        else:
            targets = [ota_addr, addr]
        err = None
        for target in targets:
            try:
                log('—— 第 %d 轮, 目标 %s ——' % (round_no, target))
                await ota_round(target, data, args, state)
                err = None
                break
            except Exception as e:
                err = e
                log('  本轮失败(%s): %s' % (target, e))
        pct = state.get('progress', 0) * 100.0 / total
        if abs(pct - last_pct) > 0.5:
            log('累计进度 %.1f%% (%d/%d)' % (pct, state['progress'], total))
            last_pct = pct
        if state.get('done'):
            break
        if err is None:
            break
        # 等设备重新广播 (复位/切 OTA 模式)
        log('等待设备重新广播 ...')
        hit, nm = await wait_device(addr=ota_addr, name=args.name,
                                    timeout=args.scan_timeout)
        if hit is None and args.mode == 'auto':
            hit, nm = await wait_device(addr=addr, name=args.name,
                                        timeout=args.scan_timeout)
        if hit:
            log('发现 %s (%s)' % (hit, nm))
    if not state.get('done'):
        raise RuntimeError('未完成 (轮数用完或设备一直不可用)')

    log('升级完成, 发送重启 ...')
    try:
        sess = await connect_session(ota_addr, chunk=args.chunk,
                                     pair_mode=args.pair)
        await sess.send_command(CMD_REBOOT, b'\x00', timeout=3.0, retries=0)
        await close_session(sess)
    except Exception as e:
        log('重启命令未确认(可能已自行重启): %r' % e)

    log('等待设备重启 ...')
    await asyncio.sleep(5)
    await verify(addr, args)


async def verify(addr, args):
    log('核实: 重新连接 %s 读设备信息 ...' % addr)
    for _ in range(3):
        try:
            sess = await connect_session(addr, pair_mode=args.pair)
            info = await get_target_info(sess)
            await close_session(sess)
            log('设备固件版本: %s (code=%s) name=%s'
                % (info.get('firmware_version'),
                   info.get('firmware_version_code'), info.get('name')))
            return info
        except Exception as e:
            log('  核实失败: %r' % e)
            await asyncio.sleep(3)
    log('!! 未能核实, 请用官方 APP 或重新运行 --info 检查')
    return None


# ---------------------------------------------------------------- 入口

async def main_async(args):
    addr = (args.addr or DEFAULT_ADDR).upper()

    if args.scan:
        log('扫描 %.0fs ...' % args.scan_time)
        hits = await scan_once(args.scan_time)
        for a, n in sorted(hits.items()):
            log('  %-18s %s' % (a, n))
        log('修复地址(原 MAC+1) = %s' % plus_one_addr(addr))
        return

    if args.fetch:
        if args.pack == 'ui':
            fw_ver = args.fw_version
            if not fw_ver:
                try:
                    info = await probe_nus(addr, args)
                    fw_ver = info.get('firmwareVersion', '')
                    log('设备当前版本: %s' % (fw_ver or '?'))
                except Exception as e:
                    log('读设备版本失败, 请用 --fw-version 指定: %r' % e)
            meta, path = fetch_ui_pack(args.server, args.ble_name, args.flag,
                                       fw_ver or DEFAULT_FW_VERSION,
                                       args.outdir)
        else:
            meta, path = fetch_firmware(args.server, args.ble_name, args.flag,
                                        args.cur_version, args.project_id,
                                        addr, args.outdir)
        log('最新包: %s  version=%s  size=%s'
            % (meta['fileName'], meta.get('version'), meta.get('fileSize')))
        log('已保存: %s' % path)
        if not args.file:
            args.file = path
        if not args.flash:
            return

    if args.info or not args.flash:
        # 只读探测: 先等真实广播(避开 Windows 缓存幽灵设备), 再连
        hit, nm = await wait_device(addr=addr, name=args.name,
                                    timeout=args.scan_timeout)
        if hit:
            log('发现广播 %s (%s)' % (hit, nm))
        try:
            info = await probe_nus(addr, args)
            log('NUS 设备信息:')
            for k, v in info.items():
                log('  %-20s %s' % (k, v))
        except Exception as e:
            log('NUS 探测失败: %r' % e)

        if args.method == 'rcsp' or args.rcsp_info:
            for target in ([plus_one_addr(addr)] if args.mode == 'ota'
                           else [addr, plus_one_addr(addr)]):
                try:
                    sess = await connect_session(target, pair_mode=args.pair)
                    try:
                        ti = await get_target_info(sess)
                    finally:
                        await close_session(sess)
                    log('RCSP 设备信息 (%s):' % target)
                    for k, v in ti.items():
                        if k != '_raw':
                            log('  %-24s %s' % (k, v))
                except Exception as e:
                    log('RCSP 探测 %s 失败: %r' % (target, e))
        return

    if not args.file:
        raise SystemExit('--flash 需要 --file 或 --fetch')
    if args.pack == 'ui':
        size = check_ui_pack(args.file)
        if args.method != 'nus':
            log('UI 修复只有 NUS 一条通道 (官方 UiRepairSmaActivity)，改用 nus')
            args.method = 'nus'
        import send_ble as sb
        key, label = sb.KEY_UI_FILE, 'UI 包'
    else:
        size = check_ufw(args.file)
        key, label = None, '固件'
    log('%s: %s (%d 字节)' % (label, args.file, size))
    log('通道: %s   目标: %s%s'
        % (args.method, addr,
           '' if args.method == 'nus'
           else '  (OTA 地址 %s)' % (args.ota_addr or plus_one_addr(addr))))
    if not args.yes:
        ans = input('确认开始刷写? 输入 yes 继续: ').strip().lower()
        if ans != 'yes':
            log('已取消')
            return
    with open(args.file, 'rb') as f:
        data = f.read()
    t0 = time.monotonic()
    if args.method == 'nus':
        res = await flash_nus(addr, data, args, key=key, label=label)
        if not (res and res.get('bytes_ok')):
            log('推送不完整, 不走核实')
        elif args.pack == 'ui':
            # UI 包版本读不回来(0x0217 恒空 ACK), 只能"收满 + 稳定性"两级判据
            await verify_stable(addr, args)
        else:
            expect = _expect_token(args.file, args.expect_version)
            await verify_nus(addr, args, expect)
    else:
        await flash(addr, data, args)
    log('总用时 %.1fs' % (time.monotonic() - t0))


def main():
    ap = argparse.ArgumentParser(
        description='AM05_S09 固件修复 (复刻官方 APP 的 JL RCSP OTA)')
    ap.add_argument('--addr', default=DEFAULT_ADDR, help='手表 BLE 地址')
    ap.add_argument('--ota-addr', default=None,
                    help='升级模式地址, 默认 = 原地址+1')
    ap.add_argument('--name', default=DEFAULT_NAME, help='广播名过滤')
    ap.add_argument('--scan', action='store_true', help='扫描设备')
    ap.add_argument('--info', action='store_true',
                    help='只读探测设备信息(默认行为)')
    ap.add_argument('--scan-time', type=float, default=6.0)

    ap.add_argument('--file', default=None, help='本地 .ufw 固件')
    ap.add_argument('--pack', choices=['firmware', 'ui'], default='firmware',
                    help='firmware=固件修复/升级  ui=UI修复(key 0x0705)')
    ap.add_argument('--fw-version', default='',
                    help='UI 包按此版本精确匹配, 默认从设备实时读取')
    ap.add_argument('--fetch', action='store_true', help='查询并下载最新固件')
    ap.add_argument('--flash', action='store_true', help='执行刷写')
    ap.add_argument('--method', choices=['nus', 'rcsp'], default='nus',
                    help='nus=厂商流(默认, 同正常升级) rcsp=杰理OTA(同固件修复)')
    ap.add_argument('--rcsp-info', action='store_true',
                    help='--info 时顺便做一次 RCSP 探测')
    ap.add_argument('--expect-version', default=None,
                    help='核实时期望出现的版本号(默认从文件名 Vxxx 推断)')
    ap.add_argument('--wait', type=float, default=20.0,
                    help='刷完后等待多久再核实(秒)')
    ap.add_argument('--tries', type=int, default=5, help='核实重连次数')
    ap.add_argument('--server', default=DEFAULT_API, help='固件接口基址')
    ap.add_argument('--ble-name', default=DEFAULT_NAME)
    ap.add_argument('--flag', default=DEFAULT_FLAG)
    ap.add_argument('--cur-version', default='0', help='上报的当前版本')
    ap.add_argument('--project-id', default='66')
    ap.add_argument('--outdir', default='firmware')
    ap.add_argument('--yes', action='store_true', help='跳过确认')
    ap.add_argument('--pair', choices=['auto', 'always', 'never'],
                    default='auto',
                    help='写 AE01 被拒时是否尝试系统配对')

    ap.add_argument('--mode', choices=['auto', 'normal', 'ota'], default='auto',
                    help='auto=先正常地址再 OTA 地址; ota=直接连 OTA 地址')
    ap.add_argument('--priority', type=int, default=0, help='0=BLE 1=SPP')
    ap.add_argument('--chunk', type=int, default=0,
                    help='强制写入分片大小(默认按 MTU)')
    ap.add_argument('--idle-timeout', type=float, default=20.0,
                    help='设备无请求多久算断线(秒)')
    ap.add_argument('--scan-timeout', type=float, default=25.0)
    ap.add_argument('--rounds', type=int, default=20)
    ap.add_argument('--max-seconds', type=float, default=5400.0,
                    help='单次流传输的时间上限(UI 包 11MB 约需 20-45 分钟)')
    args = ap.parse_args()
    args.addr = args.addr.upper()
    try:
        asyncio.run(main_async(args))
    except KeyboardInterrupt:
        log('已中断')
        sys.exit(130)
    except Exception as e:
        log('失败: %s' % e)
        sys.exit(1)


if __name__ == '__main__':
    main()
