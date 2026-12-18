# -*- coding: utf-8 -*-
"""1:1 复刻 oem_make/1/1.png -> AM05_S09 表盘资源 (images/ + config.json)。

参考图 2048x2048, 表盘圆心 (1024,1024); 整幅图等比缩到 466x466 即与屏幕一一对应
(参考图 r=1024 -> 屏幕 r=233)。

与旧版 make_rolex_dial.py 的区别: 旧版是用 PIL "手绘"一个近似造型, 这一版直接
拿参考图像素当底, 所以阴影、光照、3D、太阳纹、镀金件全部原样保留。

处理链:
  1. 三根指针 + 中心轴帽从参考图抠出来 -> 旋转归正 -> 缩到屏幕比例 -> 指针元素
     (0x83/0x84/0x85); 背景里指针留下的洞在极坐标下沿角度补回。
  2. 电量(左, 闪电+10%)/心跳(右, 心形+127)的图标、数字、小针抠掉, 凹槽留白。
  3. 日期(0x88, 10 张数字)与星期(0x8D, 7 张)按参考图的奶白无衬线字重绘。

打包: python pack.py oem_make/1 oem_make/1/AM05_S09_rolex.bin
"""
import hashlib
import json
import math
import os
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFilter, ImageFont
from scipy import ndimage

from rolex_ref import (SRC, OUT, REF, CX, CY, S, SC, C, NR, NT, CAP_R,
                       Polar, detect_hand_mask, refine_axis, inpaint_polar,
                       extract_hand, quantize565, normalize_pointer, feather,
                       fill_nearest)

# ---------- 参考图里三根针的标称角度与半径范围 ----------
# 参考图定格在 10:09:35 -> 时针 304.79 度 / 分针 57.5 度 / 秒针 210 度
# 每根针: 针身 (角, 半径范围, 角窗口, 阈值, 膨胀) + 短尾 (角, 半径范围, 角窗口)
# 短尾的角度是实测值, 并不是针身 +180 度 (渲染时配重是按固定钟点摆的)
HANDS = [
    # name    角      身r0  身r1  身窗口 阈值 膨胀 | 尾角   尾r0 尾r1 尾窗口
    ('hour', 304.79, 96, 548, 15.0, 14, 5, 112.0, 45, 140, 14.0),
    ('minute', 57.50, 96, 686, 15.0, 14, 5, 250.0, 45, 140, 16.0),
    ('second', 210.00, 96, 684, 3.0, 6, 7, 30.0, 45, 206, 8.0),
]
# 中心轴帽 + 三根针根部(呈 X 形)的最大半径; 背景里这一整块要挖掉
HUB_R = 96
CAP_R = 36

# ---------- 凹槽里要删掉的内容 (2048 坐标系) ----------
GAUGE_CONTENT = [
    # (x0, y0, x1, y1)
    (472, 934, 558, 1078),     # 左: 闪电图标
    (468, 1034, 682, 1238),    # 左: 小针 + 轴环
    (474, 1229, 624, 1356),    # 左: "10%"
    (1394, 924, 1592, 1084),   # 右: 心形图标
    (1330, 1034, 1530, 1238),  # 右: 小针 + 轴环
    (1378, 1229, 1572, 1356),  # 右: "127"
]

FONT_NUM = 'C:/Windows/Fonts/arial.ttf'
FONT_NUM_B = 'C:/Windows/Fonts/arialbd.ttf'

CREAM = (232, 228, 216)         # 参考图里数字的奶白色
CREAM_HI = (246, 244, 238)

# 日期/星期在屏幕上的位置 (466 坐标系)
PREVIEW = 280                  # 预览图边长(可命令行改小以压缩体积)
DIGIT_W, DIGIT_H = 20, 28      # 单个日期数字的格子
WEEK_W, WEEK_H = 42, 20        # 单个星期名的格子


def sha1_file(path):
    h = hashlib.sha1()
    with open(path, 'rb') as f:
        h.update(f.read())
    return h.hexdigest()


# ================= 指针 =================

