#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""导出"黄金帧向量"给 WatchFaceStudio 的 --selftest-maintenance 比对。

C# 与 Python 是同一协议的两份实现；本项目的头号事故就是"帧写错、手表逐帧拒绝、
工具却报成功"。这份向量是唯一能在没有真机时抓住协议级错误的东西，所以它由
**Python 侧算出真值**（send_ble 已对真机验证过），C# 侧只做断言。
"""
import json
import os
import struct

import send_ble as sb

# (名称, cmd, key, keyflag, payload)
FRAMES = [
    ('session-create-handshake', 0x03, 0x02, 0x20, b'\xff\xff\xff\xff'),
    ('device-info-read', 0x02, 0x3e, 0x10, b''),
    ('identity-bind-update', 0x03, 0x01, 0x00, b'\x10'),
    ('watchface-switch', 0x02, 0x1f, 0x00, b'\x01'),
    ('time-sync-nonascii', 0x02, 0x01, 0x00, bytes(range(0x80, 0x86))),
    ('stream-first-block-ota', 0x07, 0x0d, 0x00,
     struct.pack('>BII', 0, 2990368, 0) + b'\x5a\x5a' + bytes(range(0, 32))),
    ('stream-first-block-ui', 0x07, 0x05, 0x00,
     struct.pack('>BII', 0, 11781119, 0) + b'UI\x00S09_V2\x00' + b'\x00' * 26),
]

# (名称, slot, total, offset, 取哪个真实文件的前 1018 字节)
STREAMS = [
    ('ui-pack-head', 0, 11781119, 0,
     'firmware/1772612478717_S09_V2_ui_pack__v002_20260130_163405.bin'),
    ('watchface-flat30005', 0, 30132, 0, 'oem_make/1/flat_30005.bin'),
]

# (名称, status, errcode, total, completed)
ACKS = [
    ('ok-clean', 0, 0, 30132, 30132),
    ('transient-wipe', 1, 3, 30132, 25450),
    ('transient-confirm', 0, 5, 30132, 25450),
    ('reject', 2, 1, 30132, 0),
]

# 短包规则的反向用例：本项目的硬性事实是"空 ACK / 短 ACK 不能当成功"
# （固件对任意 key 都回空 ACK），因此 TryParseAck 对 <9 字节必须返回 false。
# 第三条是配对的正向控制：证明 false 来自长度检查，而不是"永远返回 false"。
# (名称, 原始 payload 字节, 期望 TryParseAck 返回值, 期望字段 (status, errcode, total, completed) 或 None)
SHORT_ACKS = [
    ('empty-ack', b'', False, None),
    ('eight-bytes-truncated', struct.pack('>BII', (1 << 4) | 3, 30132, 25450)[:8], False, None),
    ('nine-bytes-control', struct.pack('>BII', (1 << 4) | 3, 30132, 25450), True, (1, 3, 30132, 25450)),
]


def main():
    os.makedirs('vectors', exist_ok=True)
    frames = [{'name': n, 'cmd': c, 'key': k, 'keyflag': f,
               'payload_hex': p.hex().upper(),
               'frame_hex': sb.build_frame(c, k, f, p).hex().upper()}
              for n, c, k, f, p in FRAMES]

    streams = []
    for n, slot, total, offset, path in STREAMS:
        with open(path, 'rb') as fh:
            blob = fh.read(sb.DEFAULT_CHUNK)
        payload = struct.pack('>BII', slot, total, offset) + blob
        streams.append({'name': n, 'slot': slot, 'total': total, 'offset': offset,
                        'chunk_hex': blob.hex().upper(),
                        'payload_hex': payload.hex().upper(),
                        'frame_hex': sb.build_frame(0x07, 0x01, 0x00, payload).hex().upper()})

    acks = [{'name': n, 'status': s, 'errcode': e, 'total': t, 'completed': c,
             'payload_hex': struct.pack('>BII', (s << 4) | e, t, c).hex().upper()}
            for n, s, e, t, c in ACKS]

    short_acks = []
    for n, raw, expect_ok, fields in SHORT_ACKS:
        item = {'name': n, 'len': len(raw), 'expect_ok': expect_ok,
                'payload_hex': raw.hex().upper()}
        if fields is not None:
            s, e, t, c = fields
            item.update({'status': s, 'errcode': e, 'total': t, 'completed': c})
        short_acks.append(item)

    out = {'generated_by': 'export_frame_vectors.py', 'chunk': sb.DEFAULT_CHUNK,
           'frames': frames, 'streams': streams, 'acks': acks, 'short_acks': short_acks}
    with open('vectors/frames.json', 'w', encoding='utf-8') as fh:
        json.dump(out, fh, ensure_ascii=False, indent=1)
    print('已写 vectors/frames.json: %d 帧 / %d 流块 / %d 应答 / %d 短应答'
          % (len(frames), len(streams), len(acks), len(short_acks)))


if __name__ == '__main__':
    main()
