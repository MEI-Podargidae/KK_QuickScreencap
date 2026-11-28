# -*- coding: utf-8 -*-
"""Compile KK_QuickScreencap.dll with standard .NET Framework csc.exe (C# 5 / Mono 2.0).

Usage:
  set KK_GAME_DIR=C:\\Path\\To\\Koikatu
  python 编译.py
or:
  python 编译.py --kk-dir "C:\\Path\\To\\Koikatu"
Output:
  发布\\KK_QuickScreencap.dll
"""
import argparse
import json
import os
import pathlib
import re
import subprocess
import sys

PROJ = pathlib.Path(__file__).resolve().parent
SRC_DIR = PROJ / 'src'
OUT_DIR = PROJ / '发布'
OUT_DLL = OUT_DIR / 'KK_QuickScreencap.dll'

CSC_CANDIDATES = [
    r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe',
    r'C:\Windows\Microsoft.NET\Framework\v4.0.30319\csc.exe',
]


def resolve_kk_dir(cli_dir):
    if cli_dir:
        return pathlib.Path(cli_dir)
    env_dir = os.environ.get('KK_GAME_DIR', '').strip().strip('"')
    if env_dir:
        return pathlib.Path(env_dir)
    local_cfg = PROJ / '.local_paths.json'
    if local_cfg.is_file():
        try:
            data = json.loads(local_cfg.read_text(encoding='utf-8-sig'))
            val = (data.get('kk_dir') or '').strip()
            if val:
                return pathlib.Path(val)
        except Exception:
            pass
    return None


def find_managed_dir(kk_dir):
    for sub in ('CharaStudio_Data', 'Koikatu_Data', 'KoikatsuSunshine_Data'):
        cand = kk_dir / sub / 'Managed'
        if cand.is_dir():
            return cand
    return None


def main():
    parser = argparse.ArgumentParser(description='Build KK_QuickScreencap.dll')
    parser.add_argument('pos_dir', nargs='?', help='Koikatu / KKS / CharaStudio root folder')
    parser.add_argument('--kk-dir', dest='kk_dir', default='', help='Koikatu / KKS / CharaStudio root folder')
    ns = parser.parse_args()

    srcs = sorted(SRC_DIR.glob('*.cs'))
    if not srcs:
        sys.exit('Missing src/*.cs files under: %s' % SRC_DIR)

    kk_dir = resolve_kk_dir(ns.kk_dir or ns.pos_dir)
    if kk_dir is None or not kk_dir.is_dir():
        sys.exit(
            'Game directory not specified or not found.\n'
            'Set environment variable KK_GAME_DIR or pass --kk-dir "<Path\\To\\Koikatu>"\n'
            '未指定或找不到游戏根目录：请设置环境变量 KK_GAME_DIR 或传入 --kk-dir "游戏根目录"'
        )

    managed = find_managed_dir(kk_dir)
    bepinex = kk_dir / 'BepInEx' / 'core' / 'BepInEx.dll'
    if managed is None:
        sys.exit('Managed directory not found under: %s' % kk_dir)
    if not bepinex.exists():
        sys.exit('Missing BepInEx.dll: %s' % bepinex)

    refs = [
        managed / 'mscorlib.dll',
        managed / 'System.dll',
        managed / 'System.Core.dll',
        managed / 'UnityEngine.dll',
        bepinex,
    ]

    csc = next((c for c in CSC_CANDIDATES if pathlib.Path(c).exists()), None)
    if not csc:
        sys.exit('csc.exe (.NET Framework v4.0.30319) not found.')

    # Ensure UTF-8 BOM on sources so csc reads CJK strings reliably
    for s in srcs:
        b = s.read_bytes()
        if not b.startswith(b'\xef\xbb\xbf'):
            s.write_bytes(b'\xef\xbb\xbf' + b)
            print('Added UTF-8 BOM: %s' % s.name)

    OUT_DIR.mkdir(parents=True, exist_ok=True)
    if OUT_DLL.exists():
        OUT_DLL.unlink()

    args = [
        csc,
        '/nologo',
        '/target:library',
        '/langversion:5',
        '/codepage:65001',
        '/nostdlib+',
        '/noconfig',
        '/optimize+',
        '/out:' + str(OUT_DLL),
    ]
    for r in refs:
        args.append('/reference:' + str(r))
    for s in srcs:
        args.append(str(s))

    print('Compiling...')
    p = subprocess.run(args, capture_output=True, text=True, encoding='utf-8', errors='replace')
    out = (p.stdout or '') + (p.stderr or '')
    print(out.strip() or '(no compiler warnings/errors)')

    if p.returncode != 0 or not OUT_DLL.exists():
        sys.exit('Build failed with exit code %s' % p.returncode)

    errs = re.findall(r': error CS\d+', out)
    warns = re.findall(r': warning CS\d+', out)
    print('\nBuild succeeded: %s' % OUT_DLL)
    print('  Size: %d bytes | Errors: %d | Warnings: %d' % (OUT_DLL.stat().st_size, len(errs), len(warns)))
    return 0


if __name__ == '__main__':
    sys.exit(main())
