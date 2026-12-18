# -*- coding: utf-8 -*-
"""AM05_S09 表盘蓝牙发送/读取工具（SMA smable3 协议，Nordic UART 服务）

用法:
  python send_ble.py --scan                       扫描附近的蓝牙设备
  python send_ble.py --file 表盘.bin              自动扫描并连接第一个疑似手表
  python send_ble.py --file 表盘.bin --addr XX:XX:XX:XX:XX:XX
  python send_ble.py --file 表盘.bin --name AM05  按名称模糊匹配
  python send_ble.py --read  --addr XX:XX:...     从手表读取槽位 --slot 的表盘 .bin
  python send_ble.py --read-all --addr XX:XX:...  依次读取槽位 0..7 的所有表盘
  python send_ble.py --probe --addr XX:XX:...     协议探测: 原始 key/负载矩阵, 打印手表应答
  可选: --slot 0      表盘槽位(默认 0, 即自定义表盘槽)
        --out dial_read  读取保存目录(默认 dial_read)
        --dry-run     只构造帧打印, 不真正连接
        --probe-slots 0,1 --probe-wait 2.5 --probe-payload 001122...

协议(逆向自 APK com.sma.jps_fit 的 smable3 库):
  BLE: 服务 6e400001-..., 写特征 6e400002-..., 通知特征 6e400003-...
  帧:  [0xAB][flags|1][len u16 BE][crc16 u16 BE][cmd][key][keyflag][payload]
       len = payload+3; crc = CRC-16/ARC(0xA001 反射, init 0), 覆盖 cmd..payload
       WATCH_FACE: cmd=0x07 key=0x01 (0x0701); DEVICE_INFO: 0x023e
       keyflag: UPDATE=0, READ=0x10, READ_CONTINUE=0x17, CREATE=0x20
  流(发):  payload = [槽位 u8][总长 u32 BE][偏移 u32 BE][数据块]
  答复(发): payload = [status<<4|errcode][total u32 BE][completed u32 BE]
           status=0 时从 completed 偏移继续发下一包, total==completed 即完成
  读(收):  请求 = key + READ(0x10) + 空payload (APP 对 DEVICE_FILE/SDCARD_INFO 均如此);
           应答 = BleDeviceFile: [type u8][time i32][index i32][format u8]
                  [size i32][offset i32][内容...] (18字节头+数据, 全部 BE);
           每收到一块后发 key + READ_CONTINUE(0x17) + 空payload 请求下一块;
           offset==0 表示新文件开始, size==0 表示空文件, 收满 size 即完成
  实测结论(2026-10-25, 固件 AC05W_C035_S09_V2):
           0x0700-0x07ff 全段只有 DEVICE_FILE(0x0706) 的 READ 有数据, 内容是
           设备日志(GOLD 魔数); WATCH_FACE(0x0701) 的 READ 对任何负载都只回
           空 ACK -> 本固件没有表盘读取实现。JL RCSP 服务(0xAE00/0x4a02)也
           无任何应答, 无法走外部 flash 读取。--probe 可复现该结论。
"""
import argparse
import asyncio
import os
import struct
import sys
import time

NUS_SERVICE = '6e400001-b5a3-f393-e0a9-e50e24dcca9e'
NUS_TX = '6e400002-b5a3-f393-e0a9-e50e24dcca9e'
NUS_RX = '6e400003-b5a3-f393-e0a9-e50e24dcca9e'

KEY_WATCH_FACE = (0x07, 0x01)   # 0x0701
KEY_DEVICE_INFO = (0x02, 0x3e)  # 0x023e
KEY_SESSION = (0x03, 0x02)      # 0x0302  握手必须!
KEY_DEVICE_FILE = (0x07, 0x06)  # 0x0706  APP 读设备文件(日志/录音)用的 key
KEY_SDCARD_INFO = (0x02, 0x58)  # 0x0258  SD 卡容量信息
KEY_FAT_BIN_FILE = (0x07, 0x12)  # 0x0712  隐藏的 FS 测试用 key
KEY_RECEIVE_DEVICE_FILE = (0x06, 0x15)  # 0x0615
KEY_WATCHFACE_ID = (0x02, 0x27)     # 0x0227
KEY_WATCHFACE_INDEX = (0x02, 0x6a)  # 0x026a
KEY_OTA_FILE = (0x07, 0x0d)         # 0x070D  固件包流(APP FirmwareUpgradeJSmaActivity 用)
KEY_UI_FILE = (0x07, 0x05)          # 0x0705  UI 资源包流(APP UiRepairSmaActivity "UI修复" 用)
FLAG_UPDATE = 0x00
FLAG_READ = 0x10
FLAG_READ_CONTINUE = 0x17
FLAG_CREATE = 0x20

# 手表流式写入期间的"忙"错误码 (AM05_S09 实测):
#   3 / 4 / 5 = 正在擦 flash / 等待处理 / 稍后继续 —— 必须退避重试, 不是失败。
# ★ 这些忙码会**伴随** completed 一起增长, 甚至 completed 已经等于 total 仍在报忙,
#   所以"完成"绝不能只看 completed, 更不能把忙码当成成功帧 (2026-10-30 事故根因)。
BUSY_ERRS = (3, 4, 5)

# 实测(logcat 抓包): 该手表 ioBufferSize=1018, 帧可跨写分片由手表重组
MAX_STREAM_CHUNK = 1024
DEFAULT_CHUNK = 1018

WATCH_EPOCH = 946684800  # BleDeviceFile.mTime 的基准: 2000-01-01


# ---------------- 帧编解码 ----------------

def _crc_table():
    tbl = []
    for i in range(256):
        c = i
        for _ in range(8):
            c = (c >> 1) ^ 0xA001 if c & 1 else c >> 1
        tbl.append(c)
    return tbl


CRC_TABLE = _crc_table()


def crc16_arc(data):
    crc = 0
    for b in data:
        crc = (crc >> 8) ^ CRC_TABLE[(crc ^ b) & 0xff]
    return crc


def build_frame(cmd, key, keyflag, payload=b'', flags=0):
    body = bytes([cmd, key, keyflag]) + payload
    crc = crc16_arc(body)
    return bytes([0xAB, (flags | 1) & 0xff]) + \
        struct.pack('>HH', len(body), crc) + body


class FrameParser:
    """从 BLE 通知字节流中重组完整帧"""

    def __init__(self):
        self.buf = bytearray()

    def feed(self, data):
        self.buf += data
        frames = []
        while True:
            if len(self.buf) < 9:
                break
            if self.buf[0] != 0xAB:
                # 丢弃垃圾直到下一个 magic
                try:
                    i = self.buf.index(0xAB, 1)
                    del self.buf[:i]
                    continue
                except ValueError:
                    self.buf.clear()
                    break
            length = struct.unpack_from('>H', self.buf, 2)[0]
            total = 6 + length
            if len(self.buf) < total:
                break
            frame = bytes(self.buf[:total])
            del self.buf[:total]
            if frame[1] & 0x20:
                print('  [手表] NACK 帧: %s' % frame.hex(' '))
                continue
            if crc16_arc(frame[6:]) != struct.unpack_from('>H', frame, 4)[0]:
                print('  [手表] CRC 错误帧, 丢弃: %s...' % frame[:16].hex(' '))
                continue
            frames.append(frame)
        return frames


def parse_frame(frame):
    flags = frame[1]
    length = struct.unpack_from('>H', frame, 2)[0]
    cmd, key, keyflag = frame[6], frame[7], frame[8]
    payload = frame[9:9 + length - 3]
    return dict(flags=flags, cmd=cmd, key=key, keyflag=keyflag,
                payload=payload, is_reply=bool(flags & 0x10))


