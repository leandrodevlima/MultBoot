#!/usr/bin/env python3
"""Gera os ícones do MultBoot (src/App/MultBoot.ico, gravado no .exe, e
src/App/MultBootWindow.ico, usado nas janelas) e, se pedido, uma prévia em PNG.

Desenha cada tamanho separadamente (não reduz a imagem grande), para ficar nítido
na barra de tarefas (16/24/32 px) e no Explorer (48/64/256 px).
Requer: pip install cairocffi
Uso: python3 tools/icon/make_icon.py [pasta_de_saida_da_previa]
"""
import io
import os
import struct
import sys

import cairocffi as cairo

SIZES = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
ROOT = os.path.abspath(os.path.join(os.path.dirname(__file__), "..", ".."))
ICO_PATH = os.path.join(ROOT, "src", "App", "MultBoot.ico")
# Ícone das janelas (recurso embutido): só os tamanhos pequenos, todos em BMP,
# que qualquer versão do System.Drawing.Icon consegue abrir.
WIN_ICO_PATH = os.path.join(ROOT, "src", "App", "MultBootWindow.ico")
WIN_SIZES = [16, 20, 24, 32, 40, 48, 64]


def hexc(v, a=1.0):
    return ((v >> 16) & 255) / 255.0, ((v >> 8) & 255) / 255.0, (v & 255) / 255.0, a


def rounded(ctx, x, y, w, h, r):
    ctx.new_sub_path()
    ctx.arc(x + w - r, y + r, r, -1.5708, 0)
    ctx.arc(x + w - r, y + h - r, r, 0, 1.5708)
    ctx.arc(x + r, y + h - r, r, 1.5708, 3.1416)
    ctx.arc(x + r, y + r, r, 3.1416, 4.7124)
    ctx.close_path()


def sd_card(ctx, x, y, w, h, r, cut):
    """Contorno de cartão SD: retângulo arredondado com o canto superior direito chanfrado."""
    ctx.new_sub_path()
    ctx.move_to(x + r, y)
    ctx.line_to(x + w - cut, y)
    ctx.line_to(x + w, y + cut)
    ctx.line_to(x + w, y + h - r)
    ctx.arc(x + w - r, y + h - r, r, 0, 1.5708)
    ctx.line_to(x + r, y + h)
    ctx.arc(x + r, y + h - r, r, 1.5708, 3.1416)
    ctx.line_to(x, y + r)
    ctx.arc(x + r, y + r, r, 3.1416, 4.7124)
    ctx.close_path()


def draw(size):
    s = float(size)
    surf = cairo.ImageSurface(cairo.FORMAT_ARGB32, size, size)
    ctx = cairo.Context(surf)
    ctx.set_antialias(cairo.ANTIALIAS_BEST)
    small = size <= 24

    # Fundo: quadrado arredondado azul (cor de destaque do app).
    m = 0.0 if small else s * 0.04
    bg = cairo.LinearGradient(0, m, 0, s - m)
    bg.add_color_stop_rgba(0, *hexc(0x5C9BFF))
    bg.add_color_stop_rgba(1, *hexc(0x2F6BDB))
    rounded(ctx, m, m, s - 2 * m, s - 2 * m, s * (0.18 if small else 0.22))
    ctx.set_source(bg)
    ctx.fill()

    # Cartões: dois atrás (vários ao mesmo tempo) e um na frente.
    cw, ch = s * 0.40, s * 0.52
    cx, cy = s * 0.22, s * 0.30
    rr, cut = s * 0.05, s * 0.12
    if small:
        cw, ch = s * 0.46, s * 0.58
        cx, cy = s * 0.16, s * 0.26
        cut = s * 0.15
    step = s * (0.085 if not small else 0.11)
    backs = 2 if size >= 32 else 1
    for i in range(backs, 0, -1):
        sd_card(ctx, cx + step * i, cy - step * i, cw, ch, rr, cut)
        ctx.set_source_rgba(1, 1, 1, 0.30 + 0.18 * (backs - i))
        ctx.fill()
    sd_card(ctx, cx, cy, cw, ch, rr, cut)
    ctx.set_source_rgba(*hexc(0xFFFFFF))
    ctx.fill()

    # Contatos do cartão (só onde aparecem).
    if size >= 40:
        n = 4
        gap = cw * 0.06
        pw = (cw - cut * 0.9 - gap * (n + 1)) / n
        for k in range(n):
            px = cx + gap + k * (pw + gap)
            rounded(ctx, px, cy + ch * 0.10, pw, ch * 0.20, min(pw, ch * 0.2) * 0.3)
            ctx.set_source_rgba(*hexc(0x2F6BDB, 0.85))
            ctx.fill()

    # Selo verde com visto: gravado e conferido.
    br = s * (0.185 if not small else 0.23)
    bx = by = s * (0.69 if not small else 0.70)
    ctx.arc(bx, by, br + s * (0.04 if not small else 0.05), 0, 6.2832)
    ctx.set_source_rgba(*hexc(0x2F6BDB))
    ctx.fill()
    ctx.arc(bx, by, br, 0, 6.2832)
    ctx.set_source_rgba(*hexc(0x22C55E))
    ctx.fill()
    ctx.set_source_rgba(1, 1, 1, 1)
    ctx.set_line_width(max(1.4, br * 0.30))
    ctx.set_line_cap(cairo.LINE_CAP_ROUND)
    ctx.set_line_join(cairo.LINE_JOIN_ROUND)
    ctx.move_to(bx - br * 0.48, by + br * 0.02)
    ctx.line_to(bx - br * 0.12, by + br * 0.38)
    ctx.line_to(bx + br * 0.50, by - br * 0.36)
    ctx.stroke()

    surf.flush()
    return surf