def build_hands(img, pl):
    """抠出三根针, 返回 (精灵列表, 背景里要挖掉的掩膜)。

    每根针的精灵 = 针身 + 根部(X 形的一撇) + 短尾; 中心轴帽单独作为一层,
    放在最后画的秒针元素上 (参考图里轴帽就是压在所有针上面的)。
    """
    st = ndimage.generate_binary_structure(2, 2)
    out = []
    dig = np.zeros((REF, REF), bool)
    yy, xx = np.mgrid[0:REF, 0:REF]
    rr = np.hypot(xx - CX, yy - CY)
    for (name, ang, r0, r1, half, thr, dil,
         tang, tr0, tr1, thalf) in HANDS:
        pm = detect_hand_mask(pl, ang, r0, r1, thr=thr, shadow=6,
                              half_deg=half)
        pm |= detect_hand_mask(pl, tang, tr0, tr1, thr=thr, shadow=6,
                               half_deg=thalf)
        real = refine_axis(pm, pl, r1 * 0.45, r1 * 0.9) or ang
        cm = pl.to_cart_mask(pm)
        cm = ndimage.binary_dilation(cm, st, iterations=dil)
        # 背景要挖掉的部分: 针身/尾 (根部那一整块 hub 单独挖)
        dig |= cm
        # 精灵用: 再补上根部那一撇
        angw = np.degrees(np.arctan2(xx - CX, -(yy - CY))) % 360
        d = np.abs(((angw - real + 180) % 360) - 180)
        root = (rr < HUB_R) & (d < 21)
        cm_full = cm | root
        alpha = _alpha_from_brightness(img, cm_full, pl)
        spr, px, py = extract_hand(img, alpha, real)
        out.append((name, spr, px, py, real))
        print('  %-7s 轴线=%.2f 度  精灵 %dx%d  支点(%.1f, %.1f)' %
              (name, real, spr.width, spr.height, px, py))
    # 中心轴帽整体挖掉, 轴帽本体做成一层贴在秒针上
    dig |= (rr < HUB_R + 2)
    return out, dig


def attach_cap(hands, cap):
    """把中心轴帽贴到秒针精灵上 (秒针最后画, 正好压住所有针根)。"""
    out = []
    for name, spr, px, py, real in hands:
        if name == 'second':
            n = max(1, int(round(cap.width * SC)))
            c = cap.resize((n, n), Image.LANCZOS)
            layer = Image.new('RGBA', spr.size, (0, 0, 0, 0))
            layer.alpha_composite(c, (int(round(px - n / 2)),
                                      int(round(py - n / 2))))
            spr = Image.alpha_composite(spr, layer)
        out.append((name, spr, px, py, real))
    return out


def make_cap(img):
    """中心轴帽: 参考图中心的小金帽, 径向对称, 单独一层贴在最上面。"""
    n = CAP_R * 2
    cap = img.crop((int(CX - CAP_R), int(CY - CAP_R),
                    int(CX + CAP_R), int(CY + CAP_R))).convert('RGBA')
    m = Image.new('L', (n, n), 0)
    ImageDraw.Draw(m).ellipse([1, 1, n - 2, n - 2], fill=255)
    m = m.filter(ImageFilter.GaussianBlur(1.0))
    cap.putalpha(m)
    return cap


def _alpha_from_brightness(img, cart_mask, pl):
    """指针像素 = 明显亮于同半径盘面亮度的部分, 边界用亮度软过渡。"""
    A = np.asarray(img.convert('RGB')).astype(np.float32)
    L = A.mean(axis=2)
    # 每个半径上的盘面基准亮度 (取该半径全部角度的中位数)
    prof_base = np.median(pl.L, axis=1)
    yy, xx = np.mgrid[0:REF, 0:REF]
    rr = np.hypot(xx - CX, yy - CY)
    idx = np.clip((rr / (CX * 1.02) * NR).astype(int), 0, NR - 1)
    base = prof_base[idx]
    a = np.clip((L - base - 6) / 30.0, 0, 1)
    soft = feather(cart_mask, 3.0)
    return np.clip(a * soft, 0, 1)


# ================= 背景 =================

def build_background(img, pl, dig):
    """去掉指针/轴帽 -> 极坐标补洞 -> 去掉凹槽内容 -> 缩到 466。

    补洞结果只覆盖"洞里", 洞外一律用参考图原像素, 这样盘面细密纹理不会被
    极坐标重采样糊掉。
    """
    pm = pl.to_polar_mask(dig)
    filled = pl.to_cart(inpaint_polar(pl, pm))
    blend = feather(pl.to_cart_mask(pm), 2.5)[:, :, None]
    orig = np.asarray(img.convert('RGB')).astype(np.float32)
    bg = Image.fromarray(
        np.clip(orig * (1 - blend) + filled * blend, 0, 255).astype(np.uint8),
        'RGB')

    # 凹槽内容: 图标 / 数字 / 小针 (要把抗锯齿边缘也盖掉, 否则会留残影)
    A = np.asarray(bg).astype(np.float32)
    R, B = A[:, :, 0], A[:, :, 2]
    L = A.mean(axis=2)
    bright = (L > 105) | ((R - B) > 28)
    content = np.zeros((REF, REF), bool)
    for x0, y0, x1, y1 in GAUGE_CONTENT:
        content[y0:y1, x0:x1] |= bright[y0:y1, x0:x1]
    content = ndimage.binary_dilation(
        content, ndimage.generate_binary_structure(2, 2), iterations=4)
    bg = fill_nearest(bg, content)
    bg = bg.resize((S, S), Image.LANCZOS)
    return bg