def parse_device_file(payload):
    """BleDeviceFile 应答负载: 18字节头 + 文件内容 (全 BE)"""
    if len(payload) < 18:
        return None
    ftype, mtime, mindex, fmt, size, off = struct.unpack('>BIIBII', payload[:18])
    return dict(ftype=ftype, mtime=mtime, mindex=mindex, fmt=fmt,
                size=size, off=off, content=payload[18:])


def probe_read_payloads(slot):
    """READ 请求负载的候选格式(手表端 dial READ 未被 APP 使用过, 需实测):
    1) 空 payload (APP 对 DEVICE_FILE/SDCARD_INFO 的 READ 均为空)
    2) 单字节槽位 (流协议的槽位风格)
    3) 槽位+8个0 (流协议 BleStreamPacket 的 9 字节头风格)
    4) 18字节 BleDeviceFile 头, mIndex=slot"""
    return [
        b'',
        bytes([slot & 0xff]),
        bytes([slot & 0xff]) + b'\x00' * 8,
        struct.pack('>BIIBII', 0, 0, slot, 0, 0, 0),
    ]


# ---------------- 表盘流传输 ----------------

class WatchFaceSender:
    def __init__(self, client, slot=0, chunk=DEFAULT_CHUNK, log=print):
        self.client = client
        self.chunk = chunk
        self.slot = slot
        self.key = KEY_WATCH_FACE
        self.log = log
        self.parser = FrameParser()
        self.frames = asyncio.Queue()
        self.write_with_response = True

    async def on_notify(self, _char, data: bytearray):
        for f in self.parser.feed(bytes(data)):
            await self.frames.put(f)

    async def write_frame(self, frame):
        mtu = getattr(self.client, 'mtu_size', 23) or 23
        piece = max(20, mtu - 3)
        for i in range(0, len(frame), piece):
            part = frame[i:i + piece]
            try:
                await self.client.write_gatt_char(NUS_TX, part,
                                                  response=self.write_with_response)
            except Exception:
                if self.write_with_response:
                    self.write_with_response = False
                    await self.client.write_gatt_char(NUS_TX, part, response=False)
                else:
                    raise

    async def send_and_wait(self, cmd, key, keyflag, payload,
                            want_key, timeout=10.0):
        """发送一帧, 等待手表的答复帧(按 cmd/key 匹配)"""
        await self.write_frame(build_frame(cmd, key, keyflag, payload))
        deadline = time.monotonic() + timeout
        while True:
            remain = deadline - time.monotonic()
            if remain <= 0:
                return None
            try:
                f = await asyncio.wait_for(self.frames.get(), remain)
            except asyncio.TimeoutError:
                return None
            d = parse_frame(f)
            if (d['cmd'], d['key']) == want_key:
                return d
            # 其他帧(心率/通知等)忽略

    async def login(self):
        """SESSION CREATE 握手 (logcat 实测: 发 03 02 20 FF FF FF FF,
        手表应答 payload[0]=0 表示成功)。没有这一步手表不回应任何请求。"""
        r = await self.send_and_wait(*KEY_SESSION, FLAG_CREATE,
                                     b'\xff\xff\xff\xff', KEY_SESSION,
                                     timeout=8.0)
        if r is None:
            raise RuntimeError('手表不应答 SESSION 握手 (请确认手机蓝牙已关)')
        if len(r['payload']) < 1:
            raise RuntimeError('SESSION 应答异常: %s' % r['payload'].hex(' '))
        status = r['payload'][0]
        if status != 0:
            raise RuntimeError('SESSION 握手被拒: status=%d' % status)
        self.log('  会话建立成功')
        return True

    async def read_device_info(self):
        """读取设备信息, 返回 dict(ioBufferSize=...) 或 None"""
        try:
            r = await self.send_and_wait(*KEY_DEVICE_INFO, FLAG_READ, b'',
                                         KEY_DEVICE_INFO, timeout=5.0)
        except Exception as e:
            self.log('  读设备信息失败: %s' % e)
            return None
        if r is None:
            return None
        # 始终保留原始数据 (供离线分析), 解析仅作参考
        raw = r['payload']
        try:
            info = dict(parse_device_info(raw))
        except Exception as e:
            self.log('  设备信息解析失败: %s' % e)
            return dict(ioBufferSize=0, _raw=raw.hex(' '))
        info['_raw'] = raw.hex(' ')
        self.log('  设备信息原始数据(%d 字节): %s' % (len(raw), raw.hex(' ')))
        # 实测(logcat 手机缓存): 该表 ioBufferSize=1018; 解析值仅作参考
        return info

    async def send_stream(self, data, max_silent=8, max_err=25, max_poll=15,
                          max_seconds=1800.0):
        """把整份表盘文件流送给手表。成功返回 dict, 任何异常都表示**没有写成功**。

        ★ 成功判定 (2026-10-30 事故复盘, 详见 README 第九章):
          send_stream **只负责把字节送进去**, 它返回的非异常结果一律是
          "已收满(bytes_ok)" 而**不是**"已成功"; clean=True 才表示会话内收到了
          status=0 收包确认。真机是否真的接受了这块表盘, 必须由
          verify_applied() 重新连上去做离线核实后才能下结论。

          修复前的实现只要手表回报的 completed >= total 就报成功, 而 AM05_S09
          在 status=1 errcode=3/4/5(忙) 时同样会把 completed 报成 total ——
          于是一帧"忙"应答被当成推送完成, 脚本没连上也会打印"已经推送完成"。
        """
        total = len(data)
        if total == 0:
            raise RuntimeError('空文件: 拒绝推送 (%d 字节)' % total)
        done = 0
        prefix = 0        # 本次连接真正写出去的连续字节数
        retries = 0       # 连续无应答
        err_streak = 0    # 连续 status!=0
        stall = 0         # completed 停滞轮数
        polls = 0         # 收尾状态追问次数(手表"报满但仍报错"时用)
        ack_ok = 0        # status=0 的应答数
        rewound = False   # 是否已因"进度与实推不符"重发过一轮
        t0 = time.monotonic()
        last_pct = -1
        while True:
            if time.monotonic() - t0 > max_seconds:
                raise RuntimeError('写入超时(%.0f 秒), 已确认 %d/%d'
                                   % (max_seconds, done, total))
            offset = done
            tailing = offset >= total   # 手表已报满 -> 只发空负载追问状态
            chunk = b'' if tailing else data[offset:offset + self.chunk]
            payload = bytes([self.slot & 0xff]) + \
                struct.pack('>II', total, offset) + chunk
            try:
                r = await self.send_and_wait(*self.key, FLAG_UPDATE,
                                             payload, self.key,
                                             timeout=15.0)
            except Exception as e:
                got = prefix + len(chunk)
                if got >= total:
                    # 全部字节都进了手表, 随后链路断开(很可能是它在重启应用新表盘):
                    # 记为"已收满但未核实", 由调用方走离线核实, 绝不能直接报成功
                    return dict(total=total, acked=ack_ok, sent=got, clean=False,
                                bytes_ok=True, seconds=time.monotonic() - t0,
                                note='收满后连接中断(%s), 需离线核实'
                                     % str(e)[:40])
                raise RuntimeError('写入中断: 仅确认 %d/%d (%s)'
                                   % (done, total, str(e)[:60]))
            # 只累计本次连接真正写出去的字节数: 用 offset 会把手表"谎报完成"也算进来
            prefix += len(chunk)
            if r is None:
                retries += 1
                if retries >= max_silent:
                    raise RuntimeError('手表连续 %d 次无应答, 中止 (已确认 %d/%d)'
                                       % (retries, done, total))
                self.log('  无应答, 重试 %d/%d (偏移 %d)'
                         % (retries, max_silent, offset))
                await asyncio.sleep(1.0)
                continue
            retries = 0
            p = r['payload']
            if len(p) < 9:
                raise RuntimeError('应答格式异常: %s' % p.hex(' '))
            status = p[0] >> 4
            errcode = p[0] & 0xf
            wtotal, wcompleted = struct.unpack_from('>II', p, 1)
            if wtotal != total:
                self.log('  警告: 手表报告总长 %d 与文件 %d 不一致' % (wtotal, total))
            prev = done
            done = max(0, min(wcompleted, total))
            if status == 0:
                pass                      # 明确的成功帧
            elif status == 1 and errcode in BUSY_ERRS:
                pass                      # 忙: 退避重试, 既不算错也不算成功
            else:
                raise RuntimeError(
                    '手表返回硬错误 status=%d errcode=%d (已确认 %d/%d)'
                    % (status, errcode, done, total))
            if status != 0:
                # ★ 忙帧永远不算成功, 哪怕它同时报了 completed=total
                err_streak += 1
                if err_streak >= max_err:
                    raise RuntimeError(
                        '手表连续 %d 次报错 status=%d errcode=%d (已确认 %d/%d)'
                        % (err_streak, status, errcode, done, total))
                if tailing:
                    polls += 1
                    if polls >= max_poll and prefix >= total:
                        # 字节全进去了, 只是会话内始终没等到 status=0:
                        # 交回调用方做离线核实
                        return dict(total=total, acked=ack_ok, sent=prefix,
                                    clean=False, bytes_ok=True,
                                    seconds=time.monotonic() - t0,
                                    note='已收满但会话内未等到 status=0, 需离线核实')
                    if polls >= max_poll:
                        raise RuntimeError(
                            '收尾轮询 %d 次仍只见忙码 status=%d errcode=%d '
                            '(本次实推 %d/%d)' % (polls, status, errcode,
                                                 prefix, total))
                sleep = 0.0 if done > prev else min(2.0 + err_streak, 6.0)
                if polls and not sleep:
                    sleep = 0.3      # 收尾追问阶段轻微退避, 别把 erase 中的设备打死
                # 忙帧照样要留痕: 只打 % 不报局面, 容易误判成"卡死"
                if not polls:
                    self.log('  忙帧 status=%d errcode=%d -> 已确认 %d/%d%s'
                             % (status, errcode, done, total,
                                ', 即发下一块' if not sleep else
                                ', 退避 %.1f 秒' % sleep))
                elif sleep:
                    self.log('  收尾追问 %d/%d: status=%d errcode=%d (已确认 %d/%d), '
                             '%.1f 秒后继续  [若屏幕有确认提示请点击]'
                             % (polls, max_poll, status, errcode, done, total,
                                sleep))
                    await asyncio.sleep(sleep)
                continue
            err_streak = 0
            ack_ok += 1
            if done >= total:
                if prefix < total:
                    # 手表沿用了上一次会话的残留进度: 本次根本没推完就"完成"了
                    if rewound:
                        raise RuntimeError(
                            '手表进度与本次实推不符(报告 %d/%d, 实际只推送 %d 字节), '
                            '判定失败' % (done, total, prefix))
                    rewound = True
                    self.log('  手表疑似沿用上次残留进度(报告 %d/%d, 本次实推 %d 字节), '
                             '从头重发一遍以核实' % (done, total, prefix))
                    done = 0
                    prefix = 0
                    stall = 0
                    polls = 0
                    continue
                # 唯一的"会话内确认成功"出口: 明确无误的 status=0 且收满
                sys.stdout.write('\n')
                return dict(total=total, acked=ack_ok, sent=prefix, clean=True,
                            bytes_ok=True, seconds=time.monotonic() - t0,
                            note='会话内收到 status=0 收包确认')
            if done == prev:
                stall += 1
                if stall >= 40:
                    raise RuntimeError('写入无进展: completed 停在 %d/%d'
                                       % (done, total))
            else:
                stall = 0
            pct = done * 100 // total
            if pct != last_pct:
                last_pct = pct
                speed = done / max(time.monotonic() - t0, 0.001)
                sys.stdout.write('\r  进度 %3d%%  (%d/%d 字节, %.0f B/s)   ' %
                                 (pct, done, total, speed))
                sys.stdout.flush()

    async def verify_after_write(self, settle=20.0, timeout=6.0):
        """写完之后的真机核实: 先打一次"心跳"(读设备信息)证明固件还活着,
        再静观 settle 秒; 期间只要链路掉线就判失败 —— 坏表盘会让固件立刻
        看门狗重启, 这正是本次事故最灵敏的判据。
        """
        try:
            r = await self.send_and_wait(*KEY_DEVICE_INFO, FLAG_READ, b'',
                                         KEY_DEVICE_INFO, timeout=timeout)
        except Exception as e:
            return dict(ok=False, seconds=0.0,
                        reason='写入后链路异常(疑似重启): %s' % str(e)[:60])
        if r is None:
            return dict(ok=False, seconds=0.0,
                        reason='写入后手表不应答心跳(疑似已重启)')
        waited = 0.0
        while waited < settle:
            if not getattr(self.client, 'is_connected', True):
                return dict(ok=False, seconds=waited,
                            reason='写入后第 %.0f 秒手表断开(疑似看门狗重启)'
                                   % waited)
            await asyncio.sleep(1.0)
            waited += 1.0
        if not getattr(self.client, 'is_connected', True):
            return dict(ok=False, seconds=waited,
                        reason='观察期结束时手表已断开(疑似看门狗重启)')
        return dict(ok=True, seconds=waited, reason='观察期内手表稳定在线')


