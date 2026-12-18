# -*- coding: utf-8 -*-
"""AM05_S09 表盘打包工具
用法: python pack.py <解包目录> <输出.bin> [--reencode]

未修改的图片(PNG sha1 与 config.json 记录一致)自动使用 raw/ 原始数据,
保证字节级还原; 修改过的图片从 PNG 重新编码。
--reencode 强制全部从 PNG 重新编码(用于测试编解码器)。
"""
import hashlib
import json
import os
import sys

from watchface_codec import build_container, image_to_blob, parse_container, \
    is_pointer_type, pointer_image_to_blob


def sha1_file(path):
    h = hashlib.sha1()
    with open(path, 'rb') as f:
        h.update(f.read())
    return h.hexdigest()


def main():
    args = [a for a in sys.argv[1:] if not a.startswith('--')]
    reencode = '--reencode' in sys.argv
    if len(args) < 2:
        print(__doc__)
        sys.exit(1)
    src_dir, out_path = args[0], args[1]
    with open(os.path.join(src_dir, 'config.json'), encoding='utf-8') as f:
        cfg = json.load(f)

    elements = []
    for el in cfg['elements']:
        elements.append(dict(count=el['count'], type=el['type'],
                             gravity=el['gravity'], ignoreBlack=el['ignoreBlack'],
                             zero=el['zero'], w=el['w'], h=el['h'],
                             x=el['x'], y=el['y']))

    blobs = []
    reused = reencoded = 0
    for im in cfg['images']:
        png_path = os.path.join(src_dir, im['file'])
        raw_path = os.path.join(src_dir, im['raw'])
        cur_sha = sha1_file(png_path)
        if not reencode and os.path.exists(raw_path) and cur_sha == im['pngSha1']:
            with open(raw_path, 'rb') as f:
                blobs.append(f.read())
            reused += 1
        else:
            from PIL import Image
            img = Image.open(png_path)
            el_type = cfg['elements'][im['element']]['type']
            if is_pointer_type(el_type):
                blobs.append(pointer_image_to_blob(img))
            else:
                alpha = im['alpha']
                if img.size != (im['width'], im['height']):
                    print('  注意: %s 尺寸 %s 与原记录 %s 不同, 按新尺寸编码' %
                          (im['file'], img.size, (im['width'], im['height'])))
                blobs.append(image_to_blob(img, alpha))
            reencoded += 1

    meta = dict(elements=elements,
                header2=cfg.get('header2'),
                previewW=cfg['previewW'], previewH=cfg['previewH'],
                reserved8=cfg.get('reserved8', 0),
                reserved14=cfg.get('reserved14', 0),
                reserved16=cfg.get('reserved16', 0))
    blob = build_container(meta, blobs)
    with open(out_path, 'wb') as f:
        f.write(blob)
    print('打包完成: %s (%d 字节, 原始数据 %d 张 / 重新编码 %d 张)' %
          (out_path, len(blob), reused, reencoded))


if __name__ == '__main__':
    main()
