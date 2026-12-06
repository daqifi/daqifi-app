#!/usr/bin/env python3
"""Make the light-lettered logo for dark surfaces from DAQiFi.png (#854).

DAQiFi.png has near-black "DAQIFI" lettering, so the desktop splash and the
migration window could not show it on a dark background. This script writes
DAQiFi-light.png: the same image with the lettering in the TextPrimary colour
(#F5F5F7). The colour of the blue mark and the blue "Data Acquisition" line does
not change.

DAQiFi.png also has 80 % opacity overall: its solid areas have alpha 205. On a
light background that only made the logo a little paler, but on a dark surface
it made the lettering grey and the blue dim and muddy. So the variant scales
every alpha by 255/205 (clipped at 255): the solid areas become opaque and the
anti-aliased edges keep their ramp.

The lettering and its drop shadow are both pure black, so colour alone cannot
tell them apart. Their alpha can:
  * Letter body: alpha 205 (the whole logo has 80 % opacity).
  * Anti-aliased letter edge: one pixel wide, next to the body.
  * Shadow: everything further out. It stays black, so no light haze appears.
On an edge pixel the shadow under it is estimated from the shadow pixels around
it, and only the letter's share of the pixel is made light. Thus the edges keep
their anti-aliasing and get no dark fringe.

Only the Python standard library is used (no PIL on the build Macs).

Usage:
    python3 tools/logo/make_light_logo.py            # rebuild the committed asset
    python3 tools/logo/make_light_logo.py IN OUT     # other paths
"""
import os
import struct
import sys
import zlib

IMAGES = os.path.join(os.path.dirname(os.path.abspath(__file__)),
                      '..', '..', 'Daqifi.Avalonia', 'Daqifi.Desktop', 'Images')
DEFAULT_IN = os.path.join(IMAGES, 'DAQiFi.png')
DEFAULT_OUT = os.path.join(IMAGES, 'DAQiFi-light.png')

LIGHT = (0xF5, 0xF5, 0xF7)  # TextPrimary in Resources/DesignTokens.axaml
BODY_ALPHA = 205            # the alpha of every solid area in DAQiFi.png (80 %)
BODY_MIN_ALPHA = 200        # a pixel at least this opaque is letter body
NEAR_BLACK = 24             # max channel value of a lettering/shadow pixel
SHADOW_RADIUS = 2           # how far to look for shadow beside an edge pixel

PNG_SIGNATURE = b'\x89PNG\r\n\x1a\n'


def _paeth(a, b, c):
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def read_png(path):
    """Return (width, height, rgba bytearray) for an 8-bit RGBA, non-interlaced PNG."""
    data = open(path, 'rb').read()
    if data[:8] != PNG_SIGNATURE:
        raise ValueError(f'{path}: not a PNG')
    pos, idat, header = 8, b'', None
    while pos < len(data):
        length, kind = struct.unpack('>I4s', data[pos:pos + 8])
        body = data[pos + 8:pos + 8 + length]
        pos += 12 + length
        if kind == b'IHDR':
            header = struct.unpack('>IIBBBBB', body)
        elif kind == b'IDAT':
            idat += body
    width, height, depth, colour, _, _, interlace = header
    if (depth, colour, interlace) != (8, 6, 0):
        raise ValueError(f'{path}: only 8-bit RGBA non-interlaced PNGs are supported')

    raw = zlib.decompress(idat)
    stride = width * 4
    pixels = bytearray()
    prev = bytearray(stride)
    for y in range(height):
        start = y * (stride + 1)
        kind = raw[start]
        line = bytearray(raw[start + 1:start + 1 + stride])
        for x in range(stride):
            a = line[x - 4] if x >= 4 else 0
            b = prev[x]
            c = prev[x - 4] if x >= 4 else 0
            if kind == 1:
                line[x] = (line[x] + a) & 0xFF
            elif kind == 2:
                line[x] = (line[x] + b) & 0xFF
            elif kind == 3:
                line[x] = (line[x] + ((a + b) >> 1)) & 0xFF
            elif kind == 4:
                line[x] = (line[x] + _paeth(a, b, c)) & 0xFF
        pixels += line
        prev = line
    return width, height, pixels