async def verify_applied(addr, slot=0, wait=12.0, settle=25.0, tries=10,
                         log=print):
    """★ 表盘是否真的被接受的唯一可靠判据: 断开 -> 等待 -> 重新连上去 -,
    握手成功后静观 settle 秒。坏表盘会让固件看门狗无限重启, 表现为
    「连不上」或「观察期内断线」, 这正是本次事故最灵敏的探针。

    与 verify_after_write 的区别: 后者是在写入的那条连接上就地观察,
    而本函数在收满断链之后重新建立会话, 是真正独立的一次核实。
    """
    from bleak import BleakClient
    log('  等待 %.0f 秒让手表落盘/重启应用...' % wait)
    await asyncio.sleep(wait)
    last = ''
    for i in range(tries):
        client = None
        try:
            client = await BleakClient(addr).__aenter__()
            sender = WatchFaceSender(client, slot, log=lambda *_: None)
            await client.start_notify(NUS_RX, sender.on_notify)
            await asyncio.sleep(0.15)
            await sender.login()
            log('  第%d次核实: 重连握手成功, 开始 %.0f 秒稳定性观察'
                % (i + 1, settle))
            waited = 0.0
            alive = True
            while waited < settle:
                if not getattr(client, 'is_connected', True):
                    alive = False
                    break
                await asyncio.sleep(1.0)
                waited += 1.0
            try:
                await client.__aexit__(None, None, None)
            except Exception:
                pass
            if alive:
                return dict(ok=True, seconds=waited,
                            reason='离线核实通过: 重连后 %.0f 秒稳定在线' % waited)
            return dict(ok=False, seconds=waited,
                        reason='第 %.0f 秒断线(疑似看门狗重启)' % waited)
        except Exception as e:
            last = str(e)[:60]
            if client is not None:
                try:
                    await client.__aexit__(None, None, None)
                except Exception:
                    pass
            log('  第%d次核实未连上: %s' % (i + 1, last))
            await asyncio.sleep(2.0)
    return dict(ok=False, seconds=0.0,
                reason='离线核实失败: %d 次都连不上手表 (%s)' % (tries, last))


