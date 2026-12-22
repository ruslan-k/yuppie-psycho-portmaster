#!/usr/bin/env python3
"""Update MonoGame Video .xnb metadata (width/height) to match downscaled .ogv videos."""
import os
import struct
import subprocess
import sys


def lz4_decompress(src: bytes, out_len: int) -> bytes:
    out = bytearray()
    i, n = 0, len(src)
    while i < n and len(out) < out_len:
        tok = src[i]
        i += 1
        lit_len = tok >> 4
        if lit_len == 15:
            while True:
                b = src[i]
                i += 1
                lit_len += b
                if b != 255:
                    break
        out.extend(src[i : i + lit_len])
        i += lit_len
        if i >= n or len(out) >= out_len:
            break
        off = src[i] | (src[i + 1] << 8)
        i += 2
        m_len = (tok & 0xF) + 4
        if (tok & 0xF) == 15:
            while True:
                b = src[i]
                i += 1
                m_len += b
                if b != 255:
                    break
        for _ in range(m_len):
            out.append(out[-off])
    return bytes(out)


def probe_ogv(ogv_path: str) -> tuple[int, int]:
    out = subprocess.check_output(
        [
            "ffprobe",
            "-v",
            "error",
            "-select_streams",
            "v:0",
            "-show_entries",
            "stream=width,height",
            "-of",
            "csv=p=0",
            ogv_path,
        ],
        text=True,
    ).strip()
    w_s, h_s = out.split(",")
    return int(w_s), int(h_s)


def patch_video_xnb(xnb_path: str, new_w: int, new_h: int) -> bool:
    data = open(xnb_path, "rb").read()
    if len(data) < 14 or data[:3] != b"XNB":
        raise ValueError(f"Not an XNB file: {xnb_path}")

    platform = data[3:4]
    version = data[4:5]
    flags = data[5]
    if flags == 0x40:
        uncomp_len = struct.unpack_from("<I", data, 10)[0]
        payload = bytearray(lz4_decompress(data[14:], uncomp_len))
    elif flags == 0x00:
        payload = bytearray(data[10:])
    else:
        raise ValueError(f"Unsupported XNB compression flags 0x{flags:02x} in {xnb_path}")

    if b"VideoReader" not in payload:
        raise ValueError(f"Not a VideoReader XNB: {xnb_path}")

    # VideoReader layout ends with:
    #   [typeId=3][durationMs:i32][typeId=3][width:i32][typeId=3][height:i32][typeId=4][fps:f32][typeId=3][soundTrackType:i32]
    tail_off = len(payload) - 25
    t1, dur, t2, old_w, t3, old_h, t4, fps, t5, snd = struct.unpack_from("<BiBiBiBfBi", payload, tail_off)
    if (t1, t2, t3, t4, t5) != (3, 3, 3, 4, 3):
        raise ValueError(f"Unexpected VideoReader tail types {(t1,t2,t3,t4,t5)} in {xnb_path}")

    if old_w == new_w and old_h == new_h:
        return False

    struct.pack_into("<BiBiBiBfBi", payload, tail_off, t1, dur, t2, new_w, t3, new_h, t4, fps, t5, snd)
    # Write standard uncompressed XNB (flags=0x00): header(10B) + payload
    total_size = 10 + len(payload)
    out = b"XNB" + platform + version + b"\x00" + struct.pack("<I", total_size) + bytes(payload)
    tmp = xnb_path + ".tmp"
    with open(tmp, "wb") as f:
        f.write(out)
    os.replace(tmp, xnb_path)
    return True


def main() -> int:
    if len(sys.argv) != 2:
        print("Usage: patch_video_xnb.py <content/media/video dir>", file=sys.stderr)
        return 1
    vid_dir = sys.argv[1]
    patched = 0
    checked = 0
    for name in sorted(os.listdir(vid_dir)):
        if not name.endswith(".ogv"):
            continue
        stem = name[:-4]
        xnb = os.path.join(vid_dir, stem + ".xnb")
        ogv = os.path.join(vid_dir, name)
        if not os.path.isfile(xnb):
            continue
        w, h = probe_ogv(ogv)
        checked += 1
        if patch_video_xnb(xnb, w, h):
            patched += 1
    print(f"[patch_video_xnb] Updated {patched}/{checked} video .xnb descriptors to match .ogv dimensions.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