def write_png(path, width, height, pixels):
    """Write 8-bit RGBA pixels as a PNG with the Paeth filter on every row."""
    stride = width * 4
    raw = bytearray()
    prev = bytearray(stride)
    for y in range(height):
        line = pixels[y * stride:(y + 1) * stride]
        raw.append(4)
        for x in range(stride):
            a = line[x - 4] if x >= 4 else 0
            c = prev[x - 4] if x >= 4 else 0
            raw.append((line[x] - _paeth(a, prev[x], c)) & 0xFF)
        prev = line

    def chunk(kind, body):
        return (struct.pack('>I', len(body)) + kind + body
                + struct.pack('>I', zlib.crc32(kind + body) & 0xFFFFFFFF))

    with open(path, 'wb') as out:
        out.write(PNG_SIGNATURE)
        out.write(chunk(b'IHDR', struct.pack('>IIBBBBB', width, height, 8, 6, 0, 0, 0)))
        out.write(chunk(b'IDAT', zlib.compress(bytes(raw), 9)))
        out.write(chunk(b'IEND', b''))


def make_light(width, height, pixels):
    """Return a copy of pixels with the lettering in LIGHT and the solid areas opaque."""
    def alpha(x, y):
        return pixels[(y * width + x) * 4 + 3]

    def is_dark(x, y):
        r, g, b = pixels[(y * width + x) * 4:(y * width + x) * 4 + 3]
        return max(r, g, b) <= NEAR_BLACK and max(r, g, b) - min(r, g, b) <= 6

    dark = [[is_dark(x, y) for x in range(width)] for y in range(height)]
    body = [[dark[y][x] and alpha(x, y) >= BODY_MIN_ALPHA for x in range(width)]
            for y in range(height)]

    def touches_body(x, y):
        return any(body[ny][nx]
                   for ny in range(max(0, y - 1), min(height, y + 2))
                   for nx in range(max(0, x - 1), min(width, x + 2)))

    edge = [[dark[y][x] and not body[y][x] and alpha(x, y) > 0 and touches_body(x, y)
             for x in range(width)] for y in range(height)]

    out = bytearray(pixels)
    for y in range(height):
        for x in range(width):
            # Alphas before the logo's 80 % opacity: total = letter + shadow*(1-letter).
            total = alpha(x, y) / BODY_ALPHA
            if body[y][x]:
                letter = 1.0  # any alpha above BODY_ALPHA is shadow under the letter
            elif edge[y][x]:
                # The shadow under this pixel is about as dense as the densest pure
                # shadow pixel next to it. An under-estimate only makes the edge a
                # little lighter, never darker, so it cannot make a dark fringe.
                shadow = 0
                for ny in range(max(0, y - SHADOW_RADIUS), min(height, y + SHADOW_RADIUS + 1)):
                    for nx in range(max(0, x - SHADOW_RADIUS), min(width, x + SHADOW_RADIUS + 1)):
                        if dark[ny][nx] and not body[ny][nx] and not edge[ny][nx]:
                            shadow = max(shadow, alpha(nx, ny))
                s = min(shadow / BODY_ALPHA, 0.99)
                letter = max(0.0, (min(total, 1.0) - s) / (1 - s))
            else:
                continue  # transparent, blue, or shadow: keep its colour
            share = min(1.0, letter / total)  # the letter's part of this pixel's colour
            i = (y * width + x) * 4
            out[i:i + 3] = bytes(round(channel * share) for channel in LIGHT)

    # Remove the logo's 80 % opacity. Done last, because the steps above read the
    # original alphas.
    for i in range(3, len(out), 4):
        out[i] = min(255, round(out[i] * 255 / BODY_ALPHA))
    return out


def main(argv):
    src, dst = (argv[1], argv[2]) if len(argv) == 3 else (DEFAULT_IN, DEFAULT_OUT)
    width, height, pixels = read_png(src)
    write_png(dst, width, height, make_light(width, height, pixels))
    print(f'wrote {os.path.normpath(dst)} ({width}x{height})')


if __name__ == '__main__':
    main(sys.argv)
