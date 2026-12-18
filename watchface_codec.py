# -*- coding: utf-8 -*-
"""
AM05_S09 watch-face bin codec (store format).

Container layout (all little-endian):
  u16 @0   totalImages
  u16 @2   0x0200 | elementCount
  u32 @4   dataStart (offset of first image blob)
  u16 @8   0
  u16 @10  previewW
  u16 @12  previewH
  u16 @14  0
  u16 @16  0
  elements @18: (elementCount-1) * 20 bytes, then a 6-byte final entry:
      [u8 count][u8 type][u8 gravity][u8 ignoreBlack][u16 zero]
      [u32 blockEnd][u16 endImageIdx][u16 w][u16 h][u16 x][u16 y]   (not in final entry)
  sizes table: totalImages * u32   (every entry is a multiple of 4)
  image blobs from dataStart, in element order.

Image blob:
  row table: [u16 ts][u16 b0] + (n-1)*[u16 a][u16 b]     (n = ts/4 = height)
      row k: byteLen = b_k >> 5, flag = b_k & 31, a_k = rowStart & 0xffff
      flag bit0 set <=> rowStart >= 65536 (blob exceeds u16 addressing)
  row data sequential from offset ts; blob zero-padded to a multiple of 4.
  Row records (element type < 0x80, RGB565):
      [0x80|n][u16 color BE]        run of n pixels
      [n][n * u16 color BE]         n raw pixels
  Row records (element type >= 0x80, A8 + RGB565):
      [0x80|n][u8 a][u16 color BE]  run of n pixels
      [n][n * (u8 a, u16 color BE)] n raw pixels
  Colors are byte-swapped RGB565 ("reorder_color_byte_as_asic").

Pointer image blob (element type & 0x7f in {3,4,5}: hour/minute/second hand,
uncompressed, no row table):
  stride = align4(w*3); blob = stride * h bytes exactly
  per pixel: [u8 alpha][u16 color BE]; transparent pixel written as A=0, color=0xFFFF
"""
import struct


# ---------------- container ----------------

def parse_container(data):
    if len(data) < 18:
        raise ValueError('file too small')
    total_images, hdr2 = struct.unpack_from('<HH', data, 0)
    if hdr2 & 0xff00 != 0x0200:
        raise ValueError('bad magic: %#06x' % hdr2)
    elem_count = hdr2 & 0xff
    if elem_count == 0:
        raise ValueError('no elements')
    data_start = struct.unpack_from('<I', data, 4)[0]
    r8, pw, ph, r14, r16 = struct.unpack_from('<HHHHH', data, 8)
    elements = []
    pos = 18
    for i in range(elem_count):
        if i == elem_count - 1:
            count, typ, grav, ib = struct.unpack_from('<BBBB', data, pos)
            zero = struct.unpack_from('<H', data, pos + 4)[0]
            elements.append(dict(count=count, type=typ, gravity=grav, ignoreBlack=ib,
                                 zero=zero, blockEnd=None, endImageIdx=None,
                                 w=None, h=None, x=None, y=None))
            pos += 6
        else:
            (count, typ, grav, ib, zero, blockEnd, endIdx,
             w, h, x, y) = struct.unpack_from('<BBBBHIHHHHH', data, pos)
            elements.append(dict(count=count, type=typ, gravity=grav, ignoreBlack=ib,
                                 zero=zero, blockEnd=blockEnd, endImageIdx=endIdx,
                                 w=w, h=h, x=x, y=y))
            pos += 20
    if total_images != sum(e['count'] for e in elements):
        raise ValueError('image count mismatch')
    sizes = struct.unpack_from('<%dI' % total_images, data, pos)
    if data_start != pos + 4 * total_images:
        raise ValueError('dataStart mismatch: %d != %d' % (data_start, pos + 4 * total_images))
    return dict(totalImages=total_images, header2=hdr2, elements=elements,
                sizes=list(sizes), dataStart=data_start, previewW=pw, previewH=ph,
                reserved8=r8, reserved14=r14, reserved16=r16, sizesOff=pos)