def to_rgba(surf):
    """Pixels do cairo (BGRA pré-multiplicado) -> RGBA sem pré-multiplicação, linha a linha de cima para baixo."""
    w, h, stride = surf.get_width(), surf.get_height(), surf.get_stride()
    data = bytes(surf.get_data())
    out = bytearray(w * h * 4)
    for yy in range(h):
        for xx in range(w):
            i = yy * stride + xx * 4
            b, g, r, a = data[i], data[i + 1], data[i + 2], data[i + 3]
            if a:
                r, g, b = min(255, r * 255 // a), min(255, g * 255 // a), min(255, b * 255 // a)
            o = (yy * w + xx) * 4
            out[o:o + 4] = bytes((r, g, b, a))
    return w, h, bytes(out)


def bmp_entry(w, h, rgba):
    """Imagem do .ico em DIB de 32 bits (BGRA, de baixo para cima) com máscara AND."""
    header = struct.pack("<IiiHHIIiiII", 40, w, h * 2, 1, 32, 0, 0, 0, 0, 0, 0)
    rows = []
    for yy in range(h - 1, -1, -1):
        row = bytearray()
        for xx in range(w):
            r, g, b, a = rgba[(yy * w + xx) * 4:(yy * w + xx) * 4 + 4]
            row += bytes((b, g, r, a))
        rows.append(bytes(row))
    mask_stride = ((w + 31) // 32) * 4
    mask = bytearray()
    for yy in range(h - 1, -1, -1):
        bits = bytearray(mask_stride)
        for xx in range(w):
            if rgba[(yy * w + xx) * 4 + 3] == 0:
                bits[xx // 8] |= 0x80 >> (xx % 8)
        mask += bits
    return header + b"".join(rows) + bytes(mask)


def png_bytes(surf):
    buf = io.BytesIO()
    surf.write_to_png(buf)
    return buf.getvalue()


def main():
    preview_dir = sys.argv[1] if len(sys.argv) > 1 else None
    images = []
    for size in SIZES:
        surf = draw(size)
        if size >= 96:   # tamanhos grandes em PNG (menor); pequenos em BMP, compatível com tudo
            images.append((size, png_bytes(surf)))
        else:
            w, h, rgba = to_rgba(surf)
            images.append((size, bmp_entry(w, h, rgba)))
        if preview_dir:
            os.makedirs(preview_dir, exist_ok=True)
            surf.write_to_png(os.path.join(preview_dir, "icon_%d.png" % size))

    write_ico(ICO_PATH, images)
    write_ico(WIN_ICO_PATH, [(s, b) for s, b in images if s in WIN_SIZES and not b.startswith(b"\x89PNG")])


def write_ico(path, images):
    out = bytearray(struct.pack("<HHH", 0, 1, len(images)))
    offset = 6 + 16 * len(images)
    for size, blob in images:
        d = 0 if size >= 256 else size
        out += struct.pack("<BBBBHHII", d, d, 0, 0, 1, 32, len(blob), offset)
        offset += len(blob)
    for _, blob in images:
        out += blob
    with open(path, "wb") as f:
        f.write(out)
    print("%s (%d bytes, %d tamanhos)" % (path, len(out), len(images)))

if __name__ == "__main__":
    main()
