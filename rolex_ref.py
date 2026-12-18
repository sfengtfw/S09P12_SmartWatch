# -*- coding: utf-8 -*-
"""1:1 复刻 oem_make/1/1.png 的底层工具。

参考图 2048x2048, 表盘圆心 (1024,1024); 整幅图等比缩到 466x466 后与屏幕一一对应
(参考图 r=1024 -> 屏幕 r=233)。

核心思路: 表盘纹理沿半径方向是细密花纹、沿角度方向是大尺度连续结构(太阳纹/扇区),
所以把图搬到极坐标 (r, θ) 后, "把指针抠掉" 就变成"沿 θ 方向补洞"——只需在每个半径上
找到指针占的那一小段角度, 用两端的角度邻域线性插值补回, 纹理与光照都自然接续。
"""
import math

import numpy as np
from PIL import Image, ImageFilter

from watchface_codec import rgb565_to_rgb888, rgb888_to_rgb565

SRC = 'oem_make/1/1.png'
OUT = 'oem_make/1'

REF = 2048
CX = CY = 1024.0
S = 466
SC = S / REF          # 参考图 -> 屏幕
C = S // 2            # 233

NR = 1200             # 极坐标半径采样数
NT = 2880             # 极坐标角度采样数 (0.125 度/格)

# 参考图里三根指针的角度 (亮度加权质心实测)
ANG_HOUR = 306.5
ANG_MIN = 56.0
ANG_SEC = 209.3

CAP_R = 34.0          # 中心轴帽半径 (参考图像素)


# ================= 通用 =================

