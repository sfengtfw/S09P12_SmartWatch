# -*- coding: utf-8 -*-
"""一键验证: 解包 -> 打包 -> 与原文件比对
用法: python verify.py <表盘1.bin> <表盘2.bin> ...

对每个 bin 做四重验证:
  0) 行表合规校验 (偏移字段 / 64K 回绕计数) —— 写错会让手表花屏甚至无限重启

  1) 解包 -> 打包(raw模式)  == 原文件 (字节级)
  2) 解包 -> 打包(全部重编码) -> 再解包, 所有图片像素一致
  3) 修改一张图 + 一个坐标 -> 打包 -> 再解包, 修改正确生效
"""
import filecmp
import json
import os
import shutil
import subprocess
import sys
import tempfile

from PIL import Image

from watchface_codec import check_row_tables


def run(*args):
    r = subprocess.run([sys.executable] + list(args),
                       capture_output=True, text=True)
    if r.returncode != 0:
        print(r.stdout)
        print(r.stderr)
        raise SystemExit('命令失败: %s' % ' '.join(args))


def compare_dirs(a, b):
    """逐图比较像素, 返回差异文件列表"""
    ca = json.load(open(os.path.join(a, 'config.json'), encoding='utf-8'))
    cb = json.load(open(os.path.join(b, 'config.json'), encoding='utf-8'))
    if len(ca['images']) != len(cb['images']):
        return ['图片数量不一致']
    bad = []
    for ia, ib in zip(ca['images'], cb['images']):
        p1 = Image.open(os.path.join(a, ia['file'])).convert('RGBA')
        p2 = Image.open(os.path.join(b, ib['file'])).convert('RGBA')
        if p1.size != p2.size or list(p1.getdata()) != list(p2.getdata()):
            bad.append(ia['file'])
    return bad


def main():
    bins = sys.argv[1:]
    if not bins:
        print(__doc__)
        sys.exit(1)
    tmp = tempfile.mkdtemp(prefix='wf_verify_')
    try:
        for src in bins:
            name = os.path.splitext(os.path.basename(src))[0]
            d = os.path.join(tmp, name)
            print('==== %s' % src)
            # 0) 行表合规校验 (官方约定)
            probs = check_row_tables(open(src, 'rb').read())
            print('  [0] 行表偏移/回绕计数符合官方约定: %s' %
                  ('PASS' if not probs else 'FAIL'))
            for pr in probs[:8]:
                print('       - %s' % pr)
            # 1) raw 模式字节级一致
            run('unpack.py', src, d)
            run('pack.py', d, d + '_raw.bin')
            ok1 = filecmp.cmp(src, d + '_raw.bin', shallow=False)
            print('  [1] raw 模式字节级一致: %s' % ('PASS' if ok1 else 'FAIL'))
            # 2) 重编码模式像素一致
            run('pack.py', d, d + '_re.bin', '--reencode')
            run('unpack.py', d + '_re.bin', d + '_chk')
            bad = compare_dirs(d, d + '_chk')
            print('  [2] 重编码后 %d 张图片像素一致: %s' %
                  (len(json.load(open(d + '/config.json', encoding='utf-8'))['images']),
                   'PASS' if not bad else 'FAIL %s' % bad))
            # 3) 编辑流程
            img = Image.open(os.path.join(d, 'images', 'e0_0.png'))
            img.transpose(Image.FLIP_LEFT_RIGHT).save(os.path.join(d, 'images', 'e0_0.png'))
            cfgp = os.path.join(d, 'config.json')
            cfg = json.load(open(cfgp, encoding='utf-8'))
            old_x = cfg['elements'][1]['x']
            cfg['elements'][1]['x'] = 123
            json.dump(cfg, open(cfgp, 'w', encoding='utf-8'), ensure_ascii=False, indent=2)
            run('pack.py', d, d + '_edit.bin')
            run('unpack.py', d + '_edit.bin', d + '_echk')
            e = Image.open(os.path.join(d, 'images', 'e0_0.png')).convert('RGB')
            e2 = Image.open(os.path.join(d + '_echk', 'images', 'e0_0.png')).convert('RGB')
            cfg2 = json.load(open(os.path.join(d + '_echk', 'config.json'), encoding='utf-8'))
            ok3 = (list(e.getdata()) == list(e2.getdata())
                   and cfg2['elements'][1]['x'] == 123)
            print('  [3] 编辑图片+坐标后写回正确: %s' % ('PASS' if ok3 else 'FAIL'))
            # 还原示例目录现场由 unpack.py 重新生成, 此处不动原目录
    finally:
        shutil.rmtree(tmp, ignore_errors=True)
    print('全部验证完成')


if __name__ == '__main__':
    main()