def parse_device_info(payload):
    """解析设备信息应答(实测 82 字节样本, 2026-10-25 真机):
    0结尾串 蓝牙地址 / 0结尾串(空) / 10字节二进制 / 0结尾串 名字 /
    平台 / 原型 / 固件标识 / 固件版本
    注意: 与 APK 中 BleDeviceInfo.decode 顺序不同, 且不含 ioBufferSize
    (ioBufferSize 实测固定 1018, 见 DEFAULT_CHUNK)"""
    pos = 0

    def cstr():
        nonlocal pos
        end = payload.index(0, pos)
        s = payload[pos:end].decode('utf-8', 'replace')
        pos = end + 1
        return s

    info = dict(bleAddress=cstr().upper())
    cstr()                       # 空串
    info['_blob'] = payload[pos:pos + 10].hex(' ')
    pos += 10
    info['bleName'] = cstr()
    info['platform'] = cstr()
    info['prototype'] = cstr()
    info['firmwareFlag'] = cstr()
    info['firmwareVersion'] = cstr() if pos < len(payload) else ''
    info['ioBufferSize'] = DEFAULT_CHUNK
    return info


# ---------------- 从手表读取文件 (READ 方向) ----------------

class WatchFaceReader(WatchFaceSender):
    """按 READ(0x10)/READ_CONTINUE(0x17) 协议从手表拉取 BleDeviceFile 流"""

    def __init__(self, client, slot, log=print):
        super().__init__(client, slot, log=log)
        self.last_payload = None   # 成功的探测负载, 供后续槽位复用
        self.key = KEY_WATCH_FACE  # 可改成 KEY_DEVICE_FILE 读通用设备文件

    async def _get_file_frame(self, timeout):
        """等待一条当前 key 的文件应答帧(keyflag 0x10/0x17)"""
        deadline = time.monotonic() + timeout
        while True:
            remain = deadline - time.monotonic()
            if remain <= 0:
                return None
            try:
                f = await asyncio.wait_for(self.frames.get(), remain)
            except asyncio.TimeoutError:
                return None
            d = parse_frame(f)
            if (d['cmd'], d['key']) != self.key:
                continue
            if d['keyflag'] in (FLAG_READ, FLAG_READ_CONTINUE):
                return d
            self.log('  非文件应答 keyflag=0x%02x: %s' %
                     (d['keyflag'], d['payload'].hex(' ')))

    async def read_slot(self, probe_payloads):
        """读取当前槽位。返回 {files: {(index,time,fmt):bytes}, size} 或 None(无应答/空槽)"""
        d = None
        for pl in probe_payloads:
            self.log('  发送 READ 请求 (payload %d 字节: %s)' %
                     (len(pl), pl.hex(' ') if pl else '(空)'))
            await self.write_frame(build_frame(*self.key, FLAG_READ, pl))
            d = await self._get_file_frame(5.0)
            if d is not None:
                self.last_payload = pl
                break
        if d is None:
            self.log('  槽位 %d: 手表无应答 (5 秒内未收到应答帧)' % self.slot)
            return None
        if len(d['payload']) == 0:
            self.log('  槽位 %d: 手表只回空应答帧 (key/flag 无文件数据)' % self.slot)
            await self.write_frame(build_frame(*self.key, FLAG_READ_CONTINUE, b''))
            d2 = await self._get_file_frame(5.0)
            if d2 is None or len(d2['payload']) == 0:
                self.log('  READ_CONTINUE 仍为空应答, 该 key 不可读')
                return None
            d = d2

        streams = {}       # (index, mtime, fmt) -> bytearray
        done = set()       # 收满 size 的流
        t0 = time.monotonic()
        last_pct = -1
        retries = 0
        finished = False
        total_size = 0
        while not finished:
            rec = parse_device_file(d['payload'])
            if rec is None:
                self.log('  非文件应答负载(%d 字节): %s' %
                         (len(d['payload']), d['payload'].hex(' ')))
                retries += 1
                if retries > 2:
                    self.log('  手表未返回文件数据 (只回空应答), 停止')
                    break
                await self.write_frame(build_frame(*self.key, FLAG_READ_CONTINUE, b''))
                d = await self._get_file_frame(10.0)
                if d is None:
                    break
                continue
            key = (rec['mindex'], rec['mtime'], rec['fmt'])
            content = rec['content']
            if rec['off'] == 0:
                streams[key] = bytearray()
                self.log('  开始接收: index=%d time=%d fmt=%d size=%d' %
                         (rec['mindex'], rec['mtime'], rec['fmt'], rec['size']))
                total_size = rec['size']
            if rec['size'] == 0:
                self.log('  空文件 (size=0), 跳过')
                streams.pop(key, None)
                await self.write_frame(build_frame(*self.key, FLAG_READ_CONTINUE, b''))
                d = await self._get_file_frame(10.0)
                if d is None:
                    break
                continue
            if rec['size'] > 8 * 1024 * 1024:
                raise RuntimeError('手表报告的文件大小异常: %d 字节' % rec['size'])
            streams.setdefault(key, bytearray())
            streams[key] += content
            got = len(streams[key])
            if rec['size'] > 0 and got >= rec['size']:
                self.log('  文件完成: %d 字节 (槽位 %d)' % (got, rec['mindex']))
                done.add(key)
                break
            if len(content) == 0:
                self.log('  手表无后续数据 (已收 %d/%d)' % (got, rec['size']))
                break
            pct = got * 100 // rec['size']
            if pct != last_pct:
                last_pct = pct
                speed = got / max(time.monotonic() - t0, 0.001)
                sys.stdout.write('\r  读取 %3d%%  (%d/%d 字节, %.0f B/s)   ' %
                                 (pct, got, rec['size'], speed))
                sys.stdout.flush()
            # 请求下一块
            await self.write_frame(build_frame(*self.key, FLAG_READ_CONTINUE, b''))
            d = await self._get_file_frame(10.0)
            if d is None:
                retries += 1
                if retries >= 3:
                    self.log('  连续无应答, 结束 (已收 %d/%d)' % (got, rec['size']))
                    finished = True
                    break
                await asyncio.sleep(1.0)
                await self.write_frame(build_frame(*self.key, FLAG_READ_CONTINUE, b''))
                d = await self._get_file_frame(10.0)
                if d is None:
                    self.log('  连续无应答, 结束 (已收 %d/%d)' % (got, rec['size']))
                    finished = True
                    break
        sys.stdout.write('\n')
        files = {k: bytes(v) for k, v in streams.items() if v}
        if not files:
            return None
        return files, done


def save_read_files(files, done, out_dir, label):
    """把读到的流保存为 .bin 文件, 返回 [(路径, 字节数, 完整?)]; 不完整标 partial"""
    os.makedirs(out_dir, exist_ok=True)
    saved = []
    for (mindex, mtime, fmt), buf in files.items():
        ts = time.strftime('%Y%m%d_%H%M%S', time.localtime(mtime + WATCH_EPOCH)) \
            if mtime else 'unknown'
        complete = (mindex, mtime, fmt) in done
        name = '%s_%s.bin' % (label, ts)
        path = os.path.join(out_dir, name)
        with open(path, 'wb') as f:
            f.write(buf)
        saved.append((path, len(buf), complete))
    return saved