# ================= 文字元素 =================

def _text_rgba(text, font_path, w, h, px):
    """把一段文字渲染成 RGBA 图 (奶白笔迹 + 轻微外发光)。"""
    f = _fit_font(font_path, text, w - 4, h - 6, px)
    layer = Image.new('L', (w * 3, h * 3), 0)
    ImageDraw.Draw(layer).text((w // 2, h - 4), text, font=f, fill=255,
                               anchor='ms')
    m = layer.crop((0, 0, w, h))
    glow = np.asarray(m.filter(ImageFilter.GaussianBlur(1.5))).astype(
        np.float32) / 255.0
    a = np.clip(np.asarray(m).astype(np.float32) / 255.0 + glow * 0.3, 0, 1)
    rgba = np.zeros((h, w, 4), np.uint8)
    rgba[:, :, 0] = CREAM[0]
    rgba[:, :, 1] = CREAM[1]
    rgba[:, :, 2] = CREAM[2]
    rgba[:, :, 3] = (a * 255).astype(np.uint8)
    return Image.fromarray(rgba, 'RGBA')


def make_digits():
    """日期数字 0-9: 奶白无衬线, 与参考图 "10%"/"127" 同风格。"""
    return [_text_rgba(str(d), FONT_NUM, DIGIT_W, DIGIT_H, 26) for d in range(10)]


WEEKDAYS = ['SUN', 'MON', 'TUE', 'WED', 'THU', 'FRI', 'SAT']


def make_weekdays():
    """星期名 7 张, 与参考图数字同色同质感。"""
    return [_text_rgba(w, FONT_NUM, WEEK_W, WEEK_H, 18) for w in WEEKDAYS]


def _fit_font(path, text, max_w, max_h, start):
    size = start
    while size > 6:
        f = ImageFont.truetype(path, size)
        box = f.getbbox(text)
        if box[2] - box[0] <= max_w and box[3] - box[1] <= max_h:
            return f
        size -= 1
    return ImageFont.truetype(path, 6)


# ================= 预览 =================

def compose(bg, hands, digits, weeks, date_xy, week_xy,
            hh=10, mm=9, ss=35, day=29, wday=2):
    scene = bg.convert('RGBA')
    for i, dgt in enumerate((day // 10, day % 10)):
        scene.alpha_composite(digits[dgt].convert('RGBA'),
                              (int(date_xy[0] + i * DIGIT_W), int(date_xy[1])))
    scene.alpha_composite(weeks[wday].convert('RGBA'),
                          (int(week_xy[0]), int(week_xy[1])))
    for name, spr, px, py, _ in hands:
        layer = Image.new('RGBA', (S, S), (0, 0, 0, 0))
        layer.paste(spr, (int(C - px), int(C - py)), spr)
        ang = {'hour': (hh % 12 + mm / 60) * 30, 'minute': (mm + ss / 60) * 6,
               'second': ss * 6}[name]
        scene = Image.alpha_composite(
            scene, layer.rotate(-ang, center=(C, C), resample=Image.BICUBIC))
    return scene


# ================= 主流程 =================

# 日期 / 星期在屏幕上的位置 (方案 C: 6 点位, 星期在上、日期在下)
DATE_XY = (C - DIGIT_W, 330)
WEEK_XY = (C - WEEK_W // 2, 292)


def main():
    # 可选命令行: --out 输出目录  --date X,Y  --week X,Y  --preview N
    global OUT, DATE_XY, WEEK_XY, PREVIEW
    argv = sys.argv[1:]
    i = 0
    while i < len(argv):
        if argv[i] == '--out':
            OUT = argv[i + 1]; i += 2
        elif argv[i] == '--date':
            DATE_XY = tuple(int(v) for v in argv[i + 1].split(',')); i += 2
        elif argv[i] == '--week':
            WEEK_XY = tuple(int(v) for v in argv[i + 1].split(',')); i += 2
        elif argv[i] == '--preview':
            PREVIEW = int(argv[i + 1]); i += 2
        else:
            i += 1
    os.makedirs(os.path.join(OUT, 'images'), exist_ok=True)
    img = Image.open(SRC).convert('RGB')
    pl = Polar(img)

    print('抠指针...')
    hands, dig = build_hands(img, pl)
    hands = attach_cap(hands, make_cap(img))

    print('补洞/去凹槽内容...')
    bg = build_background(img, pl, dig)

    digits = make_digits()
    weeks = make_weekdays()

    scene = compose(bg, hands, digits, weeks, DATE_XY, WEEK_XY)
    preview = quantize565(
        scene.convert('RGB').resize((PREVIEW, PREVIEW), Image.LANCZOS)).convert('RGB')

    hs = {h[0]: h for h in hands}
    elems = [
        dict(count=1, type=0x01, hasAlpha=False, ignoreBlack=4, zero=0,
             w=PREVIEW, h=PREVIEW, x=0, y=0),               # e0 预览
        dict(count=1, type=0x02, hasAlpha=False, ignoreBlack=4, zero=0,
             w=S, h=S, x=0, y=0),                           # e1 背景
        dict(count=10, type=0x88, hasAlpha=True, ignoreBlack=4, zero=0,
             w=DIGIT_W, h=DIGIT_H, x=DATE_XY[0], y=DATE_XY[1]),   # e2 日期
        dict(count=7, type=0x8D, hasAlpha=True, ignoreBlack=4, zero=0,
             w=WEEK_W, h=WEEK_H, x=WEEK_XY[0], y=WEEK_XY[1]),     # e3 星期
        dict(count=1, type=0x83, hasAlpha=True, ignoreBlack=0,
             zero=_hand_zero(hs['hour']),
             w=hs['hour'][1].width, h=hs['hour'][1].height, x=C, y=C),
        dict(count=1, type=0x84, hasAlpha=True, ignoreBlack=0,
             zero=_hand_zero(hs['minute']),
             w=hs['minute'][1].width, h=hs['minute'][1].height, x=C, y=C),
        dict(count=1, type=0x85, hasAlpha=True, ignoreBlack=0,
             zero=_hand_zero(hs['second']),
             w=hs['second'][1].width, h=hs['second'][1].height, x=C, y=C),
    ]

    blobs = [preview, bg] + digits + weeks + [h[1] for h in hands]
    files = (['e0_0.png', 'e1_0.png']
             + ['e2_%d.png' % i for i in range(10)]
             + ['e3_%d.png' % i for i in range(7)]
             + ['e4_0.png', 'e5_0.png', 'e6_0.png'])
    assert len(files) == len(blobs)

    images_meta = []
    for name, blob in zip(files, blobs):
        ei = int(name.split('_')[0][1:])
        if ei in (0, 1):
            out_img = quantize565(blob.convert('RGB')).convert('RGB')
        elif ei in (4, 5, 6):
            out_img = normalize_pointer(quantize565(blob))
        else:
            out_img = quantize565(blob)
        path = os.path.join(OUT, 'images', name)
        out_img.save(path)
        images_meta.append(dict(
            element=ei, indexInElement=int(name.split('_')[1].split('.')[0]),
            file='images/' + name, raw='raw/' + name.replace('.png', '.bin'),
            width=out_img.width, height=out_img.height,
            alpha=elems[ei]['hasAlpha'], pngSha1=sha1_file(path)))

    # 容器条目 k 的 w/h/x/y 描述元素 k+1 (沿用官方样例的错位约定)
    entries = []
    for i, el in enumerate(elems):
        nxt = elems[i + 1] if i + 1 < len(elems) else None
        entries.append(dict(
            index=i, count=el['count'], type=el['type'], hasAlpha=el['hasAlpha'],
            gravity=9, ignoreBlack=el['ignoreBlack'], zero=el['zero'],
            w=nxt['w'] if nxt else None, h=nxt['h'] if nxt else None,
            x=nxt['x'] if nxt else None, y=nxt['y'] if nxt else None))

    cfg = dict(format='AM05_S09 watch face', version=1,
               source='1:1 replica of oem_make/1/1.png',
               header2=0x0200 | len(elems),
               previewW=PREVIEW, previewH=PREVIEW,
               reserved8=0, reserved14=0, reserved16=0,
               elements=entries, images=images_meta)
    with open(os.path.join(OUT, 'config.json'), 'w', encoding='utf-8') as f:
        json.dump(cfg, f, ensure_ascii=False, indent=2)

    scene.convert('RGB').save(os.path.join(OUT, 'preview_sim.png'))
    bg.convert('RGB').save(os.path.join(OUT, 'preview_background.png'))
    print('资源生成完成: %d 个元素 / %d 张图 -> %s' % (len(elems), len(files), OUT))


def _hand_zero(h):
    """固件 zero 字段: 高字节 = 支点距左边, 低字节 = 支点距图片底部。"""
    name, spr, px, py, _ = h
    return (int(round(px)) << 8) | int(round(spr.height - py))


if __name__ == '__main__':
    main()
