#!/usr/bin/env python3
"""Generate Windows .ico files from Cellar's Mac/brand PNG assets (stdlib only).
Run from anywhere: python3 windows/make_icons.py
"""
import os
import struct
import zlib

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)


def _paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def read_rgba_png(path):
    data = open(path, "rb").read()
    assert data[:8] == b"\x89PNG\r\n\x1a\n"
    pos = 8
    idat = []
    w = h = 0
    while pos < len(data):
        length = struct.unpack(">I", data[pos:pos + 4])[0]
        ctype = data[pos + 4:pos + 8]
        chunk = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if ctype == b"IHDR":
            w, h, bd, ct = struct.unpack(">IIBB", chunk[:10])
            assert bd == 8 and ct == 6, f"Expected 8-bit RGBA PNG, got {bd}/{ct} in {path}"
        elif ctype == b"IDAT":
            idat.append(chunk)
        elif ctype == b"IEND":
            break
    raw = zlib.decompress(b"".join(idat))
    stride = w * 4
    rows = []
    i = 0
    prev = bytearray(stride)
    for _ in range(h):
        ftype = raw[i]
        i += 1
        row = bytearray(raw[i:i + stride])
        i += stride
        if ftype == 1:
            for x in range(4, stride):
                row[x] = (row[x] + row[x - 4]) & 0xFF
        elif ftype == 2:
            for x in range(stride):
                row[x] = (row[x] + prev[x]) & 0xFF
        elif ftype == 3:
            for x in range(stride):
                a = row[x - 4] if x >= 4 else 0
                row[x] = (row[x] + ((a + prev[x]) >> 1)) & 0xFF
        elif ftype == 4:
            for x in range(stride):
                a = row[x - 4] if x >= 4 else 0
                b = prev[x]
                c = prev[x - 4] if x >= 4 else 0
                row[x] = (row[x] + _paeth(a, b, c)) & 0xFF
        rows.append(bytes(row))
        prev = row
    return w, h, rows


def encode_rgba_png(w, h, rows):
    def chunk(ctype, body):
        return struct.pack(">I", len(body)) + ctype + body + struct.pack(">I", zlib.crc32(ctype + body) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)
    raw = b"".join(b"\x00" + r for r in rows)
    return b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 9)) + chunk(b"IEND", b"")


def resize_rgba(w, h, rows, nw, nh):
    out = []
    for ny in range(nh):
        sy = (ny + 0.5) * h / nh - 0.5
        y0 = max(0, min(h - 1, int(sy)))
        y1 = max(0, min(h - 1, y0 + 1))
        fy = max(0.0, min(1.0, sy - y0))
        row = bytearray(nw * 4)
        for nx in range(nw):
            sx = (nx + 0.5) * w / nw - 0.5
            x0 = max(0, min(w - 1, int(sx)))
            x1 = max(0, min(w - 1, x0 + 1))
            fx = max(0.0, min(1.0, sx - x0))
            for ch in range(4):
                p00 = rows[y0][x0 * 4 + ch]
                p10 = rows[y0][x1 * 4 + ch]
                p01 = rows[y1][x0 * 4 + ch]
                p11 = rows[y1][x1 * 4 + ch]
                v = (p00 * (1 - fx) * (1 - fy) + p10 * fx * (1 - fy)
                     + p01 * (1 - fx) * fy + p11 * fx * fy)
                row[nx * 4 + ch] = max(0, min(255, int(round(v))))
        out.append(bytes(row))
    return encode_rgba_png(nw, nh, out)


def tint_rgba_png(path, rgb, target_size=None):
    w, h, rows = read_rgba_png(path)
    r, g, b = rgb
    tinted = []
    for row in rows:
        out = bytearray(len(row))
        for i in range(0, len(row), 4):
            a = row[i + 3]
            out[i], out[i + 1], out[i + 2], out[i + 3] = r, g, b, a
        tinted.append(bytes(out))
    if target_size and (w, h) != (target_size, target_size):
        return resize_rgba(w, h, tinted, target_size, target_size)
    return encode_rgba_png(w, h, tinted)


def write_ico(out_path, frames):
    """frames: list of (size_px, png_bytes)."""
    header = struct.pack("<HHH", 0, 1, len(frames))
    offset = 6 + 16 * len(frames)
    dirs = []
    blobs = []
    for sz, png_bytes in frames:
        b = 0 if sz >= 256 else sz
        dirs.append(struct.pack("<BBBBHHII", b, b, 0, 0, 1, 32, len(png_bytes), offset))
        blobs.append(png_bytes)
        offset += len(png_bytes)
    with open(out_path, "wb") as f:
        f.write(header)
        for d in dirs:
            f.write(d)
        for bl in blobs:
            f.write(bl)


def main():
    iconset = os.path.join(ROOT, "mac", "AppIcon.iconset")
    p16 = open(os.path.join(iconset, "icon_16x16.png"), "rb").read()
    p32 = open(os.path.join(iconset, "icon_32x32.png"), "rb").read()
    p128 = os.path.join(iconset, "icon_128x128.png")
    w128, h128, r128 = read_rgba_png(p128)
    p24 = resize_rgba(w128, h128, r128, 24, 24)
    p48 = resize_rgba(w128, h128, r128, 48, 48)
    p256 = open(os.path.join(iconset, "icon_256x256.png"), "rb").read()
    write_ico(os.path.join(HERE, "AppIcon.ico"), [(16, p16), (24, p24), (32, p32), (48, p48), (256, p256)])

    for state, src in [("Connected", "MenubarTemplate@2x.png"), ("Off", "MenubarOffTemplate@2x.png")]:
        src_path = os.path.join(ROOT, "mac", src)
        for theme, rgb in [("Dark", (255, 255, 255)), ("Light", (17, 17, 17))]:
            frames = [(sz, tint_rgba_png(src_path, rgb, sz)) for sz in (16, 20, 24, 32)]
            write_ico(os.path.join(HERE, f"Tray{state}{theme}.ico"), frames)

    print("Generated Windows icons in", HERE)


if __name__ == "__main__":
    main()