def sniff_image(blob):
    """判定图片编码；未知格式返回 'unknown'，调用方必须显式报错，
    绝不回退到 RLE 猜测（silent 花屏曾导致手表看门狗重启）。

    新版帧压缩判据是结构性的：24 字节头里偏移 4 的大端 u32 恰为 blob 长度 - 4
    （样表 66 张图实测全命中）。首 2 字节 u16 随图片几何变化，不能作白名单。
    """
    if not blob:
        return 'unknown'
    if blob[:4] == b'WFB\x00':
        return 'wfb'
    if len(blob) < 24:
        return 'unknown'
    ts = struct.unpack_from('<H', blob, 0)[0]
    if ts != 0 and ts % 4 == 0 and 0 < ts <= 4 * 466:
        return 'rle'
    if struct.unpack_from('>I', blob, 4)[0] == len(blob) - 4:
        return 'ezip_frame'
    return 'unknown'


def check_row_tables(data):
    """严格校验容器里每张图的行表是否符合官方约定。

    官方约定(已对多份商店表盘实测):
      * 行表项 a  = 该行起始偏移的低 16 位 (pos & 0xffff)
      * 行表项 b  = (行长 << 5) | 回绕次数, 低 5 位是 pos >> 16 (64K 回绕次数!)
      * 行数据按行连续存放, 末尾补 0~3 字节 0 对齐
    这里逐行核对, 任何一条不符都会让固件按错误偏移取行 -> 花屏甚至看门狗重启。

    返回问题描述列表 (空列表 = 全部合规)。
    """
    c = parse_container(data)
    problems = []
    for ei, j, gi, off, sz in image_spans(c):
        el = c['elements'][ei]
        blob = data[off:off + sz]
        if is_pointer_type(el['type']) or sniff_image(blob) != 'rle':
            continue    # 指针图未压缩 / 新版帧压缩无 RLE 行表，均不适用本校验
        try:
            ts, b0 = struct.unpack_from('<HH', blob, 0)
        except struct.error:
            problems.append('元素%d 图%d: 行表头截断' % (ei, j))
            continue
        if ts == 0 or ts % 4:
            problems.append('元素%d 图%d: 行表大小非法 %d' % (ei, j, ts))
            continue
        n = ts // 4
        pos = ts
        for k in range(n):
            if k == 0:
                a, b = ts, b0
            else:
                a, b = struct.unpack_from('<HH', blob, 4 * k)
            ln, flag = _row_len(b)
            if a != (pos & 0xffff):
                problems.append('元素%d 图%d 行%d: 偏移字段 %d != %d'
                                % (ei, j, k, a, pos & 0xffff))
            if flag != (pos >> 16):
                problems.append('元素%d 图%d 行%d: 回绕计数 %d != %d'
                                % (ei, j, k, flag, pos >> 16))
            if pos + ln > len(blob):
                problems.append('元素%d 图%d 行%d: 行数据越界' % (ei, j, k))
                break
            pos += ln
        pad = len(blob) - pos
        if pad < 0 or pad > 3 or any(blob[pos:]):
            problems.append('元素%d 图%d: 尾部填充异常 (%d 字节)' % (ei, j, pad))
    return problems


def image_spans(c):
    """Yield (elemIndex, imgIndexInElem, globalImgIndex, startOffset, size) for every image."""
    start = c['dataStart']
    gi = 0
    for ei, el in enumerate(c['elements']):
        for j in range(el['count']):
            yield ei, j, gi, start, c['sizes'][gi]
            start += c['sizes'][gi]
            gi += 1
        if el['blockEnd'] is not None and start != el['blockEnd']:
            raise ValueError('element %d block end mismatch: %d != %d' % (ei, start, el['blockEnd']))


def build_container(meta, image_blobs):
    """meta: dict with elements/preview/header2 etc; image_blobs: list of bytes in element order."""
    total = len(image_blobs)
    if total != sum(e['count'] for e in meta['elements']):
        raise ValueError('image count mismatch')
    n = len(meta['elements'])
    sizes_off = 18 + 20 * (n - 1) + 6
    data_start = sizes_off + 4 * total
    hdr2 = meta.get('header2', 0x0200 | n)
    if hdr2 & 0xff != n:
        raise ValueError('header2/element count mismatch')
    out = bytearray()
    out += struct.pack('<HHIHHHHH', total, hdr2, data_start,
                       meta.get('reserved8', 0),
                       meta['previewW'], meta['previewH'],
                       meta.get('reserved14', 0), meta.get('reserved16', 0))
    gi = 0
    acc = data_start
    for i, el in enumerate(meta['elements']):
        if i == n - 1:
            out += struct.pack('<BBBBH', el['count'], el['type'], el['gravity'],
                               el['ignoreBlack'], el['zero'])
        else:
            for j in range(el['count']):
                acc += len(image_blobs[gi])
                gi += 1
            out += struct.pack('<BBBBHIHHHHH', el['count'], el['type'], el['gravity'],
                               el['ignoreBlack'], el['zero'], acc, gi,
                               el['w'], el['h'], el['x'], el['y'])
    for blob in image_blobs:
        out += struct.pack('<I', len(blob))
    for blob in image_blobs:
        out += blob
    return bytes(out)