# ---------------- 诊断模式 ----------------

def _char_props(ch):
    """兼容 bleak 2.x(位掩码) 与 3.x(字符串列表) 两种属性表示"""
    p = ch.properties
    if isinstance(p, int):
        names = []
        for bit, nm in [(0x02, 'read'), (0x04, 'write-without-response'),
                        (0x08, 'write'), (0x10, 'notify'), (0x20, 'indicate')]:
            if p & bit:
                names.append(nm)
        return names
    return [str(x) for x in p]


def _has_prop(ch, name):
    return name in _char_props(ch)


async def force_mtu_negotiation(client, log=print):
    """Windows 上 GATT 读操作会触发 OS 的 ATT MTU 协商"""
    before = getattr(client, 'mtu_size', '?')
    for service in client.services:
        for ch in service.characteristics:
            if _has_prop(ch, 'read'):
                try:
                    await client.read_gatt_char(ch)
                    log('  触发 MTU 协商: 读取 %s' % ch.uuid)
                    await asyncio.sleep(2.0)
                    return before, getattr(client, 'mtu_size', '?')
                except Exception:
                    continue
    await asyncio.sleep(1.0)
    return before, getattr(client, 'mtu_size', '?')


async def debug_session(args):
    from bleak import BleakClient
    async with BleakClient(args.addr) as client:
        print('已连接: %s' % args.addr)
        print('\n== 服务与特征 ==')
        writable = []
        notifiable = []
        for service in client.services:
            print('服务 %s' % service.uuid)
            for ch in service.characteristics:
                props = _char_props(ch)
                print('   %s  [%s]' % (ch.uuid, ','.join(props)))
                if 'write' in props or 'write-without-response' in props:
                    writable.append(ch)
                if 'notify' in props or 'indicate' in props:
                    notifiable.append(ch)

        print('\n== MTU ==')
        b, a = await force_mtu_negotiation(client)
        print('  MTU: %s -> %s' % (b, a))

        if args.pair:
            print('\n== 配对 ==')
            try:
                await client.pair()
                print('  配对成功')
            except Exception as e:
                print('  配对失败: %s' % e)

        print('\n== 订阅全部通知特征, 静听 5 秒 ==')
        received = asyncio.Queue()

        def make_cb(uuid):
            def cb(_c, data, _u=uuid):
                print('  [收到] %s: %s' % (_u, bytes(data).hex(' ')))
                received.put_nowait((_u, bytes(data)))
            return cb

        for ch in notifiable:
            try:
                await client.start_notify(ch, make_cb(ch.uuid))
                print('  已订阅 %s' % ch.uuid)
            except Exception as e:
                print('  订阅失败 %s: %s' % (ch.uuid, e))
        await asyncio.sleep(5.0)

        req = build_frame(*KEY_DEVICE_INFO, FLAG_READ, b'')
        nus_tx = next((c for c in writable if str(c.uuid).lower() == NUS_TX),
                      None)
        others = [c for c in writable if str(c.uuid).lower() != NUS_TX]

        # SESSION 握手 (关键!)
        if nus_tx is not None:
            ses = build_frame(*KEY_SESSION, FLAG_CREATE, b'\xff\xff\xff\xff')
            print('\n== 发送 SESSION 握手: %s' % ses.hex(' '))
            await client.write_gatt_char(nus_tx, ses, response=True)
            await asyncio.sleep(8.0)
            print('\n== SESSION 后发送设备信息请求: %s' % req.hex(' '))
            await client.write_gatt_char(nus_tx, req, response=True)
            await asyncio.sleep(8.0)

        if nus_tx is not None:
            print('\n== 发送设备信息请求到 NUS (带应答写): %s' % req.hex(' '))
            await client.write_gatt_char(nus_tx, req, response=True)
            await asyncio.sleep(8.0)
            print('\n== 发送设备信息请求到 NUS (无应答写) ==')
            await client.write_gatt_char(nus_tx, req, response=False)
            await asyncio.sleep(8.0)

        #  dial READ 探测 (SESSION 后)
        if nus_tx is not None:
            for pl in probe_read_payloads(args.slot):
                rd = build_frame(*KEY_WATCH_FACE, FLAG_READ, pl)
                print('\n== dial READ 探测 (payload %d 字节): %s' %
                      (len(pl), rd.hex(' ')))
                try:
                    await client.write_gatt_char(nus_tx, rd, response=True)
                except Exception as e:
                    print('  写失败: %s' % e)
                    continue
                await asyncio.sleep(8.0)

        # 其他写特征逐一尝试 (SDS 0x4a02 / 杰理 0xae01 等)
        for ch in others:
            uuid = str(ch.uuid).lower()
            can_write_r = 'write' in _char_props(ch)
            print('\n== 尝试写特征 %s [%s]: %s' %
                  (uuid, ','.join(_char_props(ch)), req.hex(' ')))
            try:
                if uuid.endswith('00002a00-0000-1000-8000-00805f9b34fb'):
                    pass  # GAP 设备名, 跳过
                else:
                    await client.write_gatt_char(ch, req, response=can_write_r)
            except Exception as e:
                print('  写失败: %s' % e)
                continue
            await asyncio.sleep(8.0)

        # SDS 0x4a02 可读, 试着读一下
        for ch in others:
            if _has_prop(ch, 'read'):
                try:
                    data = await client.read_gatt_char(ch)
                    print('\n== 读取 %s: %s' % (ch.uuid, bytes(data).hex(' ')))
                except Exception as e:
                    print('\n== 读取 %s 失败: %s' % (ch.uuid, e))

        print('\n诊断结束。若上方无任何 [收到] 输出, 手表未回应任何数据。')
        return 0


# ---------------- 协议探测模式 ----------------

def probe_payload_variants(slots):
    """同一槽位的多种负载编码候选"""
    out = []
    for s in slots:
        out.append((s, '空', b''))
        out.append((s, 'u8', bytes([s & 0xff])))
        out.append((s, 'u32BE', struct.pack('>I', s)))
        out.append((s, 'u32LE', struct.pack('<I', s)))
        out.append((s, 'stream9', bytes([s & 0xff]) + struct.pack('>II', 0, 0)))
        out.append((s, 'devfile18', struct.pack('>BIIBII', 0, 0, s, 0, 0, 0)))
    return out


async def probe_one(sender, name, key, keyflag, payload, wait):
    """发一帧, 收集 wait 秒内的全部通知帧并打印"""
    while not sender.frames.empty():
        sender.frames.get_nowait()
    frame = build_frame(*key, keyflag, payload)
    print('\n[%s] TX key=0x%02x%02x flag=0x%02x payload=%s' %
          (name, key[0], key[1], keyflag,
           payload.hex(' ') if payload else '(空)'))
    print('  帧: %s' % frame.hex(' '))
    t0 = time.monotonic()
    try:
        await sender.write_frame(frame)
    except Exception as e:
        print('  写失败: %s' % e)
        return []
    got = []
    deadline = t0 + wait
    while True:
        remain = deadline - time.monotonic()
        if remain <= 0:
            break
        try:
            f = await asyncio.wait_for(sender.frames.get(), remain)
        except asyncio.TimeoutError:
            break
        got.append((time.monotonic() - t0, f))
    if not got:
        print('  -> %.1f 秒内无应答' % wait)
    for dt, f in got:
        d = parse_frame(f)
        print('  <- +%5.2fs flags=0x%02x keyflag=0x%02x payload(%d)=%s' %
              (dt, d['flags'], d['keyflag'], len(d['payload']),
               d['payload'][:64].hex(' ')))
        if len(d['payload']) >= 18:
            rec = parse_device_file(d['payload'])
            print('     疑似 BleDeviceFile: type=%d time=%d index=%d fmt=%d '
                  'size=%d off=%d content=%d' %
                  (rec['ftype'], rec['mtime'], rec['mindex'], rec['fmt'],
                   rec['size'], rec['off'], len(rec['content'])))
    return got