def quantize565(img):
    """颜色过一遍 RGB565, 保证 PNG 像素 == 手表显示像素。"""
    has_a = img.mode == 'RGBA'
    a = np.asarray(img.convert('RGBA')).astype(np.int32)
    r, g, b = a[:, :, 0], a[:, :, 1], a[:, :, 2]
    c = ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3)
    rr = (((c >> 11) & 0x1f) * 255 // 31).astype(np.uint8)
    gg = (((c >> 5) & 0x3f) * 255 // 63).astype(np.uint8)
    bb = ((c & 0x1f) * 255 // 31).astype(np.uint8)
    out = np.dstack([rr, gg, bb, a[:, :, 3].astype(np.uint8)])
    res = Image.fromarray(out.astype(np.uint8), 'RGBA')
    return res if has_a else res.convert('RGB')


def normalize_pointer(img):
    """透明像素写成 A=0 / 白色 (编码约定)。"""
    a = np.asarray(img.convert('RGBA')).copy()
    a[a[:, :, 3] == 0] = (255, 255, 255, 0)
    return Image.fromarray(a, 'RGBA')


def sha1_file(path):
    import hashlib
    h = hashlib.sha1()
    with open(path, 'rb') as f:
        h.update(f.read())
    return h.hexdigest()


# ================= 极坐标 =================

class Polar:
    """参考图的极坐标表示 (r, θ)。

    正向 (图 -> 极坐标) 与反向 (极坐标 -> 图) 都用 map_coordinates 做双线性插值,
    这样同一像素被多个极坐标采样点覆盖时权重能正确累加 (用 += 索引赋值会丢权重)。
    """

    def __init__(self, img):
        from scipy import ndimage
        self.img = img
        W, H = img.size
        a = np.asarray(img.convert('RGB')).astype(np.float32)
        self.rs = np.linspace(0, CX * 1.02, NR)
        th = np.linspace(0, 2 * np.pi, NT, endpoint=False)
        self.th = th
        # 极坐标网格在原图上的采样坐标
        X = CX + self.rs[:, None] * np.cos(th)[None, :]
        Y = CY + self.rs[:, None] * np.sin(th)[None, :]
        coords = np.stack([Y, X])          # map_coordinates 顺序是 (row, col)
        self.V = np.stack([ndimage.map_coordinates(a[..., c], coords, order=1,
                                                   mode='nearest')
                           for c in range(3)], axis=2)
        self.L = self.V.mean(axis=2)
        # 反向: 每个原图像素对应的极坐标索引
        yy, xx = np.mgrid[0:H, 0:W]
        dx = xx - CX
        dy = yy - CY
        ri = np.clip(np.hypot(dx, dy) / (CX * 1.02) * (NR - 1), 0, NR - 1)
        ti = np.arctan2(dy, dx) % (2 * np.pi) / (2 * np.pi) * NT
        self.ri = ri
        # 角度列号 (环回); 采样时在角度方向补半圈 padding 再取
        self.ci = np.mod(ti, NT)
        self.ti = (ti + NT / 2) % NT - NT / 2
        self.back = np.stack([self.ri, self.ti])
        # 最近邻像素坐标, 用于把直角掩膜投影到极坐标网格
        self.xi = np.clip(np.round(X).astype(int), 0, W - 1)
        self.yi = np.clip(np.round(Y).astype(int), 0, H - 1)

    def to_polar_mask(self, cart_mask):
        """直角布尔掩膜 -> 极坐标布尔掩膜 (最近邻投影)。"""
        return np.asarray(cart_mask, bool)[self.yi, self.xi]

    def _pad(self, polar):
        """把极坐标数组在角度方向左右各补半圈, 便于环回采样。"""
        h = NT // 2
        return np.concatenate([polar[:, -h:], polar, polar[:, :h]], axis=1)

    def to_cart(self, polar):
        """(NR, NT) 或 (NR, NT, C) -> 直角坐标 (H, W, ...)。"""
        from scipy import ndimage
        single = polar.ndim == 2
        P = polar[:, :, None] if single else polar
        Vp = self._pad(P)
        h = NT // 2
        coords = np.stack([self.ri, self.ci + h])
        out = np.stack([ndimage.map_coordinates(Vp[..., c], coords, order=1,
                                                mode='nearest')
                        for c in range(P.shape[2])], axis=2)
        return out[:, :, 0] if single else out

    def to_cart_mask(self, polar_mask):
        """极坐标布尔掩膜 -> 直角布尔掩膜 (最近邻)。"""
        from scipy import ndimage
        Vp = self._pad(polar_mask.astype(np.float32))
        h = NT // 2
        coords = np.stack([self.ri, self.ci + h])
        return ndimage.map_coordinates(Vp, coords, order=0, mode='nearest') > 0.5

    def ang_index(self, deg):
        """把"12 点方向顺时针"的角度换算成极坐标采样索引。

        极坐标 th=0 指向 3 点 (X=+cos, Y=+sin 且 y 向下), 所以 th = deg - 90。
        """
        return int(round(((deg - 90) % 360) / 360.0 * NT)) % NT


def find_bright_run(prof, ci, half, thr_hi, thr_lo=None, smax=14):
    """在角度剖面 prof 上, 以 ci 为中心找指针占据的区间。

    起点取中心附近最亮的那一点 (针的夜光条/高光不一定落在中轴上), 再向两侧
    扩展"亮于 thr_hi"的部分, 最后各自向外最多 smax 格地吃掉"暗于 thr_lo"的
    投影带。返回 (start, end) 半开区间, 未找到返回 None。
    """
    n = len(prof)
    idx = [(ci + k) % n for k in range(-half, half + 1)]
    seg = prof[idx]
    if not (seg > thr_hi).any():
        return None
    w = min(half, max(2, int(NT * 4.0 / 360)))
    c = int(np.argmax(seg[half - w:half + w + 1])) + half - w
    lo = hi = c
    while lo > 0 and seg[lo - 1] > thr_hi:
        lo -= 1
    while hi < len(seg) - 1 and seg[hi + 1] > thr_hi:
        hi += 1
    if thr_lo is not None:
        k = 0
        while lo > 0 and k < smax and seg[lo - 1] < thr_lo:
            lo -= 1
            k += 1
        k = 0
        while hi < len(seg) - 1 and k < smax and seg[hi + 1] < thr_lo:
            hi += 1
            k += 1
    return idx[lo], idx[hi] + 1


def detect_hand_mask(pl, ang_deg, rmin, rmax, thr=14, shadow=6, half_deg=15.0):
    """极坐标里逐半径找出指针占据的角度区间, 合成极坐标掩膜。

    thr    指针比盘面亮的增量阈值
    shadow 指针投影比盘面暗的增量阈值 (投影也属于"指针", 要一起抠掉,
           否则背景里会留下一圈固定方向的暗痕, 指针一转就不对)

    基准亮度取"针两侧紧邻的盘面"(局部中位数): 靠近表心时几根针叠在一起,
    用整圈中位数会被金针污染, 阈值就失效了。
    """
    mask = np.zeros((NR, NT), bool)
    ci = pl.ang_index(ang_deg)
    half = max(4, int(NT * half_deg / 360))
    r0 = int(rmin / (CX * 1.02) * NR)
    r1 = int(rmax / (CX * 1.02) * NR)
    widx = np.array([(ci + k) % NT for k in range(-half, half + 1)])
    for i in range(r0, min(r1, NR)):
        prof = pl.L[i]
        win = np.concatenate([prof[:ci - half], prof[ci + half + 1:]])
        base = np.median(win) if win.size else prof.mean()
        seg = find_bright_run(prof, ci, half, base + thr)
        if seg is None:
            continue
        s, e = seg
        # 用针两侧的样本重新估基准亮度, 再跑一次
        local = np.ones(len(widx), bool)
        s0 = (s - ci) % NT
        e0 = (e - ci) % NT
        for k in range(len(widx)):
            off = (widx[k] - ci) % NT
            if off < s0 or off >= e0:
                local[k] = False
        outside = prof[widx[local]]
        if len(outside) >= 5:
            base2 = np.median(outside)
            seg2 = find_bright_run(prof, ci, half, base2 + thr,
                                   base2 - shadow)
            if seg2 is not None:
                seg = seg2
        s, e = seg
        if e <= s:                      # 跨 0 度
            mask[i, s:] = True
            mask[i, :e] = True
        else:
            mask[i, s:e] = True
    return mask


def refine_axis(polar_mask, pl, r_lo, r_hi):
    """用掩膜在 [r_lo, r_hi] 半径带内的角度中点, 中位数求出指针真实轴线。

    返回"12 点方向顺时针"的角度。索引 -> 角度: th = idx*360/NT, ang = th + 90。
    """
    ci_ref = None
    mids = []
    for i in range(int(r_lo / (CX * 1.02) * NR), int(r_hi / (CX * 1.02) * NR)):
        idx = np.where(polar_mask[i])[0]
        if len(idx) < 3:
            continue
        # 取包含最大簇的一段
        gaps = np.where(np.diff(idx) > 1)[0]
        if len(gaps):
            starts = np.concatenate(([0], gaps + 1))
            ends = np.concatenate((gaps, [len(idx) - 1]))
            k = int(np.argmax(idx[ends] - idx[starts]))
            s, e = idx[starts[k]], idx[ends[k]]
        else:
            s, e = idx[0], idx[-1]
        if e - s < 2:
            continue
        mid = (s + e) / 2.0
        mids.append(((mid * 360.0 / NT + 90.0) % 360.0, len(idx)))
    if not mids:
        return None
    angs = np.array([m[0] for m in mids])
    wts = np.array([m[1] for m in mids], dtype=float)
    a = np.radians(angs)
    return (np.degrees(np.arctan2((np.sin(a) * wts).sum(), (np.cos(a) * wts).sum()))
            % 360.0)



def inpaint_polar(pl, mask, sector_w=0.0):
    """在 (r, θ) 空间补洞, 返回补好的**极坐标**数组 (NR, NT, 3)。

    sector_w > 0 时: 先用相邻角度的盘面纹理"搬"过来 (表盘宏观结构按 30 度近似
    重复), 再用两端角度的线性插值做边缘过渡。搬来的纹理容易把别处的亮点/暖色
    一起带进来, 所以权重默认取 0 (纯插值), 实测纯插值最干净。
    """
    V = pl.V.copy()
    full_rows = []
    for i in range(NR):
        m = mask[i]
        if not m.any():
            continue
        if m.all():
            full_rows.append(i)
            continue
        unk = np.where(np.diff(np.concatenate(([0], m.view(np.int8), [0]))) != 0)[0]
        for k in range(0, len(unk), 2):
            s, e = unk[k], unk[k + 1]
            if e - s >= NT - 2:
                continue
            n = e - s
            a = V[i, (s - 1) % NT]
            b = V[i, e % NT]
            t = (np.arange(s, e) - s + 1) / float(n + 1)
            interp = a[None, :] * (1 - t)[:, None] + b[None, :] * t[:, None]
            if not sector_w:
                V[i, s:e] = interp
                continue
            res = _pick_sector(V, m, s, e, i)
            if res is None:
                V[i, s:e] = interp
                continue
            src, off = res
            c = V[i, src] + off[None, :]
            # 沿角度方向轻微平滑, 避免搬过来的孤立高光点变成脏点
            c = _smooth_ring(c, 3)
            # 边缘三角权重: 中间用纹理, 边缘用线性插值, 避免接缝
            w = np.sin(np.pi * (np.arange(n) + 0.5) / n)[:, None] ** 0.6
            # 洞很窄时(针尖/秒针)搬来的纹理容易带进脏色, 改用纯插值
            w = w * min(1.0, n / 40.0) * sector_w
            V[i, s:e] = w * c + (1 - w) * interp
    # 整圈被遮的行 (中心轴帽): 用最近那一圈"已经补好的"干净盘面做底, 再沿角度
    # 方向抹平, 得到一块带正确光照渐变(玻璃反光)的平滑暗盘
    if full_rows:
        j = None
        for step in range(1, NR):
            for cand in (full_rows[0] + step, full_rows[0] - step):
                if 0 <= cand < NR and not mask[cand].all():
                    j = cand
                    break
            if j is not None:
                break
        if j is not None:
            ring = _smooth_ring(V[j], 61)
            for i in full_rows:
                V[i] = ring
    return V


def _smooth_ring(arr, k):
    """沿角度方向做环形盒式平滑 (arr 的第 0 维是角度)。"""
    if k <= 1:
        return arr
    h = k // 2
    pad = np.concatenate([arr[-h:], arr, arr[:h]], axis=0)
    cs = np.cumsum(pad, axis=0)
    cs = np.concatenate([np.zeros((1,) + arr.shape[1:]), cs], axis=0)
    return (cs[k:] - cs[:-k]) / float(k)


def _pick_sector(V, m, s, e, row):
    """在角度轴上找一个未被遮、且能覆盖 [s,e) 的平移量, 并算出亮度偏移。

    表盘纹理按 30 度近似重复, 所以只在 30 度的整数倍里找; 选哪个倍数看
    "洞边上下文"和"源上下文"的亮度差, 差最小的那个最自然。
    返回 (源列索引数组, 亮度偏移) 或 None。
    """
    K = 8
    idxL = (np.arange(s - K, s)) % NT
    idxR = (np.arange(e, e + K)) % NT
    hole_ctx = (V[row, idxL].sum(axis=0) + V[row, idxR].sum(axis=0)) / (2.0 * K)
    best = None
    for deg in (30, -30, 60, -60, 90, -90, 120, -120, 150, -150, 180):
        d = int(round(deg / 360.0 * NT))
        idx = (np.arange(s, e) + d) % NT
        if m[idx].any():
            continue
        sl = (idxL + d) % NT
        sr = (idxR + d) % NT
        if m[sl].any() or m[sr].any():
            continue
        src_ctx = (V[row, sl].sum(axis=0) + V[row, sr].sum(axis=0)) / (2.0 * K)
        err = float(np.abs(src_ctx - hole_ctx).sum())
        if best is None or err < best[0]:
            best = (err, idx, hole_ctx - src_ctx)
    if best is None:
        return None
    return best[1], best[2]


# ================= 直角图工具 =================

def fill_nearest(img, mask):
    """用最近的已知像素填充掩膜区域 (适合纯色/渐变背景, 如凹槽内部)。"""
    from scipy import ndimage
    a = np.asarray(img.convert('RGB')).astype(np.float32)
    if not mask.any():
        return img
    idx = ndimage.distance_transform_edt(mask, return_distances=False,
                                         return_indices=True)
    filled = a[idx[0], idx[1]]
    # 填充区轻微平滑, 避免出现拉伸条纹
    blur = np.asarray(Image.fromarray(filled.astype(np.uint8))
                      .filter(ImageFilter.GaussianBlur(1.6))).astype(np.float32)
    m = mask[:, :, None]
    out = np.where(m, blur, a)
    return Image.fromarray(np.clip(out, 0, 255).astype(np.uint8), 'RGB')


def feather(mask, radius=2):
    """布尔掩膜 -> 0..1 羽化蒙版。"""
    m = Image.fromarray((mask * 255).astype(np.uint8), 'L')
    return np.asarray(m.filter(ImageFilter.GaussianBlur(radius))).astype(np.float32) / 255.0


# ================= 指针抠取 =================

def extract_hand(img, alpha, ang_deg, pivot=(CX, CY), scale=SC):
    """把指针旋转到正上方, 裁出外接矩形并降采样到屏幕比例。

    返回 (RGBA 精灵, pivot_x, pivot_y) —— pivot 是支点在精灵图内的像素坐标。
    """
    rot_img = img.rotate(ang_deg, resample=Image.BICUBIC, center=pivot)
    rot_a = Image.fromarray((np.clip(alpha, 0, 1) * 255).astype(np.uint8), 'L') \
        .rotate(ang_deg, resample=Image.BICUBIC, center=pivot)
    bbox = rot_a.getbbox()
    if bbox is None:
        raise ValueError('空指针掩膜')
    pad = 3
    x0 = max(0, bbox[0] - pad)
    y0 = max(0, bbox[1] - pad)
    x1 = min(rot_img.width, bbox[2] + pad)
    y1 = min(rot_img.height, bbox[3] + pad)
    spr = rot_img.crop((x0, y0, x1, y1)).convert('RGBA')
    spr.putalpha(rot_a.crop((x0, y0, x1, y1)))
    px = (pivot[0] - x0) * scale
    py = (pivot[1] - y0) * scale
    w = max(1, int(round(spr.width * scale)))
    h = max(1, int(round(spr.height * scale)))
    spr = spr.resize((w, h), Image.LANCZOS)
    return spr, px, py