# ---------------- image codec ----------------

def _row_len(b):
    return b >> 5, b & 31


def decode_image(blob, alpha=False):
    """Decode one image blob -> (pixels, width, height).
    pixels: flat list of (color565, alpha) tuples, row-major."""
    ts, b0 = struct.unpack_from('<HH', blob, 0)
    if ts == 0 or ts % 4:
        raise ValueError('bad table size %d' % ts)
    n = ts // 4
    bs = [b0]
    for k in range(1, n):
        bs.append(struct.unpack_from('<H', blob, 4 * k + 2)[0])
    pixels = []
    width = None
    pos = ts
    for k in range(n):
        ln, flag = _row_len(bs[k])
        blk = blob[pos:pos + ln]
        if len(blk) != ln:
            raise ValueError('row %d truncated' % k)
        row = _decode_row(blk, alpha)
        if width is None:
            width = len(row)
        elif len(row) != width:
            raise ValueError('row %d width %d != %d' % (k, len(row), width))
        pixels.extend(row)
        pos += ln
    pad = len(blob) - pos
    if pad < 0 or pad > 3 or any(blob[pos:]):
        raise ValueError('bad tail padding (%d bytes)' % pad)
    return pixels, width, n


def _decode_row(blk, alpha):
    row = []
    p = 0
    ln = len(blk)
    if alpha:
        while p < ln:
            code = blk[p]; p += 1
            if code >= 0x80:
                cnt = code & 0x7f
                a = blk[p]; col = (blk[p + 1] << 8) | blk[p + 2]; p += 3
                row.extend([(col, a)] * cnt)
            else:
                for _ in range(code):
                    row.append(((blk[p + 1] << 8) | blk[p + 2], blk[p])); p += 3
    else:
        while p < ln:
            code = blk[p]; p += 1
            if code >= 0x80:
                cnt = code & 0x7f
                col = (blk[p] << 8) | blk[p + 1]; p += 2
                row.extend([(col, 255)] * cnt)
            else:
                for _ in range(code):
                    row.append(((blk[p] << 8) | blk[p + 1], 255)); p += 2
    if p != ln:
        raise ValueError('row overrun by %d bytes' % (p - ln))
    return row


def encode_image(pixels, width, alpha=False):
    """Encode (r,g,b,a)-style pixel list (flat, row-major) into a blob."""
    height = len(pixels) // width
    # to (color565, a) pairs
    if alpha:
        ca = []
        for (col, a) in pixels:
            ca.append((col, a))
    else:
        ca = [(col, 255) for (col, a) in pixels]
    rows = []
    tbl = bytearray()  # starts with (ts, b0) placeholder pair
    data = bytearray()
    ts = 4 * height
    pos = ts
    for k in range(height):
        row = ca[k * width:(k + 1) * width]
        enc = _encode_row(row, alpha)
        ln = len(enc)
        # 官方约定: 低 5 位的 flag = 该行起始偏移的 64K 回绕次数 (pos >> 16),
        # 不是简单的 0/1 布尔。写错会让固件按错误偏移取行 -> 花屏/看门狗重启。
        flag = pos >> 16
        b = (ln << 5) | flag
        if k == 0:
            tbl += struct.pack('<HH', ts, b)
        else:
            tbl += struct.pack('<HH', pos & 0xffff, b)
        data += enc
        pos += ln
    blob = bytes(tbl) + bytes(data)
    pad = (-len(blob)) % 4
    blob += b'\x00' * pad
    return blob