async def probe_file_stream(sender, name, key, wait, max_chunks):
    """READ 后用 READ_CONTINUE 拉流, 打印每块 BleDeviceFile 头"""
    got = await probe_one(sender, name, key, FLAG_READ, b'', wait)
    for i in range(max_chunks):
        recs = [parse_device_file(parse_frame(f)['payload']) for _, f in got]
        recs = [r for r in recs if r is not None]
        if not recs or recs[-1]['size'] == 0:
            return
        got = await probe_one(sender, '%s CONTINUE#%d' % (name, i + 1),
                              key, FLAG_READ_CONTINUE, b'', wait)


async def probe_devfile_continue_variants(sender, args):
    """READ 拿到首块后, 用多种 CONTINUE 负载试探续传"""
    got = await probe_one(sender, 'DEVFILE READ(首块)', KEY_DEVICE_FILE,
                          FLAG_READ, b'', args.probe_wait)
    rec = None
    for _, f in got:
        payload = parse_frame(f)['payload']
        if len(payload) >= 18:
            rec = parse_device_file(payload)
    if rec is None:
        print('  首块不是 BleDeviceFile, 跳过续传探测')
        return
    off = rec['off'] + len(rec['content'])
    variants = [
        ('空', b''),
        ('u32BE off', struct.pack('>I', off)),
        ('u32LE off', struct.pack('<I', off)),
        ('u8+u32BE off', bytes([rec['mindex'] & 0xff]) + struct.pack('>I', off)),
        ('hdr18 off', struct.pack('>BIIBII', rec['ftype'], rec['mtime'],
                                 rec['mindex'], rec['fmt'], rec['size'], off)),
        ('hdr18 off0', struct.pack('>BIIBII', rec['ftype'], rec['mtime'],
                                  rec['mindex'], rec['fmt'], rec['size'], 0)),
    ]
    for tag, pl in variants:
        await probe_one(sender, 'DEVFILE CONTINUE %s' % tag, KEY_DEVICE_FILE,
                        FLAG_READ_CONTINUE, pl, args.probe_wait)


async def probe_devfile_select(sender, args):
    """READ 带不同负载, 看是否能选中不同文件"""
    variants = [('空', b'')]
    for i in range(9):
        variants.append(('u8=%d' % i, bytes([i])))
        variants.append(('u32BE=%d' % i, struct.pack('>I', i)))
    variants.append(('path /dial/0.bin', b'/dial/0.bin\x00'))
    variants.append(('path dial0.bin', b'dial0.bin\x00'))
    for tag, pl in variants:
        await probe_one(sender, 'DEVFILE %s' % tag, KEY_DEVICE_FILE,
                        FLAG_READ, pl, args.probe_wait)


async def probe_collect(sender, key, keyflag, payload, wait):
    """静默发送一帧并收集 wait 秒内的帧, 不打印"""
    while not sender.frames.empty():
        sender.frames.get_nowait()
    await sender.write_frame(build_frame(*key, keyflag, payload))
    got = []
    deadline = time.monotonic() + wait
    while True:
        remain = deadline - time.monotonic()
        if remain <= 0:
            break
        try:
            got.append(await asyncio.wait_for(sender.frames.get(), remain))
        except asyncio.TimeoutError:
            break
    return got


async def probe_sweep(sender, args):
    """按 cmd 段扫描 key: 只发 READ 空负载, 打印每个 key 的应答摘要"""
    cmd = args.sweep_cmd
    print('\n===== key 扫描 0x%02x00..0x%02xff (READ 空负载, 每 key %.1fs) ====='
          % (cmd, cmd, args.sweep_wait))
    found = []
    for k in range(256):
        got = await probe_collect(sender, (cmd, k), FLAG_READ, b'',
                                  args.sweep_wait)
        if not got:
            print('  0x%02x%02x: 无应答' % (cmd, k))
            continue
        parts = []
        for f in got:
            d = parse_frame(f)
            parts.append('flags=0x%02x kf=0x%02x len=%d %s' %
                         (d['flags'], d['keyflag'], len(d['payload']),
                          d['payload'][:48].hex(' ')))
        print('  0x%02x%02x: %s' % (cmd, k, ' | '.join(parts)))
        if any(parse_frame(f)['payload'] for f in got):
            found.append(k)
    print('\n有数据应答的 key: %s' %
          (', '.join('0x%02x%02x' % (cmd, k) for k in found) or '(无)'))


async def probe_matrix(sender, args):
    stages = set(x.strip() for x in args.probe_stages.split(',') if x.strip())
    slots = [int(x) for x in str(args.probe_slots).split(',') if x.strip()]
    if 'wf' in stages:
        print('\n===== 1. WATCH_FACE(0x0701) READ 负载矩阵, 槽位 %s =====' % slots)
        for s, tag, pl in probe_payload_variants(slots):
            await probe_one(sender, 'WF slot=%d %s' % (s, tag),
                            KEY_WATCH_FACE, FLAG_READ, pl, args.probe_wait)

    if 'devfile' in stages:
        print('\n===== 2. DEVICE_FILE(0x0706) READ 空负载 + 续传 =====')
        await probe_file_stream(sender, 'DEVICE_FILE', KEY_DEVICE_FILE,
                                args.probe_wait, args.probe_chunks)

    if 'continue' in stages:
        print('\n===== 3. DEVICE_FILE 续传负载矩阵 =====')
        await probe_devfile_continue_variants(sender, args)

    if 'select' in stages:
        print('\n===== 4. DEVICE_FILE 选择文件矩阵 =====')
        await probe_devfile_select(sender, args)

    if 'sweep' in stages:
        await probe_sweep(sender, args)

    if 'others' in stages:
        others = [
            ('SDCARD_INFO(0x0258)', KEY_SDCARD_INFO, FLAG_READ, b''),
            ('FAT_BIN_FILE(0x0712)', KEY_FAT_BIN_FILE, FLAG_READ, b''),
            ('FAT_BIN_FILE slot0', KEY_FAT_BIN_FILE, FLAG_READ, b'\x00'),
            ('RECEIVE_DEVICE_FILE(0x0615)', KEY_RECEIVE_DEVICE_FILE, FLAG_READ, b''),
            ('WATCHFACE_ID(0x0227)', KEY_WATCHFACE_ID, FLAG_READ, b''),
            ('WATCHFACE_INDEX(0x026A)', KEY_WATCHFACE_INDEX, FLAG_READ, b''),
        ]
        print('\n===== 5. 其他候选 key =====')
        for name, key, flag, pl in others:
            await probe_one(sender, name, key, flag, pl, args.probe_wait)

    if args.probe_payload:
        key = (args.probe_key >> 8, args.probe_key & 0xff) if args.probe_key \
            else KEY_WATCH_FACE
        print('\n===== 6. 自定义负载 (key=0x%02x%02x) =====' % key)
        for hx in args.probe_payload:
            pl = bytes.fromhex(hx.replace(' ', '').replace(':', ''))
            await probe_one(sender, 'custom', key, args.probe_flag, pl,
                            args.probe_wait)


async def run_probe(args):
    client, sender = await connect_session(args)
    try:
        await probe_matrix(sender, args)
        print('\n探测结束。空 payload 应答 = 手表认可该命令但没有数据。')
        return 0
    finally:
        await client.__aexit__(None, None, None)


