"""A PNG decoder, so a drawn picture can be a data source.

Someone sketches a curve — in a drawing app, on paper, photographed — and that sketch becomes the
shape of a column. That is the whole point of the raster path, and it needs the pixels, so the
decoder is here rather than in a dependency: a third-party image library would have to exist,
agree with itself, and be installable in all three languages.

What real exports actually produce is supported: 8-bit and 16-bit grayscale, RGB, gray+alpha and
RGBA, plus 8-bit palette, with the transparency a tRNS chunk gives. Sub-byte depths and Adam7
interlacing raise a clear "re-export" error instead of decoding wrongly, and so does a file that is
cut off or damaged — a picture read incorrectly would still produce data, and nobody would notice.
"""

from __future__ import annotations

import struct
import zlib
from dataclasses import dataclass

SIGNATURE = b"\x89PNG\r\n\x1a\n"

_DAMAGED = "pattern: the PNG is cut off or damaged — export or download it again"

# Channels carried by each colour type: grayscale, RGB, palette index, gray+alpha, RGBA.
_CHANNELS = {0: 1, 2: 3, 3: 1, 4: 2, 6: 4}


@dataclass(frozen=True, slots=True)
class Image:
    width: int
    height: int
    rgba: bytearray
    """Row-major RGBA, four bytes per pixel: ``rgba[(y*width + x)*4 + c]``."""


def is_png(data: bytes) -> bool:
    """Whether the signature is there — which is how a ``src`` is told PNG from SVG."""
    return data[: len(SIGNATURE)] == SIGNATURE


def decode(data: bytes) -> Image:
    if not is_png(data):
        raise ValueError("pattern: src is not a PNG image")

    width = height = bit_depth = color_type = interlace = 0
    seen_header = False
    palette: bytes | None = None
    transparency: bytes | None = None
    idat: list[bytes] = []

    pos = 8
    while pos + 8 <= len(data):
        (length,) = struct.unpack_from(">I", data, pos)
        chunk_type = data[pos + 4 : pos + 8]
        start = pos + 8
        body = data[start : start + length]

        if chunk_type == b"IHDR":
            if len(body) < 13:
                raise ValueError(_DAMAGED)
            width, height = struct.unpack_from(">II", data, start)
            bit_depth = data[start + 8]
            color_type = data[start + 9]
            interlace = data[start + 12]
            seen_header = True
        elif chunk_type == b"PLTE":
            palette = body
        elif chunk_type == b"tRNS":
            transparency = body
        elif chunk_type == b"IDAT":
            idat.append(body)
        elif chunk_type == b"IEND":
            break

        pos = start + length + 4  # past the body and its CRC

    if not seen_header:
        raise ValueError("pattern: PNG has no IHDR header")
    if interlace != 0:
        raise ValueError("pattern: interlaced PNG is unsupported — re-export without interlacing")
    channels = _CHANNELS.get(color_type)
    if channels is None:
        raise ValueError(f"pattern: unsupported PNG color type {color_type}")
    if not (bit_depth == 8 or (bit_depth == 16 and color_type != 3)):
        raise ValueError(
            f"pattern: PNG bit depth {bit_depth} (color type {color_type}) is unsupported "
            "— re-export as 8-bit"
        )

    raw = _inflate(b"".join(idat))
    bytes_per_sample = 2 if bit_depth == 16 else 1
    bpp = channels * bytes_per_sample
    stride = width * bpp
    # Every row is one filter byte and its pixels. With fewer the rest of the picture would be made
    # up.
    if width == 0 or height == 0 or len(raw) < height * (stride + 1):
        raise ValueError(_DAMAGED)
    pixels = _defilter(raw, height, stride, bpp)
    rgba = _to_rgba(pixels, width, height, color_type, bit_depth, palette, transparency)
    return Image(width, height, rgba)


def _inflate(data: bytes) -> bytes:
    """The pixel data that is there. Its end may be missing; what is there must be sound."""
    try:
        return zlib.decompressobj().decompress(data)
    except zlib.error:
        raise ValueError(_DAMAGED) from None


def luminance(r: int, g: int, b: int) -> float:
    """Perceptual luminance 0..255 of an RGB triple, Rec. 601."""
    return 0.299 * r + 0.587 * g + 0.114 * b


def _defilter(raw: bytes, height: int, stride: int, bpp: int) -> bytearray:
    """The scanline filters reversed — None, Sub, Up, Average, Paeth."""
    out = bytearray(height * stride)
    at = 0
    for y in range(height):
        filter_type = raw[at]
        at += 1
        row = y * stride
        prev = row - stride
        for x in range(stride):
            cur = raw[at]
            at += 1
            a = out[row + x - bpp] if x >= bpp else 0
            b = out[prev + x] if y > 0 else 0
            c = out[prev + x - bpp] if y > 0 and x >= bpp else 0
            if filter_type == 0:
                value = cur
            elif filter_type == 1:
                value = cur + a
            elif filter_type == 2:
                value = cur + b
            elif filter_type == 3:
                value = cur + ((a + b) >> 1)
            elif filter_type == 4:
                value = cur + _paeth(a, b, c)
            else:
                raise ValueError(f"pattern: PNG scanline uses unknown filter {filter_type}")
            out[row + x] = value & 0xFF
    return out


def _paeth(a: int, b: int, c: int) -> int:
    p = a + b - c
    pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
    if pa <= pb and pa <= pc:
        return a
    return b if pb <= pc else c


def _transparent_pixel(chunk: bytes | None, color_type: int, bit_depth: int) -> bytes | None:
    """The colour a tRNS chunk makes transparent, as the bytes of one pixel.

    A palette has an alpha for each entry instead, and the other two kinds of image have an alpha
    channel.
    """
    if chunk is None or color_type not in (0, 2):
        return None
    length = 2 * _CHANNELS[color_type]
    if len(chunk) < length:
        return None
    # Two bytes a sample at every depth; an 8-bit sample is the second of them.
    return chunk[:length] if bit_depth == 16 else chunk[1:length:2]


def _to_rgba(
    pixels: bytearray,
    width: int,
    height: int,
    color_type: int,
    bit_depth: int,
    palette: bytes | None,
    transparency: bytes | None,
) -> bytearray:
    """The defiltered samples expanded into RGBA, resolving palette, alpha and bit depth."""
    rgba = bytearray(width * height * 4)
    channels = _CHANNELS.get(color_type, 1)
    step = 2 if bit_depth == 16 else 1  # only the high byte of a 16-bit sample is read
    bpp = channels * step
    clear = _transparent_pixel(transparency, color_type, bit_depth)
    # Black for an entry the palette does not have.
    colours = (palette or b"").ljust(256 * 3, b"\0")

    for i in range(width * height):
        src = i * bpp
        dst = i * 4
        a = 255
        if color_type == 0:
            r = g = b = pixels[src]
        elif color_type == 2:
            r, g, b = pixels[src], pixels[src + step], pixels[src + 2 * step]
        elif color_type == 3:
            index = pixels[src]
            r, g, b = colours[index * 3 : index * 3 + 3]
            a = transparency[index] if transparency and index < len(transparency) else 255
        elif color_type == 4:
            r = g = b = pixels[src]
            a = pixels[src + step]
        else:
            r, g, b = pixels[src], pixels[src + step], pixels[src + 2 * step]
            a = pixels[src + 3 * step]
        if clear is not None and pixels[src : src + bpp] == clear:
            a = 0
        rgba[dst] = r
        rgba[dst + 1] = g
        rgba[dst + 2] = b
        rgba[dst + 3] = a
    return rgba