def _encode_row(row, alpha):
    """Greedy RLE: emit a run when >=3 equal pixels, else raw."""
    out = bytearray()
    i = 0
    n = len(row)
    while i < n:
        j = i
        while j < n and row[j] == row[i]:
            j += 1
        run = j - i
        if run >= 3:
            while run > 0:
                take = min(run, 0x7f)
                col, a = row[i]
                if alpha:
                    out.append(0x80 | take)
                    out.append(a)
                    out += struct.pack('>H', col)
                else:
                    out.append(0x80 | take)
                    out += struct.pack('>H', col)
                i += take
                run -= take
        else:
            # gather raw pixels (up to 0x7f) while next run < 3
            start = i
            while i < n and i - start < 0x7f:
                k = i
                while k < n and row[k] == row[i]:
                    k += 1
                if k - i >= 3:
                    break
                i = k
            cnt = i - start
            if cnt > 0x7f:          # 计数字段只有 7 位, 超出会被误读成 run 记录
                cnt = 0x7f
                i = start + 0x7f
            out.append(cnt)
            for idx in range(start, i):
                col, a = row[idx]
                if alpha:
                    out.append(a)
                    out += struct.pack('>H', col)
                else:
                    out += struct.pack('>H', col)
    return bytes(out)


# ---------------- pointer image codec (uncompressed A8 + RGB565) ----------------

def is_pointer_type(typ):
    """0x03/0x04/0x05 = 时/分/秒针 (bit7 仍置 1, 即 0x83/0x84/0x85)。"""
    return (typ & 0x7f) in (3, 4, 5)


def decode_pointer_blob(blob, w, h):
    """未压缩指针图 -> (pixels, w, h); pixels: [(color565, a)] 行优先。
    行步长 align4(w*3), 行尾补 0; 整块大小恰好 stride*h。"""
    stride = (w * 3 + 3) // 4 * 4
    if len(blob) != stride * h:
        raise ValueError('pointer blob size %d != stride*h %d (%dx%d)'
                         % (len(blob), stride * h, w, h))
    pixels = []
    for y in range(h):
        row = y * stride
        for x in range(w):
            p = row + x * 3
            pixels.append(((blob[p + 1] << 8) | blob[p + 2], blob[p]))
        if any(blob[row + w * 3:row + stride]):
            raise ValueError('pointer row %d padding nonzero' % y)
    return pixels, w, h


def encode_pointer_blob(pixels, width):
    """[(color565, a)] -> 指针图 blob; 透明像素写 A=0/颜色 0xFFFF (与官方一致)。"""
    height = len(pixels) // width
    stride = (width * 3 + 3) // 4 * 4
    out = bytearray(stride * height)
    i = 0
    for y in range(height):
        row = y * stride
        for x in range(width):
            col, a = pixels[i]
            i += 1
            if a == 0:
                col = 0xFFFF
            p = row + x * 3
            out[p] = a
            out[p + 1] = col >> 8
            out[p + 2] = col & 0xff
    return bytes(out)


# ---------------- color helpers ----------------

def rgb565_to_rgb888(c):
    r = ((c >> 11) & 0x1f) << 3
    g = ((c >> 5) & 0x3f) << 2
    b = (c & 0x1f) << 3
    return (r | (r >> 5), g | (g >> 6), b | (b >> 5))


def rgb888_to_rgb565(r, g, b):
    return ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3)


# ---------------- PNG glue (needs Pillow) ----------------

def blob_to_image(blob, alpha=False):
    """blob -> (PIL.Image RGB/RGBA, width, height)"""
    from PIL import Image
    px, w, h = decode_image(blob, alpha)
    img = Image.new('RGBA' if alpha else 'RGB', (w, h))
    if alpha:
        img.putdata([(rgb565_to_rgb888(c) + (a,)) for c, a in px])
    else:
        img.putdata([rgb565_to_rgb888(c) for c, a in px])
    return img, w, h


def image_to_blob(img, alpha=False):
    """PIL.Image -> blob. Non-alpha elements drop the alpha channel."""
    img = img.convert('RGBA')
    w, h = img.size
    data = img.getdata()
    if alpha:
        px = [(rgb888_to_rgb565(r, g, b), a) for r, g, b, a in data]
    else:
        px = [(rgb888_to_rgb565(r, g, b), 255) for r, g, b, a in data]
    return encode_image(px, w, alpha)


def pointer_blob_to_image(blob, w, h):
    """未压缩指针图 blob -> (PIL.Image RGBA, w, h)。"""
    from PIL import Image
    px, w, h = decode_pointer_blob(blob, w, h)
    img = Image.new('RGBA', (w, h))
    img.putdata([rgb565_to_rgb888(c) + (a,) for c, a in px])
    return img, w, h


def pointer_image_to_blob(img):
    """PIL.Image RGBA -> 未压缩指针图 blob。"""
    img = img.convert('RGBA')
    w, h = img.size
    px = [(rgb888_to_rgb565(r, g, b), a) for r, g, b, a in img.getdata()]
    return encode_pointer_blob(px, w)