# ---------------- JL RCSP 探测 (0xAE00 服务) ----------------

JL_SERVICE = '0000ae00-0000-1000-8000-00805f9b34fb'
JL_WRITE = '0000ae01-0000-1000-8000-00805f9b34fb'
JL_NOTIFY = '0000ae02-0000-1000-8000-00805f9b34fb'

# 来自 APK RcspAuth.getResetAuthFlagCmdData(): FE DC BA | C0 | 06 | 0002 | 0001 | EF
RCSP_DEFAULT_FRAMES = [
    'FEDCBAC00600020001EF',
    'FEDCBAC0000000EF',
    'FEDCBAC07F0000EF',
]


async def probe_rcsp(args):
    """往 JL RCSP 服务写原始帧, 听 0xAE02 是否有应答 (只做存活判断)"""
    from bleak import BleakClient
    async with BleakClient(args.addr) as client:
        print('已连接: %s' % args.addr)
        await force_mtu_negotiation(client, log=lambda *_: None)
        print('MTU: %s' % getattr(client, 'mtu_size', '?'))
        q = asyncio.Queue()

        def on_notify(_c, data):
            q.put_nowait(bytes(data))

        await client.start_notify(JL_NOTIFY if not args.rcsp_notify
                                  else args.rcsp_notify, on_notify)
        print('已订阅 %s' % (args.rcsp_notify or JL_NOTIFY))
        await asyncio.sleep(0.5)
        write_uuid = args.rcsp_write or JL_WRITE
        frames = args.rcsp_frame or RCSP_DEFAULT_FRAMES
        for hx in frames:
            data = bytes.fromhex(hx.replace(' ', ''))
            while not q.empty():
                q.get_nowait()
            print('\nTX RCSP -> %s: %s' % (write_uuid, data.hex(' ')))
            try:
                await client.write_gatt_char(write_uuid, data, response=False)
            except Exception as e:
                print('  写失败: %s' % e)
                continue
            deadline = time.monotonic() + args.probe_wait
            t0 = deadline - args.probe_wait
            got = 0
            while True:
                remain = deadline - time.monotonic()
                if remain <= 0:
                    break
                try:
                    d = await asyncio.wait_for(q.get(), remain)
                except asyncio.TimeoutError:
                    break
                got += 1
                print('  RX +%.2fs: %s' % (time.monotonic() - t0, d.hex(' ')))
            if not got:
                print('  -> %.1f 秒内无应答' % args.probe_wait)
        return 0


# ---------------- 扫描 / 主流程 ----------------

async def scan(timeout=8.0):
    from bleak import BleakScanner
    print('扫描蓝牙设备中 (%.0f 秒)...' % timeout)
    devices = await BleakScanner.discover(timeout=timeout, return_adv=True)
    watches, others = [], []
    for d, adv in devices.values():
        uuids = [str(u).lower() for u in (adv.service_uuids or [])]
        entry = (d.address, d.name or '(未知名称)')
        if NUS_SERVICE in uuids:
            watches.append(entry)
        elif d.name:
            others.append(entry)
    if watches:
        print('疑似手表 (带 Nordic UART 服务):')
        for a, n in watches:
            print('   %s  %s   <-- 推荐' % (a, n))
    else:
        print('未发现带 Nordic UART 服务的设备。')
    if others:
        print('其他已命名设备:')
        for a, n in others[:20]:
            print('   %s  %s' % (a, n))
    if not watches and not others:
        print('(没有任何已命名设备, 请确认手表处于配对/连接模式)')
    return watches, others


async def pick_device(args):
    from bleak import BleakScanner
    devices = await BleakScanner.discover(timeout=8.0, return_adv=True)
    cands = []
    for d, adv in devices.values():
        uuids = [str(u).lower() for u in (adv.service_uuids or [])]
        if NUS_SERVICE in uuids:
            cands.append(d)
        elif args.name and d.name and args.name.lower() in d.name.lower():
            cands.append(d)
    if not cands:
        return None
    if len(cands) > 1 and not args.addr:
        print('发现多个候选设备:')
        for i, d in enumerate(cands):
            print('   [%d] %s  %s' % (i, d.address, d.name))
        pick = input('选择序号 (默认 0): ').strip()
        idx = int(pick) if pick.isdigit() and int(pick) < len(cands) else 0
        return cands[idx]
    return cands[0]


async def connect_session(args, sender_cls=WatchFaceSender):
    """连接 + MTU 协商 + 订阅通知 + SESSION 握手 + 设备信息; 返回 BleakClient"""
    from bleak import BleakClient
    client = await BleakClient(args.addr).__aenter__()
    if args.pair:
        try:
            await client.pair()
            print('已配对')
        except Exception as e:
            print('配对失败(继续尝试): %s' % e)
    print('已连接: %s (MTU %s)' % (args.addr, getattr(client, 'mtu_size', '?')))
    mtu_before = getattr(client, 'mtu_size', 23)
    await force_mtu_negotiation(client, log=lambda *_: None)
    mtu = getattr(client, 'mtu_size', 23)
    if mtu != mtu_before:
        print('MTU 协商: %s -> %s' % (mtu_before, mtu))
    # 注意: 通知回调必须注册在实际消费队列的那个对象上
    sender = sender_cls(client, args.slot)
    try:
        await client.start_notify(NUS_RX, sender.on_notify)
    except Exception as e:
        await client.__aexit__(None, None, None)
        raise RuntimeError('手表缺少通知特征 %s (%s), 请确认设备型号' % (NUS_RX, e))
    await asyncio.sleep(0.5)
    await sender.login()
    info = await sender.read_device_info()
    if info and info.get('bleName'):
        print('设备: %s (平台 %s, %s, 固件 %s)' %
              (info.get('bleName'), info.get('platform'),
               info.get('prototype'), info.get('firmwareFlag')))
    return client, sender


async def run_send(args):
    data = open(args.file, 'rb').read()
    print('文件: %s (%d 字节), 槽位 %d' % (args.file, len(data), args.slot))
    client, sender = await connect_session(args)
    try:
        if args.chunk:
            sender.chunk = args.chunk
        print('分块大小: %d 字节' % sender.chunk)
        print('开始传输表盘... (若手表屏幕出现确认提示请点击确认)')
        res = await sender.send_stream(data)
        print('字节已全部推入手表: %d/%d (%.1f 秒, %s)'
              % (res['sent'], res['total'], res['seconds'], res.get('note', '')))
        await client.__aexit__(None, None, None)
        client = None
        print('离线核实表盘是否被手表接受 ( %s )' % args.addr)
        v = await verify_applied(args.addr, args.slot, wait=args.wait,
                                 settle=args.verify)
        if v['ok']:
            print('写入成功且已核实: %s。表盘应已生效 (槽位 %d)。'
                  % (v['reason'], args.slot))
            return 0
        print('警告: %s —— 不能确认表盘已生效, 请勿据此认为刷写成功!'
              % v['reason'])
        return 2
    finally:
        if client is not None:
            await client.__aexit__(None, None, None)
    return 0


