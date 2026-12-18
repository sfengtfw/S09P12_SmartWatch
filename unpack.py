# -*- coding: utf-8 -*-
"""AM05_S09 表盘 bin 解包工具
用法: python unpack.py <表盘.bin> [输出目录]

输出目录结构:
  config.json   完整配置（头部 + 元素表 + 图片清单）
  images/       每张图片的 PNG（可直接编辑）
  raw/          原始图片数据块（未改动时打包工具用它保证字节级一致）
  README.txt    格式说明
"""
import json
import hashlib
import os
import sys

from watchface_codec import (parse_container, image_spans, blob_to_image,
                             is_pointer_type, pointer_blob_to_image)

README = """AM05_S09 表盘解包结果
====================

目录内容:
  config.json  表盘的全部元数据（头部字段、元素表、图片清单）
  images/      解码后的 PNG 图片，可直接用画图软件编辑
  raw/         每张图片的原始数据块

编辑指引:
  * 改图片: 直接替换 images/ 下同名 PNG（尺寸最好保持一致，
    alpha 元素的 PNG 保留透明通道）
  * 改布局: 编辑 config.json 中元素的 x/y/w/h（注意: 元素条目里的
    w/h/x/y 字段描述的是"下一个元素"图片的几何位置, 这是原始格式的
    排布方式, 打包时按原样写回）
  * 打包: python pack.py <本目录> 输出.bin
    未修改的图片自动使用 raw/ 原始数据, 修改过的自动重新编码

图片格式 (已破解):
  * 每图 = 行表 + 逐行 RLE 数据; 颜色为字节交换的 RGB565 (大端)
  * 元素 type >= 0x80 的图片带 alpha 通道 (A8 + RGB565)
  * 指针元素 (type 0x83/0x84/0x85) 是未压缩 A8+RGB565 (无行表),
    透明像素 A=0/颜色 0xFFFF; x/y 是支点屏幕坐标, zero 高/低字节 =
    支点左偏移/支点距图片底部偏移
"""


def sha1_file(path):
    h = hashlib.sha1()
    with open(path, 'rb') as f:
        h.update(f.read())
    return h.hexdigest()


def main():
    if len(sys.argv) < 2:
        print(__doc__)
        sys.exit(1)
    src = sys.argv[1]
    out_dir = sys.argv[2] if len(sys.argv) > 2 else \
        os.path.splitext(os.path.basename(src))[0] + '_unpacked'
    data = open(src, 'rb').read()
    c = parse_container(data)

    os.makedirs(os.path.join(out_dir, 'images'), exist_ok=True)
    os.makedirs(os.path.join(out_dir, 'raw'), exist_ok=True)

    images_meta = []
    for ei, j, gi, off, sz in image_spans(c):
        el = c['elements'][ei]
        alpha = el['type'] >= 0x80
        blob = data[off:off + sz]
        if is_pointer_type(el['type']):
            # 指针图未压缩, 尺寸取自"前一元素条目"的几何 (条目 k 描述元素 k+1)
            if ei == 0:
                w, h = c['previewW'], c['previewH']
            else:
                w, h = c['elements'][ei - 1]['w'], c['elements'][ei - 1]['h']
            img, w, h = pointer_blob_to_image(blob, w, h)
        else:
            img, w, h = blob_to_image(blob, alpha)
        base = 'e%d_%d' % (ei, j)
        png_rel = 'images/%s.png' % base
        raw_rel = 'raw/%s.bin' % base
        png_path = os.path.join(out_dir, png_rel)
        raw_path = os.path.join(out_dir, raw_rel)
        img.save(png_path)
        with open(raw_path, 'wb') as f:
            f.write(blob)
        images_meta.append(dict(
            element=ei, indexInElement=j, file=png_rel, raw=raw_rel,
            width=w, height=h, alpha=alpha, pngSha1=sha1_file(png_path)))
        print('  %s (%dx%d%s)' % (png_rel, w, h, ' alpha' if alpha else ''))

    config = dict(
        format='AM05_S09 watch face',
        version=1,
        source=os.path.basename(src),
        header2=c['header2'],
        previewW=c['previewW'], previewH=c['previewH'],
        reserved8=c['reserved8'], reserved14=c['reserved14'],
        reserved16=c['reserved16'],
        elements=[
            dict(index=i, count=el['count'], type=el['type'],
                 hasAlpha=el['type'] >= 0x80, gravity=el['gravity'],
                 ignoreBlack=el['ignoreBlack'], zero=el['zero'],
                 w=el['w'], h=el['h'], x=el['x'], y=el['y'])
            for i, el in enumerate(c['elements'])
        ],
        images=images_meta,
    )
    with open(os.path.join(out_dir, 'config.json'), 'w', encoding='utf-8') as f:
        json.dump(config, f, ensure_ascii=False, indent=2)
    with open(os.path.join(out_dir, 'README.txt'), 'w', encoding='utf-8') as f:
        f.write(README)
    print('解包完成: %d 张图片, %d 个元素 -> %s' %
          (len(images_meta), len(c['elements']), out_dir))


if __name__ == '__main__':
    main()