async def run_read(args):
    client, reader = await connect_session(args, WatchFaceReader)
    try:
        if args.read_key:
            reader.key = (args.read_key >> 8, args.read_key & 0xff)
        use_slot_probes = reader.key == KEY_WATCH_FACE
        slots = list(range(8)) if (args.read_all and use_slot_probes) \
            else [args.slot]
        results = []
        for s in slots:
            reader.slot = s
            print('\n== 读取槽位 %d ==' % s)
            if use_slot_probes:
                payloads = [reader.last_payload] if reader.last_payload \
                    else probe_read_payloads(s)
            else:
                payloads = [b'']
            res = await reader.read_slot(payloads)
            if res is None:
                print('槽位 %d: 无文件' % s)
                continue
            files, done = res
            label = 'dial_slot%d' % s if use_slot_probes \
                else 'key%02x%02x' % reader.key
            saved = save_read_files(files, done, args.out, label)
            for path, n, complete in saved:
                results.append((path, n, complete))
                print('已保存: %s (%d 字节%s)' %
                      (path, n, '' if complete else ' [不完整]'))
        if not results:
            if use_slot_probes:
                print('\n未读到表盘: 该固件对 WATCH_FACE(0x0701) 的 READ 只回空 ACK。'
                      '\n实测 0x0700-0x07ff 全段只有 0x0706(DEVICE_FILE) 有数据, '
                      '且内容为设备日志。')
            return 1
        print('\n读取结束: %d 个文件' % len(results))
        for path, n, complete in results:
            print('  %s (%d 字节)' % (path, n))
        return 0
    finally:
        await client.__aexit__(None, None, None)


async def run(args):
    if args.dry_run:
        if args.read or args.read_all:
            print('READ 请求帧(空payload):')
            print(build_frame(*KEY_WATCH_FACE, FLAG_READ, b'').hex(' '))
            print('READ_CONTINUE 帧:')
            print(build_frame(*KEY_WATCH_FACE, FLAG_READ_CONTINUE, b'').hex(' '))
            print('READ 探测负载 2~4:')
            for pl in probe_read_payloads(args.slot)[1:]:
                print('  %s' % build_frame(*KEY_WATCH_FACE, FLAG_READ, pl).hex(' '))
            return 0
        data = open(args.file, 'rb').read()
        pkt = bytes([args.slot]) + struct.pack('>II', len(data), 0) + data[:16]
        print('首帧 (%d 字节):' % (18 + len(pkt)))
        print(build_frame(*KEY_WATCH_FACE, FLAG_UPDATE, pkt).hex(' '))
        print('设备信息请求帧:')
        print(build_frame(*KEY_DEVICE_INFO, FLAG_READ).hex(' '))
        return 0

    if not args.addr:
        print('未指定 --addr, 开始扫描...')
        dev = await pick_device(args)
        if dev is None:
            print('找不到候选手表设备。可先用 --scan 查看, 再用 --addr 指定。')
            return 1
        args.addr = dev.address
        print('选中设备: %s (%s)' % (dev.name, dev.address))

    if args.read or args.read_all:
        return await run_read(args)
    return await run_send(args)


def main():
    ap = argparse.ArgumentParser(description='AM05_S09 表盘蓝牙发送/读取工具')
    ap.add_argument('--file', help='要发送的表盘 .bin 文件')
    ap.add_argument('--addr', help='手表蓝牙 MAC 地址')
    ap.add_argument('--name', help='按设备名模糊匹配(代替 --addr)')
    ap.add_argument('--slot', type=int, default=0, help='表盘槽位, 默认 0')
    ap.add_argument('--chunk', type=int, default=0,
                    help='流分块大小(字节), 默认取手表 ioBufferSize, 上限 480')
    ap.add_argument('--scan', action='store_true', help='仅扫描设备')
    ap.add_argument('--read', action='store_true',
                    help='从手表读取 --slot 槽位的表盘 .bin')
    ap.add_argument('--read-all', action='store_true',
                    help='依次读取槽位 0..7, 全部保存到 --out')
    ap.add_argument('--out', default='dial_read',
                    help='读取保存目录, 默认 dial_read')
    ap.add_argument('--read-key', type=lambda x: int(x, 0),
                    help='读取用的 key, 默认 0x0701(表盘); 0x0706=设备文件')
    ap.add_argument('--debug', action='store_true',
                    help='诊断模式: 列出服务/监听全部通知/尝试多种发送方式')
    ap.add_argument('--probe', action='store_true',
                    help='协议探测: 试多种 key/负载并打印原始应答(需要 --addr)')
    ap.add_argument('--probe-wait', type=float, default=2.5,
                    help='每次探测收集应答的秒数, 默认 2.5')
    ap.add_argument('--probe-slots', default='0,1',
                    help='探测槽位列表, 默认 0,1')
    ap.add_argument('--probe-stages', default='wf,devfile,continue,select,others',
                    help='探测阶段: wf,devfile,continue,select,sweep,others')
    ap.add_argument('--sweep-cmd', type=lambda x: int(x, 0), default=0x07,
                    help='key 扫描的 cmd 段, 默认 0x07 (即 0x0700..0x07ff)')
    ap.add_argument('--sweep-wait', type=float, default=0.8,
                    help='key 扫描每 key 等待秒数, 默认 0.8')
    ap.add_argument('--probe-chunks', type=int, default=4,
                    help='READ_CONTINUE 最多续传块数, 默认 4')
    ap.add_argument('--probe-key', type=lambda x: int(x, 0),
                    help='自定义探测 key, 如 0x0701')
    ap.add_argument('--probe-flag', type=lambda x: int(x, 0), default=0x10,
                    help='自定义探测 keyflag, 默认 0x10(READ)')
    ap.add_argument('--probe-payload', action='append', default=[],
                    help='自定义探测 payload(hex), 可重复')
    ap.add_argument('--probe-rcsp', action='store_true',
                    help='探测杰理 RCSP 服务(0xAE00)是否存活: 发原始帧听 0xAE02')
    ap.add_argument('--rcsp-frame', action='append', default=[],
                    help='自定义 RCSP 帧(hex), 可重复')
    ap.add_argument('--rcsp-write', help='RCSP 写特征 UUID (默认 0xAE01)')
    ap.add_argument('--rcsp-notify', help='RCSP 通知特征 UUID (默认 0xAE02)')
    ap.add_argument('--pair', action='store_true',
                    help='连接前先与手表配对(需要系统弹窗确认)')
    ap.add_argument('--dry-run', action='store_true',
                    help='只打包不发送(仅 --file 生效)')
    ap.add_argument('--verify', type=float, default=25.0,
                    help='离线核实的观察期秒数, 期间手表断线即判失败, 默认 25')
    ap.add_argument('--wait', type=float, default=12.0,
                    help='写完到离线核实之间留给手表落盘/重启的秒数, 默认 12')
    args = ap.parse_args()

    if args.scan:
        asyncio.run(scan())
        return
    if args.probe_rcsp:
        if not args.addr:
            print('--probe-rcsp 需要 --addr')
            return
        try:
            sys.exit(asyncio.run(probe_rcsp(args)))
        except Exception as e:
            print('错误: %s' % e)
            sys.exit(1)
        return
    if args.probe:
        if not args.addr:
            print('--probe 需要 --addr')
            return
        try:
            sys.exit(asyncio.run(run_probe(args)))
        except Exception as e:
            print('错误: %s' % e)
            sys.exit(1)
        return
    if args.debug:
        if not args.addr:
            print('--debug 需要 --addr')
            return
        try:
            sys.exit(asyncio.run(debug_session(args)))
        except Exception as e:
            print('错误: %s' % e)
            sys.exit(1)
        return
    if not args.file and not (args.read or args.read_all):
        ap.print_help()
        return
    try:
        sys.exit(asyncio.run(run(args)))
    except KeyboardInterrupt:
        print('\n已取消')
        sys.exit(130)
    except Exception as e:
        print('错误: %s' % e)
        sys.exit(1)


if __name__ == '__main__':
    main()
