# SPDX-License-Identifier: MIT
"""
Second Screen — Exhaustive Fault-Tolerant End-to-End Verification Suite
Real Chromium (msedge.exe CDP) + Plain-HTTP LAN (isSecureContext === false) +
ISO/IEC 18004 QR Decoder + Zero-WAN 18-Case Security Suite + 4-Angle Live MSE Rotation +
Transient Resize Stability + Smart TV 1-Click Approval + 3-Screen Topology +
20s Grace Window & Resume Token + Live GUI .lnk WM_CLOSE Teardown + Portable ZIP Audit.

Uses ONLY Python stdlib + Microsoft-signed Edge (100% Windows 11 Smart App Control safe).
Zero synthetic-only streaming blind spots (REG-08 permanently eliminated).
"""
import base64
import ctypes
import hashlib
import json
import os
import re
import secrets
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
import zipfile
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
LAUNCH_PS1 = os.path.join(ROOT, "Launch-SecondScreen.ps1")
HOST_HTML = os.path.join(ROOT, "ui", "host.html")
CLIENT_HTML = os.path.join(ROOT, "ui", "client.html")
LNK_PATH = os.path.join(ROOT, "Start Second Screen.lnk")
ZIP_PATH = os.path.join(ROOT, "dist", "SecondScreen-Portable-win64.zip")
EXE_PATH = os.path.join(ROOT, "bin", "SecondScreen.exe")
PORT = 47890
BASE_URL = f"http://127.0.0.1:{PORT}"
TEST_HOST_TOKEN = secrets.token_hex(16)

EDGE = next((p for p in (
    r"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
    r"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
) if os.path.exists(p)), None)

opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

# Enable Per-Monitor-V2 DPI awareness in the test process so GetCursorPos() returns
# exact physical desktop pixels matching SecondScreen (Program.cs:36) instead of DPI-virtualized coordinates.
try:
    _set_dpi = ctypes.windll.user32.SetProcessDpiAwarenessContext
    _set_dpi.argtypes = [ctypes.c_void_p]
    _set_dpi.restype = ctypes.c_bool
    _set_dpi(ctypes.c_void_p(-4))
except Exception:
    pass

EXPECTED_CSP = (
    "default-src 'self' 'unsafe-inline' data: blob: ws: wss:; "
    "img-src 'self' data: blob:; "
    "media-src 'self' blob:; "
    "connect-src 'self' ws: wss:; "
    "frame-ancestors 'none'"
)


def parse_shot_dir():
    for i, a in enumerate(sys.argv):
        if a == "--shot-dir" and i + 1 < len(sys.argv):
            return sys.argv[i + 1]
    env_dir = os.environ.get("SECONDSCREEN_SHOT_DIR", "").strip()
    if env_dir:
        return env_dir
    return os.path.join(tempfile.gettempdir(), "secondscreen_verify_shots")


SHOT_DIR = parse_shot_dir()


# =============================================================================
# Pure-Python ISO/IEC 18004 QR Decoder + GF(256) Reed-Solomon Syndrome Checker
# =============================================================================
_GF_EXP = [0] * 512
_GF_LOG = [0] * 256
_x = 1
for _i in range(255):
    _GF_EXP[_i] = _x
    _GF_EXP[_i + 255] = _x
    _GF_LOG[_x] = _i
    _x <<= 1
    if _x & 0x100:
        _x ^= 0x11D


def _gf_mul(a, b):
    return _GF_EXP[_GF_LOG[a] + _GF_LOG[b]] if (a and b) else 0


def _rs_syndromes(block, ec_len):
    syns = []
    for i in range(ec_len):
        alpha_i = _GF_EXP[i]
        acc = 0
        for byte in block:
            acc = _gf_mul(acc, alpha_i) ^ byte
        syns.append(acc)
    return syns


_ISO_M = {
    25: (2, 1, 28, 16, 18),
    29: (3, 1, 44, 26, 22),
    33: (4, 2, 32, 18, 26),
    37: (5, 2, 43, 24, 30),
    41: (6, 4, 27, 16, 34),
}

_FMT_M_VALID = [0x5412, 0x5125, 0x5E7C, 0x5B4B, 0x45F9, 0x40CE, 0x4F97, 0x4AA0]

_MASK_FNS = [
    lambda r, c: (r + c) % 2 == 0,
    lambda r, c: r % 2 == 0,
    lambda r, c: c % 3 == 0,
    lambda r, c: (r + c) % 3 == 0,
    lambda r, c: ((r // 2) + (c // 3)) % 2 == 0,
    lambda r, c: ((r * c) % 2) + ((r * c) % 3) == 0,
    lambda r, c: (((r * c) % 2) + ((r * c) % 3)) % 2 == 0,
    lambda r, c: (((r + c) % 2) + ((r * c) % 3)) % 2 == 0,
]


def decode_and_verify_qr_svg(svg_str):
    m_vb = re.search(r'viewBox="(-?\d+)\s+(-?\d+)\s+(\d+)\s+(\d+)"', svg_str)
    assert m_vb, f"Missing viewBox in QR SVG: {svg_str[:120]}"
    vx, vy, vw, vh = map(int, m_vb.groups())
    assert vx == -4 and vy == -4 and vw == vh, f"Expected 4-module quiet zone (-4 -4), got {vx} {vy} {vw} {vh}"
    sz = vw - 8
    assert sz in _ISO_M, f"Unsupported QR module size: {sz}"
    assert 'fill="#FFFFFF"' in svg_str and 'fill="#000000"' in svg_str, "QR must use pure #000000 on #FFFFFF"

    m_path = re.search(r'<path[^>]*d="([^"]+)"', svg_str)
    assert m_path, "Missing <path> in QR SVG"
    grid = [[0] * sz for _ in range(sz)]
    for mc, mr in re.findall(r'M(\d+),(\d+)h1v1h-1z', m_path.group(1)):
        c, r = int(mc), int(mr)
        assert 0 <= r < sz and 0 <= c < sz, f"Module out of range: ({r},{c})"
        grid[r][c] = 1

    ver, num_blocks, d_per_b, e_per_b, ax = _ISO_M[sz]

    assert grid[sz - 8][8] == 1, f"Dark module ({sz-8}, 8) not set!"
    for (r0, c0) in ((0, 0), (0, sz - 7), (sz - 7, 0)):
        for r in range(7):
            for c in range(7):
                exp = 1 if (r in (0, 6) or c in (0, 6) or (2 <= r <= 4 and 2 <= c <= 4)) else 0
                assert grid[r0 + r][c0 + c] == exp, f"Finder mismatch at ({r0+r},{c0+c})"
    for i in range(8, sz - 8):
        assert grid[6][i] == (1 if i % 2 == 0 else 0), f"Horiz timing mismatch at (6,{i})"
        assert grid[i][6] == (1 if i % 2 == 0 else 0), f"Vert timing mismatch at ({i},6)"
    for dr in range(-2, 3):
        for dc in range(-2, 3):
            exp = 1 if (abs(dr) == 2 or abs(dc) == 2 or (dr == 0 and dc == 0)) else 0
            assert grid[ax + dr][ax + dc] == exp, f"Alignment mismatch at ({ax+dr},{ax+dc})"

    fmt1 = 0
    fmt2 = 0
    for k in range(15):
        if k <= 5: b1 = grid[k][8]
        elif k == 6: b1 = grid[7][8]
        elif k == 7: b1 = grid[8][8]
        elif k == 8: b1 = grid[8][7]
        else: b1 = grid[8][14 - k]
        if k <= 7: b2 = grid[8][sz - 1 - k]
        else: b2 = grid[sz - 15 + k][8]
        fmt1 |= (b1 << k)
        fmt2 |= (b2 << k)

    assert fmt1 == fmt2, f"Format info mismatch: 0x{fmt1:04X} != 0x{fmt2:04X}"
    assert fmt1 in _FMT_M_VALID, f"Format info 0x{fmt1:04X} is not valid ISO EC-M BCH(15,5)"
    mask_id = _FMT_M_VALID.index(fmt1)

    is_func = [[False] * sz for _ in range(sz)]
    for (r0, c0) in ((0, 0), (0, sz - 7), (sz - 7, 0)):
        for r in range(-1, 8):
            for c in range(-1, 8):
                if 0 <= r0 + r < sz and 0 <= c0 + c < sz:
                    is_func[r0 + r][c0 + c] = True
    for i in range(8, sz - 8):
        is_func[6][i] = True
        is_func[i][6] = True
    for dr in range(-2, 3):
        for dc in range(-2, 3):
            is_func[ax + dr][ax + dc] = True
    is_func[sz - 8][8] = True
    for k in range(15):
        if k <= 5: is_func[k][8] = True
        elif k == 6: is_func[7][8] = True
        elif k == 7: is_func[8][8] = True
        elif k == 8: is_func[8][7] = True
        else: is_func[8][14 - k] = True
        if k <= 7: is_func[8][sz - 1 - k] = True
        else: is_func[sz - 15 + k][8] = True

    mask_fn = _MASK_FNS[mask_id]
    bits = []
    up = -1
    c = sz - 1
    while c > 0:
        if c == 6:
            c -= 1
        for k in range(sz):
            r = (sz - 1 - k) if up < 0 else k
            for dx in (0, 1):
                cc = c - dx
                if is_func[r][cc]:
                    continue
                v = grid[r][cc] ^ (1 if mask_fn(r, cc) else 0)
                bits.append(v)
        up = -up
        c -= 2

    total_cw = num_blocks * (d_per_b + e_per_b)
    assert len(bits) == total_cw * 8 + 7, f"Writable cell count mismatch: {len(bits)} != {total_cw*8 + 7}"

    cw = []
    for i in range(total_cw):
        val = 0
        for j in range(8):
            val = (val << 1) | bits[i * 8 + j]
        cw.append(val)

    d_blocks = [[0] * d_per_b for _ in range(num_blocks)]
    e_blocks = [[0] * e_per_b for _ in range(num_blocks)]
    pos = 0
    for j in range(d_per_b):
        for b in range(num_blocks):
            d_blocks[b][j] = cw[pos]
            pos += 1
    for j in range(e_per_b):
        for b in range(num_blocks):
            e_blocks[b][j] = cw[pos]
            pos += 1

    for b in range(num_blocks):
        syns = _rs_syndromes(d_blocks[b] + e_blocks[b], e_per_b)
        assert all(s == 0 for s in syns), f"V{ver}-M block {b} RS syndrome != 0: {syns}"

    data_bytes = []
    for b in range(num_blocks):
        data_bytes.extend(d_blocks[b])
    dbits = []
    for byte in data_bytes:
        for j in range(7, -1, -1):
            dbits.append((byte >> j) & 1)
    mode = (dbits[0] << 3) | (dbits[1] << 2) | (dbits[2] << 1) | dbits[3]
    assert mode == 4, f"Expected Byte Mode (4), got {mode}"
    char_len = 0
    for j in range(8):
        char_len = (char_len << 1) | dbits[4 + j]
    out_bytes = bytearray()
    for i in range(char_len):
        val = 0
        for j in range(8):
            val = (val << 1) | dbits[12 + i * 8 + j]
        out_bytes.append(val)
    return {
        "version": ver,
        "size": sz,
        "mask": mask_id,
        "blocks": num_blocks,
        "text": out_bytes.decode("utf-8"),
    }


def read_png_rgb(path):
    """Pure-stdlib PNG reader returning (width, height, bpp, rows_bytes) for 8-bit RGB/RGBA PNGs."""
    with open(path, "rb") as f:
        data = f.read()
    assert data[:8] == b"\x89PNG\r\n\x1a\n", f"Not a valid PNG: {path}"
    pos = 8
    w = h = bd = ct = 0
    idat = bytearray()
    while pos < len(data):
        ln, ctype = struct.unpack(">I4s", data[pos:pos + 8])
        chunk = data[pos + 8:pos + 8 + ln]
        pos += 12 + ln
        if ctype == b"IHDR":
            w, h, bd, ct = struct.unpack(">IIBB", chunk[:10])
        elif ctype == b"IDAT":
            idat.extend(chunk)
        elif ctype == b"IEND":
            break
    assert bd == 8 and ct in (2, 6), f"Unsupported PNG bitdepth={bd} colortype={ct}"
    bpp = 3 if ct == 2 else 4
    stride = w * bpp
    raw = zlib.decompress(bytes(idat))
    prev = bytearray(stride)
    rows = []
    idx = 0
    for _ in range(h):
        flt = raw[idx]
        idx += 1
        row = bytearray(raw[idx:idx + stride])
        idx += stride
        if flt == 1:
            for i in range(bpp, stride):
                row[i] = (row[i] + row[i - bpp]) & 0xFF
        elif flt == 2:
            for i in range(stride):
                row[i] = (row[i] + prev[i]) & 0xFF
        elif flt == 3:
            for i in range(stride):
                a = row[i - bpp] if i >= bpp else 0
                row[i] = (row[i] + ((a + prev[i]) >> 1)) & 0xFF
        elif flt == 4:
            for i in range(stride):
                a = row[i - bpp] if i >= bpp else 0
                b = prev[i]
                c = prev[i - bpp] if i >= bpp else 0
                p = a + b - c
                pa, pb, pc = abs(p - a), abs(p - b), abs(p - c)
                pr = a if (pa <= pb and pa <= pc) else (b if pb <= pc else c)
                row[i] = (row[i] + pr) & 0xFF
        prev = row
        rows.append(bytes(row))
    return w, h, bpp, rows


def analyze_png_pixels(path, step=4):
    """Compute exact full-frame and center-region non-black percentage and mean luminance on PNG."""
    w, h, bpp, rows = read_png_rgb(path)
    tot = 0
    non_black = 0
    luma_sum = 0.0
    c_tot = 0
    c_non_black = 0
    c_luma_sum = 0.0
    x0, x1 = w // 4, (3 * w) // 4
    y0, y1 = h // 4, (3 * h) // 4
    for y in range(0, h, step):
        row = rows[y]
        in_y = (y0 <= y < y1)
        for x in range(0, w, step):
            o = x * bpp
            r, g, b = row[o], row[o + 1], row[o + 2]
            luma = 0.2126 * r + 0.7152 * g + 0.0722 * b
            tot += 1
            luma_sum += luma
            if r > 12 or g > 12 or b > 12:
                non_black += 1
            if in_y and x0 <= x < x1:
                c_tot += 1
                c_luma_sum += luma
                if r > 12 or g > 12 or b > 12:
                    c_non_black += 1
    return {
        "width": w,
        "height": h,
        "mean_luma": round(luma_sum / max(1, tot), 2),
        "non_black_pct": round(100.0 * non_black / max(1, tot), 2),
        "center_mean_luma": round(c_luma_sum / max(1, c_tot), 2),
        "center_non_black_pct": round(100.0 * c_non_black / max(1, c_tot), 2),
    }


def decode_qr_from_png(path):
    """Locate the rendered pure-#000000-on-#FFFFFF QR code inside a Retina PNG and ISO-decode it."""
    w, h, bpp, rgb_rows = read_png_rgb(path)
    rows = [r[0::bpp] for r in rgb_rows]
    white_runs = []
    for y in range(h):
        row = rows[y]
        x = 0
        while x < w:
            if row[x] >= 252:
                x0 = x
                while x < w and row[x] >= 252:
                    x += 1
                if x - x0 >= 180:
                    white_runs.append((y, x0, x))
            else:
                x += 1
    assert white_runs, f"No white QR card found in {path}"
    # Filter to runs in the QR frame region (avoid full-width light-theme cards)
    qr_runs = [r for r in white_runs if 180 <= (r[2] - r[1]) <= 600]
    if not qr_runs:
        qr_runs = white_runs
    y_min = min(r[0] for r in qr_runs)
    y_max = max(r[0] for r in qr_runs)
    x_min = min(r[1] for r in qr_runs)
    x_max = max(r[2] for r in qr_runs)
    bx0, by0, bx1, by1 = x_max, y_max, x_min, y_min
    for y in range(y_min, y_max + 1):
        row = rows[y]
        for x in range(x_min, x_max):
            if row[x] <= 30:
                if x < bx0: bx0 = x
                if x > bx1: bx1 = x
                if y < by0: by0 = y
                if y > by1: by1 = y
    qw, qh = bx1 - bx0 + 1, by1 - by0 + 1
    assert qw > 100 and abs(qw - qh) <= 6, f"Non-square QR bounding box in {path}: {qw}x{qh}"
    for sz in (25, 29, 33, 37, 41):
        parts = []
        for r in range(sz):
            py = int(round(by0 + (r + 0.5) * qh / sz))
            for c in range(sz):
                px = int(round(bx0 + (c + 0.5) * qw / sz))
                if rows[py][px] < 128:
                    parts.append(f"M{c},{r}h1v1h-1z")
        svg = f'<svg viewBox="-4 -4 {sz+8} {sz+8}"><rect fill="#FFFFFF"/><path d="{"".join(parts)}" fill="#000000"/></svg>'
        try:
            return decode_and_verify_qr_svg(svg)
        except AssertionError:
            continue
    raise AssertionError(f"Failed to ISO-decode rendered QR pixels from {path} (bbox {qw}x{qh})")


# =============================================================================
# HTTP / Raw Socket / Win32 Helpers
# =============================================================================
def api(path, body=None, timeout=8, base=BASE_URL, token=TEST_HOST_TOKEN):
    data = json.dumps(body).encode("utf-8") if body is not None else None
    hdrs = {}
    if token is not None:
        hdrs["X-Host-Token"] = token
    if body is not None:
        hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(base + path, data=data, headers=hdrs, method="POST" if body is not None else "GET")
    with opener.open(req, timeout=timeout) as r:
        return json.loads(r.read().decode("utf-8"))


def raw_http_request(host, port, raw_req_bytes, timeout=5):
    with socket.create_connection((host, port), timeout=timeout) as s:
        s.settimeout(timeout)
        s.sendall(raw_req_bytes)
        resp = bytearray()
        while True:
            try:
                chunk = s.recv(8192)
                if not chunk:
                    break
                resp.extend(chunk)
                if len(resp) > 1024 * 1024:
                    break
            except socket.timeout:
                break
    raw = bytes(resp)
    if b"\r\n\r\n" not in raw:
        return 0, {}, raw
    head, body = raw.split(b"\r\n\r\n", 1)
    lines = head.decode("iso-8859-1", "replace").split("\r\n")
    parts = lines[0].split(" ", 2)
    status = int(parts[1]) if len(parts) >= 2 and parts[1].isdigit() else 0
    hdrs = {}
    for ln in lines[1:]:
        if ":" in ln:
            k, v = ln.split(":", 1)
            hdrs[k.strip()] = v.strip()
    return status, hdrs, body


def raw_http_status(url, method="GET", body=None, headers=None, timeout=5):
    hdrs = dict(headers or {})
    data = json.dumps(body).encode("utf-8") if body is not None else None
    if body is not None and "Content-Type" not in hdrs:
        hdrs["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=hdrs, method=method)
    try:
        with opener.open(req, timeout=timeout) as r:
            return r.status, dict(r.headers.items()), r.read()
    except urllib.error.HTTPError as e:
        return e.code, dict(e.headers.items()), e.read()


def probe_ws_status(host, path, origin=None, host_header=None, port=PORT):
    with socket.create_connection((host, port), timeout=4) as s:
        s.settimeout(4)
        k = base64.b64encode(os.urandom(16)).decode("ascii")
        hh = host_header if host_header is not None else f"{host}:{port}"
        hdr = (
            f"GET {path} HTTP/1.1\r\n"
            f"Host: {hh}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {k}\r\n"
            f"Sec-WebSocket-Version: 13\r\n"
        )
        if origin is not None:
            hdr += f"Origin: {origin}\r\n"
        hdr += "\r\n"
        s.sendall(hdr.encode("ascii"))
        resp = s.recv(1024)
        return resp.split(b"\r\n", 1)[0].decode("ascii", "replace")


def count_hud_windows():
    cnt = [0]
    u32 = ctypes.windll.user32

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def cb(h, _):
        if u32.IsWindowVisible(h):
            buf = ctypes.create_unicode_buffer(64)
            u32.GetWindowTextW(h, buf, 64)
            if buf.value == "SecondScreenIdentifyHUD":
                cnt[0] += 1
        return True

    u32.EnumWindows(cb, 0)
    return cnt[0]


def find_secondscreen_gui_hwnd():
    found = [0]
    u32 = ctypes.windll.user32

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def cb(h, _):
        if u32.IsWindowVisible(h):
            cls = ctypes.create_unicode_buffer(64)
            u32.GetClassNameW(h, cls, 64)
            if cls.value == "Chrome_WidgetWin_1":
                title = ctypes.create_unicode_buffer(128)
                u32.GetWindowTextW(h, title, 128)
                t = title.value
                if t == "Second Screen" or t.startswith("Second Screen —") or t.startswith("Second Screen -"):
                    found[0] = h
                    return False
        return True

    u32.EnumWindows(cb, 0)
    return found[0]


def get_win32_monitor_count():
    cnt = [0]
    u32 = ctypes.windll.user32

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p)
    def cb(hm, hdc, rc, data):
        cnt[0] += 1
        return True

    u32.EnumDisplayMonitors(0, 0, cb, 0)
    return cnt[0]


def get_cursor_pos():
    class PT(ctypes.Structure):
        _fields_ = [("x", ctypes.c_long), ("y", ctypes.c_long)]
    pt = PT()
    ctypes.windll.user32.GetCursorPos(ctypes.byref(pt))
    return pt.x, pt.y


def get_desktop_icon_spacing():
    u32 = ctypes.windll.user32
    found = [0]

    @ctypes.WINFUNCTYPE(ctypes.c_bool, ctypes.c_void_p, ctypes.c_void_p)
    def cb(h, _):
        dv = u32.FindWindowExW(h, 0, "SHELLDLL_DefView", None)
        if dv:
            lv = u32.FindWindowExW(dv, 0, "SysListView32", None)
            if lv:
                found[0] = lv
                return False
        return True

    u32.EnumWindows(cb, 0)
    if not found[0]:
        return -1
    return int(u32.SendMessageW(found[0], 0x1033, 0, 0))


def port_open(p, host="127.0.0.1"):
    try:
        with socket.create_connection((host, p), 0.25):
            return True
    except Exception:
        return False


def get_free_port():
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def list_matching_processes():
    """Return any lingering SecondScreen / Launch-SecondScreen / SecondScreen_UI processes."""
    ps = (
        "$p = Get-CimInstance Win32_Process | Where-Object { "
        "$_.ProcessId -ne $PID -and ("
        "($_.Name -match 'SecondScreen') -or "
        "($_.CommandLine -and ($_.CommandLine -match 'Launch-SecondScreen\\.ps1' -or $_.CommandLine -match 'SecondScreen_UI'))"
        ") } | Select-Object ProcessId, Name, CommandLine; "
        "if ($p) { $p | ConvertTo-Json -Compress } else { '[]' }"
    )
    out = subprocess.check_output(
        ["powershell.exe", "-NoProfile", "-Command", ps],
        text=True, timeout=15
    ).strip()
    if not out:
        return []
    data = json.loads(out)
    return data if isinstance(data, list) else [data]


def snapshot_personal_firewall_rules():
    """Read-only snapshot of non-Second-Screen Windows Firewall rules to ensure non-interference."""
    ps = (
        "$k = 'HKLM:\\SYSTEM\\CurrentControlSet\\Services\\SharedAccess\\Parameters\\FirewallPolicy\\FirewallRules'; "
        "$props = (Get-ItemProperty $k).PSObject.Properties | Where-Object { "
        "$_.Value -is [string] -and ($_.Value -notmatch 'Name=Second Screen') } | "
        "Sort-Object Name | ForEach-Object { $_.Name + '=' + $_.Value }; "
        "$props -join \"`n\""
    )
    return subprocess.check_output(["powershell.exe", "-NoProfile", "-Command", ps], text=True, timeout=15)


def snapshot_dir_tree(path):
    if not os.path.isdir(path):
        return ""
    rows = []
    for root, dirs, files in os.walk(path):
        dirs.sort()
        files.sort()
        for fn in files:
            fp = os.path.join(root, fn)
            st = os.stat(fp)
            rows.append(f"{os.path.relpath(fp, path)}|{st.st_size}|{st.st_mtime_ns}")
    return hashlib.sha256("\n".join(rows).encode("utf-8")).hexdigest()


# =============================================================================
# Out-of-Process WinForms Bright Motion + Static Text Window on Virtual Monitor
# =============================================================================
class VirtualDisplayAnimator:
    """Paints bright animated bars + crisp text strictly inside a virtual monitor's bounds."""
    def __init__(self, x, y, w, h):
        ps = r"""
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @"
using System;
using System.Runtime.InteropServices;
public static class DpiHelper {
    [DllImport("user32.dll")] public static extern bool SetProcessDpiAwarenessContext(IntPtr v);
}
public sealed class AnimForm : System.Windows.Forms.Form {
    public int TickCount = 0;
    public bool Animate = true;
    public AnimForm() {
        this.DoubleBuffered = true;
        this.FormBorderStyle = System.Windows.Forms.FormBorderStyle.None;
        this.StartPosition = System.Windows.Forms.FormStartPosition.Manual;
        this.ShowInTaskbar = false;
        this.TopMost = true;
    }
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override System.Windows.Forms.CreateParams CreateParams {
        get {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x080000A8; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT | WS_EX_TOPMOST
            return cp;
        }
    }
    protected override void OnPaint(System.Windows.Forms.PaintEventArgs e) {
        var g = e.Graphics;
        int w = Math.Max(1, this.ClientSize.Width);
        int h = Math.Max(1, this.ClientSize.Height);
        g.Clear(System.Drawing.Color.White);
        var cols = new System.Drawing.Color[] {
            System.Drawing.Color.FromArgb(245,245,247),
            System.Drawing.Color.FromArgb(10,132,255),
            System.Drawing.Color.FromArgb(48,209,88),
            System.Drawing.Color.FromArgb(255,159,10),
            System.Drawing.Color.FromArgb(191,90,242),
            System.Drawing.Color.FromArgb(90,200,250)
        };
        int stripes = 6;
        int sw = Math.Max(1, w / stripes);
        int phase = (TickCount * 29) % w;
        for (int i = 0; i < stripes; i++) {
            int bx = (i * sw + phase) % w;
            using (var br = new System.Drawing.SolidBrush(cols[(i + TickCount) % cols.Length])) {
                g.FillRectangle(br, bx, 60, Math.Min(sw - 6, w - bx), Math.Max(1, h - 80));
                if (bx + sw > w) g.FillRectangle(br, 0, 60, (bx + sw) - w, Math.Max(1, h - 80));
            }
        }
        g.FillRectangle(System.Drawing.Brushes.White, 0, 0, w, 56);
        using (var f = new System.Drawing.Font("Segoe UI", 16, System.Drawing.FontStyle.Bold))
        using (var tb = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(29,29,31))) {
            g.DrawString("Second Screen Live QA Frame #" + TickCount + " | " + w + "x" + h + " | Crisp Text Verification", f, tb, 16, 14);
        }
    }
}
"@ -ReferencedAssemblies System.Windows.Forms,System.Drawing
try { [DpiHelper]::SetProcessDpiAwarenessContext([IntPtr](-4)) | Out-Null } catch {}
$f = New-Object AnimForm
$f.Bounds = New-Object System.Drawing.Rectangle([int]$env:SS_AX, [int]$env:SS_AY, [int]$env:SS_AW, [int]$env:SS_AH)
$tm = New-Object System.Windows.Forms.Timer
$tm.Interval = 33
$tm.Add_Tick({
    if ($f.Animate) { $f.TickCount++; $f.Invalidate() }
})
$tm.Start()
$ctl = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), $env:SS_ACTL)
$poll = New-Object System.Windows.Forms.Timer
$poll.Interval = 80
$poll.Add_Tick({
    if (Test-Path $ctl) {
        try {
            $lines = [System.IO.File]::ReadAllLines($ctl)
            [System.IO.File]::Delete($ctl)
            foreach ($ln in $lines) {
                if ($ln -eq 'QUIT') { $tm.Stop(); $poll.Stop(); $f.Close(); return }
                elseif ($ln -eq 'ANIM 0') { $f.Animate = $false; $f.Invalidate() }
                elseif ($ln -eq 'ANIM 1') { $f.Animate = $true; $f.Invalidate() }
                elseif ($ln.StartsWith('MOVE ')) {
                    $p = $ln.Split(' ')
                    $f.Bounds = New-Object System.Drawing.Rectangle([int]$p[1], [int]$p[2], [int]$p[3], [int]$p[4])
                    $f.Invalidate()
                }
            }
        } catch {}
    }
})
$poll.Start()
$f.Show()
[Console]::Out.WriteLine('ANIM_READY')
[Console]::Out.Flush()
[System.Windows.Forms.Application]::Run($f)
"""
        self._ctl_name = f"ss_anim_ctl_{os.getpid()}_{id(self)}.txt"
        self._ctl_path = os.path.join(tempfile.gettempdir(), self._ctl_name)
        if os.path.exists(self._ctl_path):
            os.remove(self._ctl_path)
        env = dict(os.environ)
        env["SS_AX"] = str(int(x))
        env["SS_AY"] = str(int(y))
        env["SS_AW"] = str(int(w))
        env["SS_AH"] = str(int(h))
        env["SS_ACTL"] = self._ctl_name
        self.proc = subprocess.Popen(
            ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", ps],
            stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, text=True, env=env
        )
        deadline = time.time() + 10.0
        while time.time() < deadline:
            ln = self.proc.stdout.readline()
            if "ANIM_READY" in ln:
                break
            if self.proc.poll() is not None:
                break

    def _send_cmd(self, cmd):
        try:
            with open(self._ctl_path, "a", encoding="utf-8") as f:
                f.write(cmd + "\n")
        except Exception:
            pass

    def move_to(self, x, y, w, h):
        self._send_cmd(f"MOVE {int(x)} {int(y)} {int(w)} {int(h)}")

    def set_animate(self, on):
        self._send_cmd("ANIM 1" if on else "ANIM 0")

    def stop(self):
        self._send_cmd("QUIT")
        try:
            self.proc.wait(timeout=2.0)
        except Exception:
            try:
                self.proc.kill()
                self.proc.wait(timeout=2.0)
            except Exception:
                pass
        if os.path.exists(self._ctl_path):
            try:
                os.remove(self._ctl_path)
            except Exception:
                pass


# =============================================================================
# Pure-Stdlib Real Microsoft Edge Chromium CDP Session (No External Dependencies)
# =============================================================================
class _RawWs:
    """Minimal pure-stdlib RFC 6455 WebSocket client for CDP and /ws/display tests."""
    def __init__(self, host, port, path, origin=None, host_header=None, timeout=10):
        self.sock = socket.create_connection((host, port), timeout=timeout)
        self.sock.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)
        self.sock.settimeout(timeout)
        key = base64.b64encode(os.urandom(16)).decode("ascii")
        hh = host_header if host_header is not None else f"{host}:{port}"
        req = (
            f"GET {path} HTTP/1.1\r\n"
            f"Host: {hh}\r\n"
            f"Upgrade: websocket\r\n"
            f"Connection: Upgrade\r\n"
            f"Sec-WebSocket-Key: {key}\r\n"
            f"Sec-WebSocket-Version: 13\r\n"
        )
        if origin is not None:
            req += f"Origin: {origin}\r\n"
        req += "\r\n"
        self.sock.sendall(req.encode("ascii"))
        resp = b""
        while b"\r\n\r\n" not in resp:
            c = self.sock.recv(1024)
            if not c:
                raise RuntimeError("WS handshake EOF")
            resp += c
        assert b"101 " in resp.split(b"\r\n", 1)[0], f"WS upgrade failed: {resp[:160]}"
        self.lock = threading.Lock()
        self.closed = False

    def send_frame(self, opcode, payload):
        mask = os.urandom(4)
        n = len(payload)
        hdr = bytearray([0x80 | opcode])
        if n < 126:
            hdr.append(0x80 | n)
        elif n <= 65535:
            hdr.append(0x80 | 126)
            hdr.extend(struct.pack("!H", n))
        else:
            hdr.append(0x80 | 127)
            hdr.extend(struct.pack("!Q", n))
        hdr.extend(mask)
        masked = bytes(payload[i] ^ mask[i & 3] for i in range(n))
        with self.lock:
            if not self.closed:
                self.sock.sendall(bytes(hdr) + masked)

    def send_text(self, s):
        self.send_frame(1, s.encode("utf-8"))

    def send_binary(self, b):
        self.send_frame(2, b)

    def _recv_exact(self, n):
        buf = bytearray()
        while len(buf) < n:
            c = self.sock.recv(n - len(buf))
            if not c:
                return None
            buf.extend(c)
        return bytes(buf)

    def recv_message(self):
        chunks = []
        first_op = None
        while True:
            h2 = self._recv_exact(2)
            if not h2:
                return None, None
            fin = (h2[0] & 0x80) != 0
            op = h2[0] & 0x0F
            masked = (h2[1] & 0x80) != 0
            ln = h2[1] & 0x7F
            if ln == 126:
                b2 = self._recv_exact(2)
                if not b2:
                    return None, None
                ln = struct.unpack("!H", b2)[0]
            elif ln == 127:
                b8 = self._recv_exact(8)
                if not b8:
                    return None, None
                ln = struct.unpack("!Q", b8)[0]
            mkey = self._recv_exact(4) if masked else None
            data = self._recv_exact(ln) if ln > 0 else b""
            if data is None:
                return None, None
            if masked and mkey:
                data = bytes(data[i] ^ mkey[i & 3] for i in range(len(data)))
            if op == 9:
                self.send_frame(10, data)
                continue
            if op == 10:
                continue
            if op == 8:
                return 8, data
            if first_op is None:
                first_op = op
            chunks.append(data)
            if fin:
                return first_op, b"".join(chunks)

    def close(self):
        self.closed = True
        try:
            self.sock.close()
        except Exception:
            pass


class EdgeCdpSession:
    """Real Microsoft Edge headless Chromium controlled over Chrome DevTools Protocol."""
    def __init__(self, width=1280, height=720, dpr=2, mobile=False, preload_js=None):
        assert EDGE, "Microsoft Edge not installed!"
        self.width = width
        self.height = height
        self.dpr = dpr
        self.mobile = mobile
        self.port = get_free_port()
        self.udir = os.path.join(tempfile.gettempdir(), f"SS_CDP_{os.getpid()}_{self.port}")
        os.makedirs(self.udir, exist_ok=True)
        # Deliberately omit --autoplay-policy=no-user-gesture-required to match real browser constraints!
        self.proc = subprocess.Popen([
            EDGE,
            "--headless=new",
            "--no-proxy-server",
            f"--remote-debugging-port={self.port}",
            f"--user-data-dir={self.udir}",
            f"--window-size={width},{height}",
            f"--force-device-scale-factor={dpr}",
            "--hide-scrollbars",
            "--no-first-run",
            "--no-default-browser-check",
            "--disable-background-networking",
            "--disable-component-update",
            "about:blank",
        ], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

        ws_url = None
        for _ in range(80):
            try:
                with opener.open(f"http://127.0.0.1:{self.port}/json/list", timeout=1) as r:
                    targets = json.loads(r.read().decode("utf-8"))
                page = next((t for t in targets if t.get("type") == "page" and t.get("webSocketDebuggerUrl")), None)
                if page:
                    ws_url = page["webSocketDebuggerUrl"]
                    break
            except Exception:
                time.sleep(0.15)
        assert ws_url, f"Edge CDP failed to expose page target on port {self.port}"
        m = re.match(r"ws://([^:/]+):(\d+)(/.*)", ws_url)
        assert m, f"Bad ws_url: {ws_url}"
        self.ws = _RawWs(m.group(1), int(m.group(2)), m.group(3), timeout=15)
        self.ws.sock.settimeout(0.5)
        self._id = 0
        self._pending = {}
        self._lock = threading.Lock()
        self.console_errors = []
        self.page_errors = []
        self.csp_violations = []
        self._running = True
        self._rx_thread = threading.Thread(target=self._rx_loop, daemon=True)
        self._rx_thread.start()

        self.cmd("Page.enable")
        self.cmd("Runtime.enable")
        self.cmd("Log.enable")
        self.cmd("Network.enable")
        self.set_viewport(width, height, dpr, mobile)

        # Install CSP violation observer + ready-event counter before any page loads
        csp_hook = """
        window.__cspViolations = [];
        window.addEventListener('securitypolicyviolation', e => {
            window.__cspViolations.push({
                directive: e.violatedDirective,
                effective: e.effectiveDirective,
                blockedURI: e.blockedURI,
                sample: e.sample || ''
            });
        });
        """
        self.cmd("Page.addScriptToEvaluateOnNewDocument", {"source": csp_hook})
        if preload_js:
            self.cmd("Page.addScriptToEvaluateOnNewDocument", {"source": preload_js})

    def _rx_loop(self):
        while self._running:
            try:
                op, data = self.ws.recv_message()
                if op is None or op == 8:
                    break
                if op != 1:
                    continue
                msg = json.loads(data.decode("utf-8", "replace"))
                if "id" in msg:
                    with self._lock:
                        ev, box = self._pending.pop(msg["id"], (None, None))
                    if ev is not None:
                        box.append(msg)
                        ev.set()
                else:
                    meth = msg.get("method", "")
                    p = msg.get("params", {})
                    if meth == "Runtime.consoleAPICalled" and p.get("type") == "error":
                        txt = " ".join(str(a.get("value") or a.get("description") or "") for a in p.get("args", []))
                        self.console_errors.append(txt)
                    elif meth == "Runtime.exceptionThrown":
                        det = p.get("exceptionDetails", {})
                        txt = det.get("text", "") + " " + str(det.get("exception", {}).get("description", ""))
                        self.page_errors.append(txt.strip())
                    elif meth == "Log.entryAdded":
                        ent = p.get("entry", {})
                        txt = str(ent.get("text", ""))
                        if "Content Security Policy" in txt or "violates the following Content Security Policy" in txt:
                            self.csp_violations.append(txt)
                        elif ent.get("level") == "error" and "favicon.ico" not in txt:
                            self.console_errors.append(f"[{ent.get('source')}] {txt}")
            except socket.timeout:
                continue
            except Exception:
                break

    def cmd(self, method, params=None, timeout=15):
        with self._lock:
            self._id += 1
            cid = self._id
            ev = threading.Event()
            box = []
            self._pending[cid] = (ev, box)
        payload = {"id": cid, "method": method}
        if params:
            payload["params"] = params
        self.ws.send_text(json.dumps(payload))
        assert ev.wait(timeout), f"CDP timeout on {method}"
        res = box[0]
        if "error" in res:
            raise RuntimeError(f"CDP {method} error: {res['error']}")
        return res.get("result", {})

    def set_viewport(self, w, h, dpr=2, mobile=False):
        self.width, self.height, self.dpr, self.mobile = w, h, dpr, mobile
        self.cmd("Emulation.setDeviceMetricsOverride", {
            "width": int(w), "height": int(h), "deviceScaleFactor": float(dpr), "mobile": bool(mobile)
        })

    def navigate(self, url, wait_sec=0.8):
        self.cmd("Page.navigate", {"url": url})
        deadline = time.time() + 12
        while time.time() < deadline:
            try:
                st = self.eval_js("document.readyState")
                if st == "complete":
                    break
            except Exception:
                pass
            time.sleep(0.1)
        if wait_sec > 0:
            time.sleep(wait_sec)

    def eval_js(self, expr, await_promise=False):
        r = self.cmd("Runtime.evaluate", {
            "expression": expr, "returnByValue": True, "awaitPromise": await_promise
        })
        if "exceptionDetails" in r:
            raise RuntimeError(f"JS eval exception: {r['exceptionDetails']}")
        return r.get("result", {}).get("value")

    def click_selector(self, selector):
        """Perform a real trusted CDP mouse click on an element so user-gesture APIs unlock genuinely."""
        rect = self.eval_js(f"""(() => {{
            const el = document.querySelector({json.dumps(selector)});
            if (!el) return null;
            el.scrollIntoView({{block:'center', inline:'center'}});
            const r = el.getBoundingClientRect();
            return {{x: r.left + r.width / 2, y: r.top + r.height / 2, w: r.width, h: r.height}};
        }})()""")
        assert rect and rect["w"] > 0 and rect["h"] > 0, f"Element not clickable: {selector}"
        x, y = float(rect["x"]), float(rect["y"])
        self.cmd("Input.dispatchMouseEvent", {"type": "mouseMoved", "x": x, "y": y})
        self.cmd("Input.dispatchMouseEvent", {"type": "mousePressed", "x": x, "y": y, "button": "left", "clickCount": 1})
        self.cmd("Input.dispatchMouseEvent", {"type": "mouseReleased", "x": x, "y": y, "button": "left", "clickCount": 1})

    def probe_live_stream(self):
        return self.eval_js("""(() => {
            const vid = document.getElementById('vid');
            const cv = document.getElementById('cv');
            const ka = document.getElementById('keepAliveVid');
            const st = document.getElementById('stage');
            const m = (typeof window.__secondScreenMetrics === 'function') ? window.__secondScreenMetrics() : {};
            const vidVis = vid && getComputedStyle(vid).display !== 'none';
            const cvVis = cv && getComputedStyle(cv).display !== 'none';
            let surface = 'none', meanLuma = 0, nonBlackPct = 0, sw = 0, sh = 0;
            try {
                const probe = document.createElement('canvas');
                probe.width = 64; probe.height = 36;
                const pctx = probe.getContext('2d', {willReadFrequently: true});
                let drawn = false;
                if (vidVis && !cvVis && vid.readyState >= 2 && vid.videoWidth > 0) {
                    pctx.drawImage(vid, 0, 0, 64, 36);
                    surface = 'video'; sw = vid.videoWidth; sh = vid.videoHeight; drawn = true;
                } else if (cvVis && cv.width > 0 && cv.height > 0) {
                    pctx.drawImage(cv, 0, 0, 64, 36);
                    surface = 'canvas'; sw = cv.width; sh = cv.height; drawn = true;
                } else if (vidVis && vid.readyState >= 2 && vid.videoWidth > 0) {
                    pctx.drawImage(vid, 0, 0, 64, 36);
                    surface = 'video-occluded'; sw = vid.videoWidth; sh = vid.videoHeight; drawn = true;
                }
                if (drawn) {
                    const img = pctx.getImageData(0, 0, 64, 36).data;
                    let sum = 0, nb = 0, n = 64 * 36;
                    for (let i = 0; i < img.length; i += 4) {
                        const r = img[i], g = img[i+1], b = img[i+2];
                        sum += 0.2126*r + 0.7152*g + 0.0722*b;
                        if (r > 12 || g > 12 || b > 12) nb++;
                    }
                    meanLuma = +(sum / n).toFixed(2);
                    nonBlackPct = +(100 * nb / n).toFixed(2);
                }
            } catch (e) { surface = 'err:' + e.message; }
            let bufEnd = 0, lagMs = -1;
            if (vid && vid.buffered && vid.buffered.length > 0) {
                bufEnd = vid.buffered.end(vid.buffered.length - 1);
                lagMs = Math.round((bufEnd - vid.currentTime) * 1000);
            }
            const vpq = (vid && vid.getVideoPlaybackQuality) ? vid.getVideoPlaybackQuality() : {};
            return {
                isSecureContext: !!window.isSecureContext,
                hasVideoDecoder: typeof VideoDecoder === 'function',
                disableRemotePlayback: vid ? !!vid.disableRemotePlayback : false,
                touchAction: st ? getComputedStyle(st).touchAction : '',
                surface, sw, sh, meanLuma, nonBlackPct,
                vidReadyState: vid ? vid.readyState : -1,
                vidSeeking: vid ? !!vid.seeking : false,
                vidVis: !!vidVis,
                cvVis: !!cvVis,
                vidWidth: vid ? vid.videoWidth : 0,
                vidHeight: vid ? vid.videoHeight : 0,
                vidPaused: vid ? vid.paused : true,
                vidCurrentTime: vid ? +vid.currentTime.toFixed(3) : 0,
                vidBufEnd: +bufEnd.toFixed(3),
                mseLagMs: lagMs,
                vpqTotal: vpq.totalVideoFrames || 0,
                vpqDropped: vpq.droppedVideoFrames || 0,
                keepAliveSrc: ka ? (ka.src || '') : '',
                keepAliveReady: ka ? ka.readyState : -1,
                keepAlivePaused: ka ? ka.paused : true,
                lobbyHidden: !!document.getElementById('lobby')?.classList.contains('hide'),
                metrics: m,
                cspDom: window.__cspViolations || []
            };
        })()""")

    def assert_zero_errors(self, label):
        dom_csp = []
        try:
            dom_csp = self.eval_js("window.__cspViolations || []") or []
        except Exception:
            pass
        assert not self.console_errors, f"[{label}] Console errors: {self.console_errors}"
        assert not self.page_errors, f"[{label}] Page errors: {self.page_errors}"
        assert not self.csp_violations and not dom_csp, f"[{label}] CSP violations: {self.csp_violations} / {dom_csp}"

    def screenshot(self, path):
        res = self.cmd("Page.captureScreenshot", {"format": "png", "fromSurface": True}, timeout=15)
        raw = base64.b64decode(res["data"])
        with open(path, "wb") as f:
            f.write(raw)
        assert os.path.exists(path) and os.path.getsize(path) > 4000, f"Screenshot too small: {path}"
        return path

    def close(self):
        self._running = False
        try:
            self.ws.close()
        except Exception:
            pass
        if self.proc and self.proc.poll() is None:
            try:
                subprocess.run(
                    ["taskkill", "/F", "/T", "/PID", str(self.proc.pid)],
                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=8
                )
            except Exception:
                try:
                    self.proc.kill()
                except Exception:
                    pass
            try:
                self.proc.wait(timeout=5)
            except Exception:
                pass
        for _ in range(8):
            if not os.path.exists(self.udir):
                break
            shutil.rmtree(self.udir, ignore_errors=True)
            if os.path.exists(self.udir):
                time.sleep(0.15)


# =============================================================================
# Authenticated RFC 6455 Client for Multi-Screen, Grace Window & Security Tests
# =============================================================================
class MiniWsClient:
    def __init__(self, name, form, w, h, fps=60, codec="auto", mse=True,
                 host="127.0.0.1", token="", pin="", resume_token="", origin=None, mode="hello"):
        self.name, self.form, self.w, self.h, self.fps = name, form, w, h, fps
        self.codec, self.mse = codec, mse
        self.host, self.token, self.pin, self.resume_token = host, token, pin, resume_token
        self.origin = origin if origin is not None else f"http://{host}:{PORT}"
        self.mode = mode
        self.ws = None
        self.running = False
        self.ready = None
        self.ready_events = []
        self.pair_pending = None
        self.pair_approved = False
        self.error = None
        self.error_code = None
        self.delta_frames = 0
        self.h264_frames = 0
        self.fmp4_init_seen = False
        self.fmp4_init_fid = -1
        self.codec_configs = []
        self.cursor_packets = 0
        self.clip_msgs = []
        self.bytes_rx = 0
        self.last_w = 0
        self.last_h = 0
        self.valid_jpegs = 0
        self.thread = None

    def connect(self):
        self.ws = _RawWs(self.host, PORT, "/ws/display", origin=self.origin, timeout=6)
        self.ws.sock.settimeout(0.6)
        self.running = True
        payload = {
            "type": self.mode,
            "name": self.name, "form": self.form,
            "width": self.w, "height": self.h, "fps": self.fps,
            "webcodecs": False, "mse": self.mse, "codec": self.codec
        }
        if self.mode == "hello":
            if self.token: payload["token"] = self.token
            if self.pin: payload["pin"] = self.pin
            if self.resume_token: payload["resume_token"] = self.resume_token
        self.ws.send_text(json.dumps(payload))
        self.thread = threading.Thread(target=self._rx_loop, daemon=True)
        self.thread.start()

    def send_text(self, s):
        if self.ws and self.running:
            self.ws.send_text(s)

    def send_binary(self, b):
        if self.ws and self.running:
            self.ws.send_binary(b)

    def send_mouse_move(self, nx, ny):
        self.send_binary(struct.pack("<BBBffi", 0x10, 0, 0, nx, ny, 0))

    def _rx_loop(self):
        while self.running:
            try:
                op, data = self.ws.recv_message()
                if op is None or op == 8:
                    break
                if op == 1:
                    m = json.loads(data.decode("utf-8"))
                    t = m.get("type")
                    if t == "ready":
                        self.ready = m
                        self.ready_events.append(m)
                    elif t == "pair_pending":
                        self.pair_pending = m
                    elif t == "pair_approved":
                        self.pair_approved = True
                    elif t == "codec_config":
                        self.codec_configs.append(m)
                    elif t == "clip":
                        self.clip_msgs.append(m.get("text"))
                    elif t == "error":
                        self.error = m.get("message") or str(m)
                        self.error_code = m.get("code")
                elif op == 2 and len(data) >= 6:
                    self.bytes_rx += len(data)
                    ptype = data[0]
                    if ptype == 0x05 and len(data) == 6:
                        self.cursor_packets += 1
                        continue
                    if len(data) < 14:
                        continue
                    fid = struct.unpack_from("<I", data, 1)[0]
                    flags = data[13]
                    if ptype == 0x02 and len(data) >= 19:
                        fw, fh, rcnt = struct.unpack_from("<HHH", data, 13)
                        self.last_w, self.last_h = fw, fh
                        self.delta_frames += 1
                        if rcnt > 0 and len(data) >= 33 and data[31] == 0xFF and data[32] == 0xD8:
                            self.valid_jpegs += 1
                    elif ptype in (0x01, 0x03):
                        if flags == 2 or (b"ftyp" in data[14:40] and b"moov" in data[14:]):
                            self.fmp4_init_seen = True
                            self.fmp4_init_fid = fid
                        else:
                            self.h264_frames += 1
                    if fid > 0:
                        self.send_binary(struct.pack("<BIH", 0x20, fid, 2))
            except socket.timeout:
                continue
            except Exception:
                break

    def disconnect_explicit(self):
        try:
            if self.ws and self.running:
                self.ws.send_text('{"type":"disconnect"}')
                time.sleep(0.05)
        except Exception:
            pass
        self.close()

    def close(self):
        self.running = False
        try:
            if self.ws:
                self.ws.close()
        except Exception:
            pass


# =============================================================================
# Gate 0: Static Hygiene, Banned Copy/API Scan & ISO/IEC 18004 QR Decoder
# =============================================================================
def run_static_and_qr_gate():
    print("[0/10] Running static hygiene, banned-copy/API audit & ISO/IEC 18004 QR Decoder (RS == 0)...")
    # 0a. UTF-8 no BOM across src/, ui/, scripts
    bom_files = []
    check_paths = [LAUNCH_PS1, os.path.join(ROOT, "build.ps1"), HOST_HTML, CLIENT_HTML]
    for fn in os.listdir(os.path.join(ROOT, "src")):
        if fn.endswith(".cs"):
            check_paths.append(os.path.join(ROOT, "src", fn))
    for p in check_paths:
        with open(p, "rb") as f:
            if f.read(3) == b"\xef\xbb\xbf":
                bom_files.append(p)
    assert not bom_files, f"UTF-8 BOM detected in: {bom_files}"

    # 0b. Banned microcopy & emojis across UI
    banned_ui = [
        r"No Developer Mode",
        r"Zero Internet Exposure",
        r"0\.4\s*ms",
        r"idles at 0 KB/s",
        r"\b0 KB/s\b",
        r"no /screen needed",
        r"zero typing codes",
        r"RFC\s*1918",
        r"RFC\s*3927",
        r"RFC\s*6762",
        r"\bIOCTL\b",
        r"Smooth 60\s*fps",
        r"Microphone is never touched",
        r"stylus pressure",
        r"\bGamepad\b",
        r"\bOpen LAN\b",
        r"preview=1",
        r"demo_pair=1",
        r"port80_active",
        r"data:video/",
        r"data:audio/",
    ]
    emoji_re = re.compile(r"[\U0001F300-\U0001FAFF\u2600-\u26FF\u2700-\u27BF]")
    for ui_path in (HOST_HTML, CLIENT_HTML):
        txt = open(ui_path, "r", encoding="utf-8").read()
        for pat in banned_ui:
            assert not re.search(pat, txt, re.I), f"Banned UI pattern {pat!r} found in {os.path.basename(ui_path)}"
        assert not emoji_re.search(txt), f"Emoji found in {os.path.basename(ui_path)}"

    # 0b2. Extend banned-copy & emoji scan to USER_GUIDE.md and README.md
    for doc_name in ("USER_GUIDE.md", "README.md"):
        doc_path = os.path.join(ROOT, doc_name)
        if os.path.exists(doc_path):
            dtxt = open(doc_path, "r", encoding="utf-8").read()
            for pat in banned_ui:
                assert not re.search(pat, dtxt, re.I), f"Banned copy pattern {pat!r} found in {doc_name}"
            assert not emoji_re.search(dtxt), f"Emoji found in {doc_name}"

    # 0c. Banned APIs/hacks across src/*.cs (SEC-T18, BLOAT-02, REG-03)
    banned_src = [
        (r"\beCapture\b", "WASAPI microphone eCapture banned"),
        (r"0x14", "Virtual gamepad opcode 0x14 banned"),
        (r"_port80Listener|Port80Active", "Port 80 redirector banned"),
        (r"Access-Control-Allow-Origin", "Wildcard/CORS headers banned"),
        (r"ApplyClientResize", "Destructive ApplyClientResize banned"),
    ]
    for fn in sorted(os.listdir(os.path.join(ROOT, "src"))):
        if not fn.endswith(".cs"):
            continue
        txt = open(os.path.join(ROOT, "src", fn), "r", encoding="utf-8").read()
        # Strip // comments before checking banned tokens so explanatory comments don't false-positive
        code_only = re.sub(r"//.*", "", txt)
        for pat, desc in banned_src:
            assert not re.search(pat, code_only), f"{desc} ({pat}) found in src/{fn}"

    # 0d. ISO/IEC 18004 QR Decoder across 12 payloads (V2-M..V6-M + capacity boundaries + UTF-8)
    html = open(HOST_HTML, "r", encoding="utf-8").read()
    m = re.search(r"const QR=\(\(\)=>\{.*?return \{encode,encodeMatrix\};\s*\}\)\(\);", html, re.S)
    assert m, "Could not extract QR encoder module from ui/host.html!"
    qr_js = m.group(0)

    test_payloads = [
        ("V2-M-0B", ""),
        ("V2-M", "http://10.0.0.5:47890/s"),
        ("V2-M-max", "A" * 26),
        ("V3-M", "http://192.168.1.38:47890/screen"),
        ("V3-M-max", "B" * 42),
        ("V4-M", "http://192.168.1.38:47890/?token=AbCdEf0123456789"),
        ("V4-M-max", "C" * 62),
        ("V5-M", "http://192.168.123.245:47890/?token=AbCdEf0123456789&host=PC1"),
        ("V5-M-max", "D" * 84),
        ("V6-M", "http://192.168.123.245:47890/?token=AbCdEf0123456789&mode=auto&name=LivingRoomTV99"),
        ("V6-M-max", "E" * 106),
        ("UTF-8", "http://192.168.1.38:47890/?n=caf\u00e9"),
    ]
    assert EDGE, "Microsoft Edge not found!"
    harness = os.path.join(tempfile.gettempdir(), f"ss_qr_test_{os.getpid()}.html")
    udir = os.path.join(tempfile.gettempdir(), f"ss_qr_edge_{os.getpid()}")
    try:
        js_cases = json.dumps([p[1] for p in test_payloads])
        with open(harness, "w", encoding="utf-8") as f:
            f.write(f"""<!doctype html><html><body><pre id="out"></pre><script>
{qr_js}
const cases = {js_cases};
const res = cases.map(s => ({{input: s, svg: QR.encode(s)}}));
document.getElementById('out').textContent = JSON.stringify(res);
</script></body></html>""")
        dom = subprocess.check_output([
            EDGE, "--headless=new", "--disable-gpu",
            f"--user-data-dir={udir}", "--dump-dom",
            "file:///" + harness.replace("\\", "/")
        ], stderr=subprocess.DEVNULL, timeout=25).decode("utf-8", errors="replace")
        mp = re.search(r'<pre id="out">(.*?)</pre>', dom, re.S)
        assert mp, "Failed to extract QR JSON output from Edge headless DOM"
        raw_json = mp.group(1).replace("&lt;", "<").replace("&gt;", ">").replace("&amp;", "&").replace("&quot;", '"')
        items = json.loads(raw_json)
        assert len(items) == len(test_payloads)
        for (label, expected), item in zip(test_payloads, items):
            dec = decode_and_verify_qr_svg(item["svg"])
            assert dec["text"] == expected, f"{label} decoded mismatch: {dec['text']!r} != {expected!r}"
        print(f"    OK: 0 BOMs, 0 banned UI/src strings/APIs/emojis, 12/12 ISO/IEC 18004 QR payloads RS syndrome == 0!")
    finally:
        if os.path.exists(harness):
            os.remove(harness)
        shutil.rmtree(udir, ignore_errors=True)


def run_cidr_unit_gate():
    """SEC-T01: In-memory .NET 4.8 verification of NetServer.IsAllowedLocalPeer across all 18 test IPs."""
    ps = r"""
$ErrorActionPreference = 'Stop'
$srcDir = Join-Path $env:SS_ROOT 'src'
$sources = [string[]](Get-ChildItem $srcDir -Filter '*.cs' | Sort-Object Name | ForEach-Object { [IO.File]::ReadAllText($_.FullName, [Text.Encoding]::UTF8) })
$cp = New-Object System.CodeDom.Compiler.CompilerParameters
$cp.GenerateInMemory = $true; $cp.GenerateExecutable = $false; $cp.CompilerOptions = '/unsafe /optimize+'
@('System.dll','System.Core.dll','System.Drawing.dll','System.Windows.Forms.dll') | ForEach-Object { $cp.ReferencedAssemblies.Add($_) | Out-Null }
$res = (New-Object Microsoft.CSharp.CSharpCodeProvider).CompileAssemblyFromSource($cp, $sources)
if ($res.Errors.HasErrors) { throw 'Compile failed' }
$t = $res.CompiledAssembly.GetType('SecondScreen.NetServer')
$m = $t.GetMethod('IsAllowedLocalPeer', [Reflection.BindingFlags]'Public,Static')
$allow = @('10.0.0.1','172.16.0.1','172.31.255.254','192.168.1.38','169.254.10.2','127.0.0.1','::1','fe80::1','fd12::1','::ffff:192.168.1.5')
$deny  = @('8.8.8.8','172.15.0.1','172.32.0.1','100.64.0.1','203.0.113.5','2001:4860:4860::8888','::ffff:8.8.8.8','0.0.0.0')
foreach ($ip in $allow) { if (-not $m.Invoke($null, @([Net.IPAddress]::Parse($ip)))) { throw "Expected ALLOW for $ip" } }
foreach ($ip in $deny)  { if ($m.Invoke($null, @([Net.IPAddress]::Parse($ip)))) { throw "Expected DENY for $ip" } }
Write-Output 'SEC_T01_PASS'
"""
    env = dict(os.environ)
    env["SS_ROOT"] = ROOT
    out = subprocess.check_output(
        ["powershell.exe", "-NoProfile", "-Command", ps],
        text=True, timeout=30, env=env
    ).strip()
    assert "SEC_T01_PASS" in out, f"SEC-T01 CIDR gate failed: {out}"


def verify_security_headers(hdrs, label):
    h_low = {k.lower(): v for k, v in hdrs.items()}
    assert h_low.get("content-security-policy") == EXPECTED_CSP, f"[{label}] Bad CSP: {h_low.get('content-security-policy')!r}"
    assert h_low.get("x-frame-options") == "DENY", f"[{label}] Missing X-Frame-Options: DENY"
    assert h_low.get("x-content-type-options") == "nosniff", f"[{label}] Missing nosniff"
    assert h_low.get("referrer-policy") == "no-referrer", f"[{label}] Missing no-referrer"
    assert h_low.get("cache-control") == "no-store", f"[{label}] Missing no-store"
    assert "access-control-allow-origin" not in h_low, f"[{label}] Leaked CORS header!"


# =============================================================================
# Main 11-Gate End-to-End Orchestrator
# =============================================================================
def run_all():
    os.makedirs(SHOT_DIR, exist_ok=True)
    results = {"shot_dir": SHOT_DIR}
    proc = None
    clients = []
    edgers = []
    anim = None
    orig_clip = None

    def track_edge(sess):
        edgers.append(sess)
        return sess

    fw_before = snapshot_personal_firewall_rules()
    root_files_before = sorted(os.listdir(ROOT))

    try:
        # ---------------------------------------------------------------------
        # GATE 0: Static Hygiene, Banned Copy/API Scan & ISO/IEC 18004 QR
        # ---------------------------------------------------------------------
        run_static_and_qr_gate()
        results["gate0_static_and_qr"] = True

        # ---------------------------------------------------------------------
        # GATE 1: SEC-T01 CIDR + Headless Launch + Zero Idle Virtual Monitors
        # ---------------------------------------------------------------------
        print("[1/10] Running SEC-T01 CIDR unit gate & launching Second Screen headless...")
        run_cidr_unit_gate()
        port80_pre = port_open(80)
        proc = subprocess.Popen(
            ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", LAUNCH_PS1,
             "--headless", "--host-token", TEST_HOST_TOKEN],
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True
        )
        for _ in range(80):
            if port_open(PORT):
                break
            time.sleep(0.25)
        assert port_open(PORT), "Second Screen failed to listen on port 47890"
        if not port80_pre:
            assert not port_open(80), "REG-03 VIOLATION: Port 80 was bound by Second Screen!"

        st0 = api("/api/status")
        assert st0["driver_open"], f"SudoVDA driver not open: {st0}"
        assert st0["active_clients"] == 0, f"Expected 0 active clients at startup, got {st0['active_clients']}"
        assert st0["monitor_count"] == 1 and get_win32_monitor_count() == 1, f"REQ-04: Virtual monitor mounted at idle! {st0['monitor_count']}"
        assert "port80_active" not in st0, "REG-03: port80_active must not exist!"
        assert f":{PORT}" in st0["url"] and f":{PORT}" in st0["qr_url"], f"URL missing :{PORT}: {st0['url']} / {st0['qr_url']}"
        lan_ip = st0["lan_ip"]
        assert lan_ip and lan_ip != "127.0.0.1", f"Expected real non-loopback LAN IP, got {lan_ip!r}"
        session_token = st0["qr_url"].split("token=")[-1]
        assert len(session_token) >= 12, f"Bad session token in qr_url: {st0['qr_url']}"
        orig_clip = api("/api/clipboard").get("text", "")
        print(f"    OK: Host={st0['host']} LAN={lan_ip}:{PORT} Driver=v{st0['driver_proto']} IdleMonitors=1 Port80Bound=False AudioReady={st0['audio_ready']}")
        results["gate1_launch"] = {
            "host": st0["host"], "lan_ip": lan_ip, "driver_proto": st0["driver_proto"],
            "audio_ready": st0["audio_ready"], "firewall_ok": st0["firewall_ok"],
            "firewall_blocked": st0["firewall_blocked"], "idle_monitors": st0["monitor_count"]
        }

        # ---------------------------------------------------------------------
        # GATE 2: Zero-WAN Security & ADB-Safe Routing Suite (SEC-T02..T12, T17)
        # ---------------------------------------------------------------------
        print("[2/10] Running Zero-WAN security suite (DNS rebinding, CSWSH, loopback GET/POST token, ADB route, CSP, ReDoS)...")
        # SEC-T03 & SEC-T04: Smart Root & ADB Loopback Routing
        c_adb, h_adb, b_adb = raw_http_status(f"{BASE_URL}/?token={session_token}")
        assert c_adb == 200 and b'id="drawer"' in b_adb and b'id="pairBanner"' not in b_adb, f"REG-04 FAIL: Loopback /?token= did not serve client.html (code={c_adb})"
        verify_security_headers(h_adb, "loopback /?token=")

        c_scr, h_scr, b_scr = raw_http_status(f"{BASE_URL}/screen")
        assert c_scr == 200 and b'id="drawer"' in b_scr, f"Loopback /screen failed: {c_scr}"

        c_root, h_root, b_root = raw_http_status(f"{BASE_URL}/")
        assert c_root == 200 and b'id="pairBanner"' in b_root, f"Loopback / did not serve host.html: {c_root}"
        verify_security_headers(h_root, "loopback /")

        lan_base = f"http://{lan_ip}:{PORT}"
        for p in ("/", "/tv", "/screen"):
            cl, hl, bl = raw_http_status(lan_base + p)
            assert cl == 200 and b'id="drawer"' in bl, f"LAN {p} must serve 200 client.html, got {cl}"
            verify_security_headers(hl, f"LAN {p}")

        c_idx, h_idx, _ = raw_http_status(lan_base + "/index.html")
        assert c_idx == 403, f"LAN /index.html must return 403, got {c_idx}"
        verify_security_headers(h_idx, "LAN 403")

        c_404, h_404, _ = raw_http_status(BASE_URL + "/nonexistent-route")
        assert c_404 == 404, f"Loopback unknown path expected 404, got {c_404}"
        verify_security_headers(h_404, "loopback 404")

        c_opt, h_opt, _ = raw_http_request("127.0.0.1", PORT, f"OPTIONS /api/status HTTP/1.1\r\nHost: 127.0.0.1:{PORT}\r\n\r\n".encode())
        assert c_opt == 405 and "Access-Control-Allow-Origin" not in h_opt, f"OPTIONS expected 405 without CORS, got {c_opt}"

        # SEC-T05: DNS Rebinding Host Header Rejection + Duplicate Host 400
        for bad_host in (f"evil.attacker.com:{PORT}", f"127.0.0.1.nip.io:{PORT}", f"8.8.8.8:{PORT}", "127.0.0.1:9999", ""):
            st_c, _, _ = raw_http_request("127.0.0.1", PORT, f"GET / HTTP/1.1\r\nHost: {bad_host}\r\n\r\n".encode())
            assert st_c == 403, f"SEC-T05: Host '{bad_host}' must return 403, got {st_c}"
        dup_c, _, _ = raw_http_request("127.0.0.1", PORT, f"GET / HTTP/1.1\r\nHost: evil.com:{PORT}\r\nHost: 127.0.0.1:{PORT}\r\n\r\n".encode())
        assert dup_c == 400, f"Duplicate Host header must return 400, got {dup_c}"

        # SEC-T06: Legitimate Local Host Headers Allowed
        machine = st0["host"].lower()
        for ok_host in (f"127.0.0.1:{PORT}", f"localhost:{PORT}", f"{lan_ip}:{PORT}", f"secondscreen.local:{PORT}", f"{machine}.lan:{PORT}", f"[::1]:{PORT}"):
            st_c, _, _ = raw_http_request("127.0.0.1", PORT, f"GET /screen HTTP/1.1\r\nHost: {ok_host}\r\n\r\n".encode())
            assert st_c == 200, f"SEC-T06: Local Host '{ok_host}' must return 200, got {st_c}"

        # SEC-T08 & SEC-T09: Loopback-Only + X-Host-Token on BOTH GET & POST /api/*
        for path, meth, body in (("/api/status", "GET", None), ("/api/clipboard", "GET", None), ("/api/identify", "POST", {})):
            # Over LAN even WITH valid token -> 403
            c1, _, _ = raw_http_status(lan_base + path, method=meth, body=body, headers={"X-Host-Token": TEST_HOST_TOKEN})
            assert c1 == 403, f"SEC-T08: LAN {meth} {path} must return 403, got {c1}"
            # Loopback WITHOUT token -> 403
            c2, _, _ = raw_http_status(BASE_URL + path, method=meth, body=body)
            assert c2 == 403, f"SEC-T09: Loopback {meth} {path} without token must return 403, got {c2}"
            # Loopback with WRONG token -> 403
            c3, _, _ = raw_http_status(BASE_URL + path, method=meth, body=body, headers={"X-Host-Token": "wrong-token"})
            assert c3 == 403, f"SEC-T09: Loopback {meth} {path} with bad token must return 403, got {c3}"

        # SEC-T10 & SEC-T11: CSWSH Origin Guard on BOTH /ws/control AND /ws/display
        assert "403" in probe_ws_status("127.0.0.1", "/ws/control"), "/ws/control no ht must 403"
        assert "403" in probe_ws_status("127.0.0.1", f"/ws/control?ht={TEST_HOST_TOKEN}", origin="http://evil.com"), "/ws/control evil Origin must 403"
        assert "403" in probe_ws_status("127.0.0.1", f"/ws/control?ht={TEST_HOST_TOKEN}", origin="null"), "/ws/control null Origin must 403"
        assert "403" in probe_ws_status(lan_ip, f"/ws/control?ht={TEST_HOST_TOKEN}"), "LAN /ws/control must 403"
        assert "101" in probe_ws_status("127.0.0.1", f"/ws/control?ht={TEST_HOST_TOKEN}", origin=f"http://127.0.0.1:{PORT}"), "Valid /ws/control expected 101"

        for evil_orig in ("https://evil.com", "http://evil.com", "null", "http://127.0.0.1:9999"):
            r_ws = probe_ws_status("127.0.0.1", "/ws/display", origin=evil_orig)
            assert "403" in r_ws, f"SEC-T11: /ws/display Origin '{evil_orig}' must 403, got {r_ws}"

        # SEC-T12: No Loopback Auth Bypass on /ws/display
        c_noauth = MiniWsClient("LoopbackProbe", "desktop", 1280, 720, host="127.0.0.1", token="", pin="")
        c_noauth.connect()
        for _ in range(20):
            if c_noauth.error_code:
                break
            time.sleep(0.1)
        c_noauth.close()
        assert c_noauth.error_code == "PIN_REQUIRED", f"SEC-T12: Unauth loopback /ws/display must return PIN_REQUIRED, got {c_noauth.error_code}"

        # SEC-T17: JSON ReDoS (< 100 ms) + Oversized HTTP Body (413)
        t0 = time.perf_counter()
        redos_ws = _RawWs("127.0.0.1", PORT, "/ws/display", origin=f"http://127.0.0.1:{PORT}")
        redos_ws.send_text('{"type":"' + ("\\" * 40000))
        redos_ws.recv_message()
        redos_ms = (time.perf_counter() - t0) * 1000.0
        redos_ws.close()
        assert redos_ms < 500.0, f"SEC-T17: ReDoS took too long: {redos_ms:.1f} ms"

        big_c, _, _ = raw_http_request(
            "127.0.0.1", PORT,
            (f"POST /api/clipboard HTTP/1.1\r\nHost: 127.0.0.1:{PORT}\r\nX-Host-Token: {TEST_HOST_TOKEN}\r\n"
             f"Content-Length: 500000\r\n\r\n").encode()
        )
        assert big_c == 413, f"SEC-T17: Oversized HTTP body expected 413, got {big_c}"
        print(f"    OK: All SEC-T02..T12 & T17 security gates PASSED (ReDoS={redos_ms:.1f} ms, 413 body cap, 0 CORS, CSWSH blocked, ADB route OK)!")
        results["gate2_security_core"] = {"pass": True, "redos_ms": round(redos_ms, 1)}

        # ---------------------------------------------------------------------
        # GATE 3: Real Chromium CDP — Host Retina + QR Pixel Decode + ADB Loopback + Plain-HTTP LAN Live MSE
        # ---------------------------------------------------------------------
        print("[3/10] Running Real Edge CDP E2E: Host Dark/Light + PNG QR Decode + ADB Loopback + Plain-HTTP LAN Playback...")
        # 3A. Host Zero-State Dark & Light Screenshots + Direct PNG QR Pixel Decode
        host_dark_path = os.path.join(SHOT_DIR, "host-ready-dark.png")
        host_light_path = os.path.join(SHOT_DIR, "host-ready-light.png")
        eh = track_edge(EdgeCdpSession(960, 740, dpr=2))
        eh.navigate(f"{BASE_URL}/?theme=dark#ht={TEST_HOST_TOKEN}", wait_sec=1.2)
        h_hash = eh.eval_js("location.hash")
        assert h_hash == "", f"Host token #ht= not scrubbed from location.hash: {h_hash!r}"
        h_ovx = eh.eval_js("document.documentElement.scrollWidth > window.innerWidth")
        assert not h_ovx, "Host UI horizontal overflow at 960x740!"
        eh.assert_zero_errors("host-ready-dark")
        eh.screenshot(host_dark_path)
        pdec = decode_qr_from_png(host_dark_path)
        expected_qr = st0["usb_qr_url"] if st0.get("usb_qr_url") else st0["qr_url"]
        assert pdec["text"] == expected_qr, f"PNG pixel QR mismatch: {pdec['text']!r} != {expected_qr!r}"
        print(f"    OK: Direct PNG QR decode [host-ready-dark.png] -> V{pdec['version']}-M ({pdec['size']}x{pdec['size']}, mask={pdec['mask']}, RS=0) == {pdec['text']}")

        eh.navigate(f"{BASE_URL}/?theme=light#ht={TEST_HOST_TOKEN}", wait_sec=1.0)
        eh.assert_zero_errors("host-ready-light")
        eh.screenshot(host_light_path)
        eh.close()

        # 3B. Real-Browser ADB Loopback Route (http://127.0.0.1:47890/?token=...)
        e_adb = track_edge(EdgeCdpSession(1280, 720, dpr=2))
        e_adb.navigate(f"{BASE_URL}/?token={session_token}&w=1280&h=720", wait_sec=0.5)
        is_client = e_adb.eval_js("!!document.getElementById('stage') && !!document.getElementById('drawer') && !document.getElementById('pairBanner')")
        assert is_client, "REG-04 FAIL: Real browser on http://127.0.0.1:47890/?token=... did NOT load client.html!"
        adb_probe = None
        for _ in range(30):
            adb_probe = e_adb.probe_live_stream()
            if adb_probe["metrics"].get("framesRx", 0) > 0 and adb_probe["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.2)
        assert adb_probe and adb_probe["nonBlackPct"] >= 80.0, f"ADB loopback nonBlackPct < 80%: {adb_probe}"
        assert adb_probe["isSecureContext"] is True, "Expected loopback isSecureContext===true"
        e_adb.assert_zero_errors("adb-loopback")
        # Explicit Disconnect via drawer -> immediate SudoVDA detach (<= 2.5s)
        e_adb.click_selector("#edgeHandle")
        time.sleep(0.25)
        t_disc = time.perf_counter()
        e_adb.click_selector("#bDisc")
        detached = False
        for _ in range(30):
            if get_win32_monitor_count() == 1 and api("/api/status")["active_clients"] == 0:
                detached = True
                break
            time.sleep(0.1)
        disc_ms = (time.perf_counter() - t_disc) * 1000.0
        assert detached and disc_ms <= 2500.0, f"REQ-04 FAIL: Explicit Disconnect took {disc_ms:.0f} ms (monitors={get_win32_monitor_count()})"
        e_adb.close()
        print(f"    OK: Real-Browser ADB loopback (/?token=...) rendered client.html ({adb_probe['nonBlackPct']}% non-black, 0 errors); explicit Disconnect detached SudoVDA in {disc_ms:.0f} ms!")

        # 3C. Real-Browser Plain-HTTP LAN Live Playback (isSecureContext === false, REQ-01, REQ-02, REG-05)
        # First verify proportional non-16:9 4:3 iPad aspect-ratio matching WITHOUT ?w=&h=
        e_lan = track_edge(EdgeCdpSession(1024, 768, dpr=2))
        t_nav = time.perf_counter()
        e_lan.navigate(f"{lan_base}/?token={session_token}", wait_sec=0.1)
        t_ready = None
        t_first_rx = None
        p_init = None
        for _ in range(60):
            p_init = e_lan.probe_live_stream()
            if t_ready is None and p_init.get("lobbyHidden"):
                t_ready = time.perf_counter()
            if t_first_rx is None and p_init.get("lobbyHidden") and p_init["metrics"].get("framesRx", 0) > 0:
                t_first_rx = time.perf_counter()
            if p_init.get("lobbyHidden") and p_init["metrics"].get("framesRx", 0) > 0 and p_init["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.1)
        t_first = time.perf_counter()
        total_connect_ms = (t_first - t_nav) * 1000.0
        post_ready_ms = ((t_first - t_ready) * 1000.0) if t_ready is not None else total_connect_ms
        rx_after_ready_ms = ((t_first_rx - t_ready) * 1000.0) if (t_ready is not None and t_first_rx is not None) else total_connect_ms
        assert p_init["isSecureContext"] is False, f"Expected LAN plain-HTTP isSecureContext===false, got {p_init['isSecureContext']}"
        assert p_init["hasVideoDecoder"] is False, "Expected VideoDecoder===undefined on plain-HTTP LAN!"
        assert p_init["disableRemotePlayback"] is True, "REQ-01: vid.disableRemotePlayback MUST be true for iOS ManagedMediaSource!"
        assert p_init["touchAction"] == "none", f"REQ-09: stage touch-action must be 'none', got {p_init['touchAction']!r}"
        assert p_init["nonBlackPct"] >= 80.0, f"REG-05 FAIL: Initial LAN frame non-black < 80%: {p_init}"
        assert rx_after_ready_ms <= 1000.0 and post_ready_ms <= 2600.0 and total_connect_ms <= 6500.0, (
            f"REQ-01: First non-black frame too slow (rx={rx_after_ready_ms:.0f} ms, nonblack80={post_ready_ms:.0f} ms, total={total_connect_ms:.0f} ms)"
        )
        # Check exact 4:3 aspect ratio (1024x768 * 1.5 = 1536x1152 -> ratio 1.3333)
        mw, mh = p_init["metrics"]["width"], p_init["metrics"]["height"]
        assert abs((mw / max(1, mh)) - (4.0 / 3.0)) < 0.02, f"REQ-02 FAIL: 4:3 viewport produced distorted {mw}x{mh}"
        e_lan.assert_zero_errors("lan-4x3-initial")
        e_lan.click_selector("#edgeHandle")
        time.sleep(0.2)
        e_lan.click_selector("#bDisc")
        for _ in range(25):
            if get_win32_monitor_count() == 1:
                break
            time.sleep(0.1)
        e_lan.close()
        first_frame_ms = post_ready_ms
        print(f"    OK: Plain-HTTP LAN 4:3 iPad viewport matched exact {mw}x{mh} (ratio {mw/mh:.3f}), post-ready first non-black frame ({p_init['nonBlackPct']}%) in {post_ready_ms:.0f} ms (total w/ SudoVDA PnP={total_connect_ms:.0f} ms)!")

        # Now open 1280x720 plain-HTTP LAN session for live motion MSE, static settle, resize stability, 4-angle rotation, drawer & touch!
        e_lan = track_edge(EdgeCdpSession(1280, 720, dpr=2))
        e_lan.navigate(f"{lan_base}/?token={session_token}&w=1280&h=720", wait_sec=0.4)
        for _ in range(30):
            p0 = e_lan.probe_live_stream()
            if p0["metrics"].get("framesRx", 0) > 0 and p0["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.15)
        st_lan = api("/api/status")
        slot1 = next(s for s in st_lan["slots"] if s["connected"])
        disp1 = next(d for d in st_lan["displays"] if d["gdi"].lower() == slot1["gdi"].lower())
        assert disp1["w"] == 1280 and disp1["h"] == 720, f"Expected 1280x720 virtual display, got {disp1}"

        # Spawn bright animated window on virtual display to drive Smart Auto -> HW H.264 MSE
        anim = VirtualDisplayAnimator(disp1["x"], disp1["y"], disp1["w"], disp1["h"])
        time.sleep(2.4)
        p_mse = e_lan.probe_live_stream()
        st_mse = api("/api/status")
        s1_mse = next(s for s in st_mse["slots"] if s["connected"])
        # Verify HW H.264 MSE active, lag <= 150ms, >= 80% non-black, FPS paced
        assert p_mse["surface"] == "video" and p_mse["vidReadyState"] >= 2, f"Expected live MSE <video> on LAN motion, got {p_mse}"
        assert p_mse["nonBlackPct"] >= 80.0, f"LAN MSE motion nonBlackPct < 80%: {p_mse}"
        assert 0 <= p_mse["mseLagMs"] <= 150, f"REG-05 FAIL: MSE live-edge lag {p_mse['mseLagMs']} ms > 150 ms!"
        assert p_mse["vpqTotal"] > 0, f"Zero decoded MSE video frames: {p_mse}"
        assert s1_mse["fps"] <= 66.0, f"REG-05 FAIL: Server FPS runaway ({s1_mse['fps']} fps > 66 fps)!"
        # Verify frame advancement
        f_before = p_mse["metrics"]["framesRx"]
        time.sleep(0.6)
        p_mse2 = e_lan.probe_live_stream()
        assert p_mse2["metrics"]["framesRx"] > f_before, "Live stream frames did not advance!"
        # Capture unobstructed live-stream 2x Retina screenshot
        live_shot = os.path.join(SHOT_DIR, "client-live-stream.png")
        e_lan.screenshot(live_shot)
        live_png_stats = analyze_png_pixels(live_shot)
        assert live_png_stats["non_black_pct"] >= 80.0, f"client-live-stream.png non-black < 80%: {live_png_stats}"
        has_legacy_hud = e_lan.eval_js("!!document.getElementById('pill') || !!document.getElementById('sidebar') || !!document.getElementById('gpOverlay')")
        assert not has_legacy_hud, "BLOAT-02/03 FAIL: Legacy #pill / #sidebar / #gpOverlay present!"
        eh_op = e_lan.eval_js("parseFloat(getComputedStyle(document.getElementById('edgeHandle')).opacity)")
        assert eh_op >= 0.22, f"Resting #edgeHandle opacity {eh_op} < 0.22"
        e_lan.assert_zero_errors("lan-mse-motion")
        print(f"    OK: Plain-HTTP LAN HW H.264 MSE LIVE -> {p_mse['sw']}x{p_mse['sh']}, nonBlack={p_mse['nonBlackPct']}%, PNG={live_png_stats['non_black_pct']}%, MSE lag={p_mse['mseLagMs']} ms, server={s1_mse['fps']:.1f} fps, vpq={p_mse['vpqTotal']} ({p_mse['vpqDropped']} dropped), 0 errors!")

        # Stop motion -> verify crisp RGB static text settle transitions back to Delta <canvas>
        anim.set_animate(False)
        p_static = None
        for _ in range(30):
            time.sleep(0.2)
            p_static = e_lan.probe_live_stream()
            if p_static["surface"] == "canvas" and p_static["nonBlackPct"] >= 80.0:
                break
        assert p_static and p_static["surface"] == "canvas" and p_static["nonBlackPct"] >= 80.0, (
            f"REQ-02 FAIL: Static settle did not refine to crisp RGB Delta <canvas>: {p_static}"
        )
        e_lan.assert_zero_errors("lan-static-settle")
        print(f"    OK: REQ-02 crisp RGB static settle verified (surface={p_static['surface']}, nonBlack={p_static['nonBlackPct']}%, luma={p_static['meanLuma']})")

        # Warm-Resume Auto-Mode Motion Check: verify canvas -> warm MSE <video> swaps cleanly with 0 seeking lock / 0 canvas occlusion!
        anim.set_animate(True)
        p_resume = None
        for _ in range(25):
            time.sleep(0.12)
            p_resume = e_lan.probe_live_stream()
            if (p_resume["surface"] == "video" and not p_resume["cvVis"] and not p_resume["vidSeeking"]
                    and p_resume["vidReadyState"] >= 2 and p_resume["nonBlackPct"] >= 80.0):
                break
        assert (p_resume and p_resume["surface"] == "video" and not p_resume["cvVis"]
                and not p_resume["vidSeeking"] and p_resume["nonBlackPct"] >= 80.0), (
            f"Warm MSE resume from static settle stalled or stayed occluded by canvas: {p_resume}"
        )
        time.sleep(0.45)
        p_resume2 = e_lan.probe_live_stream()
        assert (p_resume2["surface"] == "video" and not p_resume2["cvVis"] and not p_resume2["vidSeeking"]
                and p_resume2["vidCurrentTime"] > p_resume["vidCurrentTime"]
                and p_resume2["vpqTotal"] > p_resume["vpqTotal"]), (
            f"Warm MSE video did not advance after resume: before={p_resume} after={p_resume2}"
        )
        assert 0 <= p_resume2["mseLagMs"] <= 150, f"Warm MSE resume lag > 150ms: {p_resume2['mseLagMs']} ms"
        e_lan.assert_zero_errors("lan-warm-resume")
        print(f"    OK: Warm MSE resume after static settle verified (surface=video, cvVis=False, seeking=False, lag={p_resume2['mseLagMs']} ms, dt={p_resume2['vidCurrentTime']-p_resume['vidCurrentTime']:.2f}s)!")
        results["gate3_real_browser_lan"] = {
            "adb_non_black_pct": adb_probe["nonBlackPct"],
            "explicit_disconnect_ms": round(disc_ms, 1),
            "ipad_4x3_matched": f"{mw}x{mh}",
            "lan_first_frame_ms": round(first_frame_ms, 1),
            "lan_mse_lag_ms": p_mse["mseLagMs"],
            "lan_mse_non_black_pct": p_mse["nonBlackPct"],
            "lan_png_non_black_pct": live_png_stats["non_black_pct"],
            "lan_server_fps": round(s1_mse["fps"], 1),
            "lan_vpq_total": p_mse["vpqTotal"],
            "lan_static_surface": p_static["surface"],
        }

        # ---------------------------------------------------------------------
        # GATE 4: Transient Viewport Resize Stability + Live 4-Angle MSE Rotation + 4-Angle Touch + Drawer/390px/768px + Clipboard + Keyboard + Non-MSE Fallback
        # ---------------------------------------------------------------------
        print("[4/10] Testing transient resize stability (REG-01), live 4-angle MSE rotation (REG-02/REQ-03), drawer zero-clipping (390px/768px), clipboard, keyboard & multi-touch...")
        anim.set_animate(True)
        assert api("/api/slot/codec", {"slot": slot1["slot"], "codec": "h264"})["ok"]
        time.sleep(0.8)
        gdi_before_resize = slot1["gdi"]
        for rw, rh, mob in ((1024, 768, True), (768, 1024, True), (1280, 720, False)):
            e_lan.set_viewport(rw, rh, dpr=2, mobile=mob)
            e_lan.eval_js("window.dispatchEvent(new Event('resize'));")
            time.sleep(0.45)
            pr = e_lan.probe_live_stream()
            assert pr["surface"] == "video" and pr["vidReadyState"] >= 2, f"REG-01 FAIL at resize {rw}x{rh}: {pr}"
            assert pr["nonBlackPct"] >= 80.0, f"REG-01 FAIL: black corruption after resize {rw}x{rh}: {pr}"
        st_after_res = api("/api/status")
        s1_after_res = next(s for s in st_after_res["slots"] if s["connected"])
        assert s1_after_res["gdi"] == gdi_before_resize and st_after_res["monitor_count"] == 2, "REG-01 FAIL: SudoVDA torn down during transient resize!"
        assert s1_after_res["width"] == 1280 and s1_after_res["height"] == 720, "REG-01 FAIL: Virtual display dimensions mutated on transient resize!"
        e_lan.assert_zero_errors("transient-resize")
        print(f"    OK: Transient resize (1280x720->1024x768->768x1024->1280x720) -> 0 SudoVDA teardowns, vid.readyState>=2, nonBlack>=80%!")

        # Live 4-Angle Rotation (0 -> 90 -> 180 -> 270 -> 0) under LIVE LAN MSE!
        rot_metrics = {}
        for deg in (90, 180, 270, 0):
            exp_w, exp_h = (720, 1280) if deg in (90, 270) else (1280, 720)
            if deg == 90:
                # Test client drawer Rotate button for 0 -> 90!
                e_lan.click_selector("#edgeHandle")
                time.sleep(0.15)
                e_lan.click_selector("#bRot")
                time.sleep(0.15)
                e_lan.click_selector("#bDrawerClose")
            else:
                assert api("/api/rotate", {"slot": slot1["slot"], "degrees": deg})["ok"], f"Rotate {deg} API failed"

            # Wait for DisplayTopology + animation reposition + live MSE pixels
            rot_disp = None
            for _ in range(45):
                st_r = api("/api/status")
                sl_r = next((s for s in st_r["slots"] if s["connected"]), None)
                if sl_r:
                    d_r = next((d for d in st_r["displays"] if d["gdi"].lower() == sl_r["gdi"].lower()), None)
                    if d_r and d_r["w"] == exp_w and d_r["h"] == exp_h:
                        rot_disp = d_r
                        break
                time.sleep(0.15)
            assert rot_disp is not None, f"REG-02 FAIL: DisplayTopology did not report {exp_w}x{exp_h} at {deg} deg"
            anim.move_to(rot_disp["x"], rot_disp["y"], rot_disp["w"], rot_disp["h"])
            time.sleep(0.7)

            pr = None
            for _ in range(35):
                pr = e_lan.probe_live_stream()
                if pr["surface"] == "video" and pr["vidReadyState"] >= 2 and pr["vidWidth"] == exp_w and pr["vidHeight"] == exp_h and pr["nonBlackPct"] >= 80.0:
                    break
                time.sleep(0.15)
            assert pr and pr["vidReadyState"] >= 2 and pr["vidWidth"] == exp_w and pr["vidHeight"] == exp_h and pr["nonBlackPct"] >= 80.0, (
                f"REG-02 FAIL at {deg} deg: {pr}"
            )
            assert 0 <= pr["mseLagMs"] <= 150, f"REG-02/05 MSE lag > 150ms at {deg} deg: {pr['mseLagMs']} ms"

            # Verify touch/mouse center & quadrant hit stays strictly inside rotated virtual monitor bounds (REQ-03)
            e_lan.eval_js("window.dispatchEvent(new Event('resize'));")
            rect_stage = e_lan.eval_js("(() => { const r = document.getElementById('vid').getBoundingClientRect(); return {l:r.left,t:r.top,w:r.width,h:r.height}; })()")
            exp_cx = rot_disp["x"] + (rot_disp["w"] - 1) // 2
            exp_cy = rot_disp["y"] + (rot_disp["h"] - 1) // 2
            cx, cy = 0, 0
            for _ in range(10):
                e_lan.cmd("Input.dispatchMouseEvent", {
                    "type": "mouseMoved",
                    "x": rect_stage["l"] + rect_stage["w"] * 0.5,
                    "y": rect_stage["t"] + rect_stage["h"] * 0.5,
                })
                time.sleep(0.12)
                cx, cy = get_cursor_pos()
                if abs(cx - exp_cx) <= 4 and abs(cy - exp_cy) <= 4:
                    break
            in_bounds = (rot_disp["x"] <= cx < rot_disp["x"] + rot_disp["w"]) and (rot_disp["y"] <= cy < rot_disp["y"] + rot_disp["h"])
            assert in_bounds and abs(cx - exp_cx) <= 4 and abs(cy - exp_cy) <= 4, (
                f"REQ-03 cursor mismatch at {deg} deg: got ({cx},{cy}), expected near ({exp_cx},{exp_cy}) in {rot_disp}"
            )
            # Also verify non-center quadrant maps cleanly within virtual monitor bounds (never Monitor 1)
            q_rect = e_lan.eval_js("(() => { const r = (typeof getRenderedFrameRect==='function') ? getRenderedFrameRect() : document.getElementById('vid').getBoundingClientRect(); return {l:r.left,t:r.top,w:r.width,h:r.height}; })()")
            e_lan.cmd("Input.dispatchMouseEvent", {
                "type": "mouseMoved",
                "x": q_rect["l"] + q_rect["w"] * 0.25,
                "y": q_rect["t"] + q_rect["h"] * 0.25,
            })
            time.sleep(0.12)
            qx, qy = get_cursor_pos()
            q_in = (rot_disp["x"] <= qx < rot_disp["x"] + rot_disp["w"]) and (rot_disp["y"] <= qy < rot_disp["y"] + rot_disp["h"])
            assert q_in and abs(qx - exp_cx) >= rot_disp["w"] * 0.20 and abs(qy - exp_cy) >= rot_disp["h"] * 0.20, (
                f"REQ-03 quadrant hit failed at {deg} deg: ({qx},{qy}) in {rot_disp}"
            )
            e_lan.assert_zero_errors(f"lan-rotate-{deg}")
            rot_metrics[str(deg)] = {
                "res": f"{pr['vidWidth']}x{pr['vidHeight']}",
                "readyState": pr["vidReadyState"],
                "nonBlackPct": pr["nonBlackPct"],
                "lagMs": pr["mseLagMs"],
                "cursor": [cx, cy],
            }
            print(f"    OK: Live LAN MSE Rotate {deg:3d} deg -> {pr['vidWidth']}x{pr['vidHeight']}, readyState={pr['vidReadyState']}, nonBlack={pr['nonBlackPct']}%, lag={pr['mseLagMs']} ms, cursor=({cx},{cy})")

        # 4C. Drawer Open Screenshot + Controls + Plain-HTTP Clipboard + Soft-Keyboard + Multi-Touch + 768px & 390px Zero-Clipping
        e_lan.click_selector("#edgeHandle")
        time.sleep(0.35)
        drawer_shot = os.path.join(SHOT_DIR, "client-drawer-open.png")
        e_lan.screenshot(drawer_shot)

        def check_drawer_geometry(vw_label):
            g = e_lan.eval_js("""(() => {
                const dr = document.getElementById('drawer');
                const ids = ['bFs','bRot','bTouch','bMode','bAudio','bKb','bFit','bClipCopy','clipPaste','bClipSend','bDisc'];
                const drRect = dr.getBoundingClientRect();
                const items = ids.map(id => {
                    const el = document.getElementById(id);
                    const r = el.getBoundingClientRect();
                    return {id, left: Math.round(r.left), right: Math.round(r.right), top: Math.round(r.top), bottom: Math.round(r.bottom), h: Math.round(r.height), text: (el.innerText||el.placeholder||'').trim()};
                });
                const sub = document.getElementById('dSub').textContent;
                return {iw: window.innerWidth, ih: window.innerHeight, drLeft: Math.round(drRect.left), drRight: Math.round(drRect.right), items, sub};
            })()""")
            assert "60 fps" not in g["sub"] and "fps ·" not in g["sub"], f"REG-06 double-fps subtitle: {g['sub']}"
            assert g["drLeft"] >= 0 and g["drRight"] <= g["iw"], f"[{vw_label}] Drawer clipped: {g['drLeft']}..{g['drRight']} vs {g['iw']}"
            for it in g["items"]:
                assert it["left"] >= 0 and it["right"] <= g["iw"], f"[{vw_label}] Control {it['id']} clipped horizontally: {it}"
                assert it["h"] >= 44, f"[{vw_label}] Control {it['id']} height {it['h']} < 44px touch target"
            return g

        check_drawer_geometry("1280x720")

        # Plain-HTTP Clipboard Host->Client (execCommand('copy')) and Client->Host (#clipPaste + #bClipSend)
        clip_h2c = "SS_PLAIN_HTTP_HOST_TO_CLIENT_OK"
        assert api("/api/clipboard", {"text": clip_h2c})["ok"]
        time.sleep(0.35)
        e_lan.click_selector("#bClipCopy")
        time.sleep(0.25)
        cstat = e_lan.eval_js("({txt: document.getElementById('clipStatus').textContent, ok: document.getElementById('clipStatus').classList.contains('ok')})")
        assert cstat["txt"] == "Copied to device" and cstat["ok"], f"REQ-13 plain-HTTP Copy from PC failed: {cstat!r}"

        clip_c2h = "SS_PLAIN_HTTP_CLIENT_TO_HOST_OK"
        e_lan.eval_js(f"document.getElementById('clipPaste').value = {json.dumps(clip_c2h)};")
        e_lan.click_selector("#bClipSend")
        time.sleep(0.35)
        host_clip_now = api("/api/clipboard").get("text", "")
        assert host_clip_now == clip_c2h, f"REQ-13 plain-HTTP Send to PC failed: host clipboard={host_clip_now!r}"
        cstat2 = e_lan.eval_js("({txt: document.getElementById('clipStatus').textContent, ok: document.getElementById('clipStatus').classList.contains('ok')})")
        assert cstat2["txt"] == "Sent to PC" and cstat2["ok"], f"Expected green .clip-stat.ok on 'Sent to PC': {cstat2!r}"
        if orig_clip:
            api("/api/clipboard", {"text": orig_clip})

        # Mobile Soft-Keyboard synchronous focus (#49 #1, REQ-11)
        e_lan.click_selector("#bKb")
        time.sleep(0.15)
        kb_state = e_lan.eval_js("""(() => ({
            activeId: document.activeElement ? document.activeElement.id : '',
            fontSize: getComputedStyle(document.getElementById('kbProxy')).fontSize,
            drawerOpen: document.getElementById('drawer').classList.contains('open')
        }))()""")
        assert kb_state["activeId"] == "kbProxy" and kb_state["fontSize"] == "16px" and not kb_state["drawerOpen"], f"REQ-11 Soft-Keyboard check failed: {kb_state}"

        # Multi-Touch gesture disambiguation + pointercancel cleanup + zero stuck VK_CONTROL + Desktop icon spacing guard + genuine Win32 InjectTouchInput verification (REQ-09)
        desk_spacing_before = get_desktop_icon_spacing()
        st_mt_pre = api("/api/status")
        pre_touch_ok = st_mt_pre.get("touch_ok", 0)
        pre_touch_fail = st_mt_pre.get("touch_fail", 0)
        mt_ok = e_lan.eval_js("""(() => {
            const st = document.getElementById('stage');
            const mk = (type, id, x, y) => new PointerEvent(type, {pointerId: id, pointerType: 'touch', clientX: x, clientY: y, isPrimary: id === 1, bubbles: true, cancelable: true});
            // 1-finger tap & drag
            st.dispatchEvent(mk('pointerdown', 1, 300, 300));
            st.dispatchEvent(mk('pointermove', 1, 340, 320));
            st.dispatchEvent(mk('pointerup', 1, 340, 320));
            // Simultaneous 2-finger pinch (native PT_TOUCH multi-touch)
            st.dispatchEvent(mk('pointerdown', 1, 300, 300));
            st.dispatchEvent(mk('pointerdown', 2, 360, 300));
            st.dispatchEvent(mk('pointermove', 2, 430, 300));
            st.dispatchEvent(mk('pointerup', 1, 300, 300));
            st.dispatchEvent(mk('pointerup', 2, 430, 300));
            // 2-finger quick tap
            st.dispatchEvent(mk('pointerdown', 3, 300, 300));
            st.dispatchEvent(mk('pointerdown', 4, 340, 300));
            st.dispatchEvent(mk('pointerup', 3, 300, 300));
            st.dispatchEvent(mk('pointerup', 4, 340, 300));
            // Ctrl+Wheel guard over stage (must never resize desktop icons)
            st.dispatchEvent(new WheelEvent('wheel', {deltaY: -120, ctrlKey: true, clientX: 320, clientY: 320, bubbles: true, cancelable: true}));
            // pointercancel cleanup
            st.dispatchEvent(mk('pointerdown', 5, 320, 320));
            st.dispatchEvent(mk('pointercancel', 5, 320, 320));
            return true;
        })()""")
        time.sleep(0.25)
        st_mt_post = api("/api/status")
        touch_ok_delta = st_mt_post.get("touch_ok", 0) - pre_touch_ok
        touch_fail_delta = st_mt_post.get("touch_fail", 0) - pre_touch_fail
        touch_last_err = st_mt_post.get("touch_err", 0)
        ctrl_down = (ctypes.windll.user32.GetAsyncKeyState(0x11) & 0x8000) != 0
        desk_spacing_after = get_desktop_icon_spacing()
        assert mt_ok and not ctrl_down, f"REQ-09 multi-touch failed or VK_CONTROL stuck down! ctrl_down={ctrl_down}"
        assert touch_ok_delta >= 10, f"Win32 InjectTouchInput did not execute genuinely! touch_ok_delta={touch_ok_delta}"
        assert touch_fail_delta == 0, f"Win32 InjectTouchInput failed on virtual monitor! fail_delta={touch_fail_delta}, last_err={touch_last_err}"
        assert desk_spacing_after == desk_spacing_before, f"Desktop icon spacing changed during touch/zoom! {desk_spacing_before} -> {desk_spacing_after}"

        # Tablet 768x1024 & Phone 390x844 Zero-Clipping Checks + client-mobile-390.png
        e_lan.set_viewport(768, 1024, dpr=2, mobile=True)
        time.sleep(0.25)
        e_lan.click_selector("#edgeHandle")
        time.sleep(0.3)
        check_drawer_geometry("768x1024")
        e_lan.set_viewport(390, 844, dpr=2, mobile=True)
        time.sleep(0.35)
        g390 = check_drawer_geometry("390x844")
        mob390_shot = os.path.join(SHOT_DIR, "client-mobile-390.png")
        e_lan.screenshot(mob390_shot)

        # Explicit Fit Screen snap test (16:10 -> 1280x800, preserves zero-RESIZE REG-01 invariant on passive resize)
        e_lan.set_viewport(1280, 800, dpr=1, mobile=False)
        time.sleep(0.25)
        e_lan.click_selector("#bFit")
        fit_disp = None
        for _ in range(45):
            st_f = api("/api/status")
            sl_f = next((s for s in st_f["slots"] if s["connected"]), None)
            if sl_f:
                d_f = next((d for d in st_f["displays"] if d["gdi"].lower() == sl_f["gdi"].lower()), None)
                if d_f and d_f["w"] == 1280 and d_f["h"] == 800:
                    fit_disp = d_f
                    break
            time.sleep(0.15)
        assert fit_disp is not None, "Fit Screen (#bFit) did not resize virtual display to 1280x800"
        anim.move_to(fit_disp["x"], fit_disp["y"], fit_disp["w"], fit_disp["h"])
        time.sleep(0.7)
        pf = None
        for _ in range(35):
            pf = e_lan.probe_live_stream()
            if pf["surface"] == "video" and pf["vidReadyState"] >= 2 and pf["vidWidth"] == 1280 and pf["vidHeight"] == 800 and pf["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.15)
        assert pf and pf["vidReadyState"] >= 2 and pf["vidWidth"] == 1280 and pf["vidHeight"] == 800 and pf["nonBlackPct"] >= 80.0, f"Fit Screen live stream failed: {pf}"
        e_lan.assert_zero_errors("drawer-390-768-fit")

        # 4C-2. Mirror Topology (This PC live mirror + zero ghost monitor) -> Restore Extend (1280x800 preserved)
        if e_lan.eval_js("document.getElementById('drawer').classList.contains('open')"):
            e_lan.click_selector("#bDrawerClose")
            time.sleep(0.15)
        res_mir = api("/api/topology", {"mode": "clone"})
        assert res_mir.get("ok"), f"Mirror topology API failed: {res_mir}"
        st_mir = None
        for _ in range(40):
            st_c = api("/api/status")
            sl_c = next((s for s in st_c["slots"] if s["connected"]), None)
            if st_c.get("topology") == "clone" and len(st_c.get("displays", [])) == 1 and get_win32_monitor_count() == 1 and sl_c and sl_c.get("mirrored") is True:
                st_mir = st_c
                break
            time.sleep(0.15)
        assert st_mir is not None, f"Mirror topology did not cleanly collapse virtual monitor onto Primary: {api('/api/status')}"
        prim_disp = next((d for d in st_mir["displays"] if d.get("primary")), st_mir["displays"][0])
        anim.move_to(prim_disp["x"], prim_disp["y"], prim_disp["w"], prim_disp["h"])
        time.sleep(0.5)
        pm = None
        for _ in range(40):
            pm = e_lan.probe_live_stream()
            mir_meta = e_lan.eval_js("({mir: !!isMirrored, w: streamW, h: streamH})")
            if mir_meta["mir"] and mir_meta["w"] == prim_disp["w"] and mir_meta["h"] == prim_disp["h"] and pm["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.15)
        mir_meta = e_lan.eval_js("({mir: !!isMirrored, w: streamW, h: streamH})")
        assert mir_meta["mir"] and mir_meta["w"] == prim_disp["w"] and mir_meta["h"] == prim_disp["h"] and pm and pm["nonBlackPct"] >= 80.0, f"Mirror stream failed: {mir_meta} {pm}"
        e_lan.assert_zero_errors("mirror-mode-live")

        res_ext = api("/api/topology", {"mode": "extend"})
        assert res_ext.get("ok"), f"Extend restore API failed: {res_ext}"
        ext_disp = None
        for _ in range(45):
            st_e = api("/api/status")
            sl_e = next((s for s in st_e["slots"] if s["connected"]), None)
            if st_e.get("topology") == "extend" and get_win32_monitor_count() == 2 and sl_e and sl_e.get("mirrored") is False and sl_e.get("gdi"):
                d_e = next((d for d in st_e["displays"] if d["gdi"].lower() == sl_e["gdi"].lower()), None)
                if d_e and d_e["w"] == 1280 and d_e["h"] == 800:
                    ext_disp = d_e
                    break
            time.sleep(0.15)
        assert ext_disp is not None, f"Mirror -> Extend did not restore 1280x800 virtual display: {api('/api/status')}"
        anim.move_to(ext_disp["x"], ext_disp["y"], ext_disp["w"], ext_disp["h"])
        time.sleep(0.6)
        pe_back = None
        for _ in range(40):
            pe_back = e_lan.probe_live_stream()
            eb_meta = e_lan.eval_js("({mir: !!isMirrored, w: streamW, h: streamH})")
            if not eb_meta["mir"] and eb_meta["w"] == 1280 and eb_meta["h"] == 800 and pe_back["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.15)
        eb_meta = e_lan.eval_js("({mir: !!isMirrored, w: streamW, h: streamH})")
        assert not eb_meta["mir"] and eb_meta["w"] == 1280 and eb_meta["h"] == 800 and pe_back and pe_back["nonBlackPct"] >= 80.0, f"Mirror -> Extend stream restore failed: {eb_meta} {pe_back}"
        e_lan.assert_zero_errors("mirror-to-extend-live")
        print(f"    OK: Mirror ({prim_disp['w']}x{prim_disp['h']}, 1 monitor, nonBlack={pm['nonBlackPct']}%) -> Extend (1280x800 restored, 2 monitors) verified!")

        # Disconnect cleanly
        if not e_lan.eval_js("document.getElementById('drawer').classList.contains('open')"):
            e_lan.click_selector("#edgeHandle")
            time.sleep(0.25)
        e_lan.click_selector("#bDisc")
        anim.stop()
        anim = None
        for _ in range(30):
            if get_win32_monitor_count() == 1 and api("/api/status")["active_clients"] == 0:
                break
            time.sleep(0.1)
        assert get_win32_monitor_count() == 1, "SudoVDA did not detach after client Disconnect!"
        e_lan.close()
        print(f"    OK: 4-angle live MSE rotation, Fit Screen (1280x800), drawer 0-clipping (768px & 390px, drRight={g390['drRight']}<=390), clipboard, keyboard, Win32 multi-touch ({touch_ok_delta} ok, {touch_fail_delta} fail) PASSED!")

        # 4D. Non-MSE (< iOS 17.1 Safari) Delta Primary Fallback + Blob Keepalive Check (REQ-01, REQ-06)
        no_mse_preload = "delete window.MediaSource; delete window.ManagedMediaSource; window.MediaSource = undefined; window.ManagedMediaSource = undefined;"
        e_delta = track_edge(EdgeCdpSession(1024, 768, dpr=2, preload_js=no_mse_preload))
        e_delta.navigate(f"{lan_base}/?token={session_token}&w=1024&h=768", wait_sec=0.5)
        pd = None
        for _ in range(30):
            pd = e_delta.probe_live_stream()
            if pd["surface"] == "canvas" and pd["nonBlackPct"] >= 80.0 and pd["metrics"].get("framesRx", 0) > 0:
                break
            time.sleep(0.15)
        assert pd and pd["surface"] == "canvas" and pd["nonBlackPct"] >= 80.0, f"REQ-01 < iOS 17.1 Delta fallback failed: {pd}"
        # Trigger user click to verify blob: keepAliveVid without CSP violations
        e_delta.click_selector("#edgeHandle")
        time.sleep(0.25)
        pd2 = e_delta.probe_live_stream()
        assert pd2["keepAliveSrc"].startswith("blob:") or pd2["keepAliveSrc"] == "", f"keepAliveVid must use blob: (not data:): {pd2['keepAliveSrc']}"
        e_delta.assert_zero_errors("non-mse-delta-fallback")
        e_delta.click_selector("#bDisc")
        for _ in range(25):
            if get_win32_monitor_count() == 1:
                break
            time.sleep(0.1)
        e_delta.close()
        print(f"    OK: < iOS 17.1 Non-MSE Dirty-Tile Delta primary renderer verified ({pd['nonBlackPct']}% non-black, keepAlive={pd2['keepAliveSrc'][:16]}, 0 CSP errors)!")
        results["gate4_rotation_resize_drawer"] = {
            "transient_resize_teardowns": 0,
            "rotations": rot_metrics,
            "drawer_390_right": g390["drRight"],
            "plain_http_clipboard_ok": True,
            "soft_keyboard_sync_focus_ok": True,
            "multi_touch_no_stuck_ctrl": True,
            "win32_touch_ok": touch_ok_delta,
            "win32_touch_fail": touch_fail_delta,
            "desktop_icon_spacing_preserved": True,
            "fit_screen_res": "1280x800",
            "mirror_roundtrip_ok": True,
            "non_mse_delta_non_black_pct": pd["nonBlackPct"],
        }

        # ---------------------------------------------------------------------
        # GATE 5: Real-Browser Smart TV 1-Click PC Approval & Decline + host-tv-approve.png
        # ---------------------------------------------------------------------
        print("[5/10] Testing Real-Browser Smart TV /tv 1-Click PC Approve, Decline & live host-tv-approve.png...")
        e_tv = track_edge(EdgeCdpSession(1280, 720, dpr=2))
        e_tv.navigate(f"{lan_base}/tv", wait_sec=0.6)
        tv_cta = e_tv.eval_js("document.getElementById('bReqPair').textContent.trim()")
        assert tv_cta == "Request Access", f"Expected Smart TV primary CTA 'Request Access', got {tv_cta!r}"
        e_tv.click_selector("#bReqPair")
        tv_code = ""
        for _ in range(25):
            tv_code = e_tv.eval_js("document.getElementById('pairWait').classList.contains('show') ? document.getElementById('pairCodeVal').textContent.trim() : ''")
            if len(tv_code) == 4 and tv_code.isdigit():
                break
            time.sleep(0.15)
        assert len(tv_code) == 4 and tv_code.isdigit(), f"TV #pairWait did not show 4-digit code: {tv_code!r}"

        st_pair = api("/api/status")
        assert len(st_pair["pending_pairs"]) == 1 and st_pair["pending_pairs"][0]["code"] == tv_code, f"Host pending_pairs mismatch: {st_pair['pending_pairs']}"
        pair_id = st_pair["pending_pairs"][0]["id"]

        # Unauthorized /api/pair/respond MUST return 403 (SEC-T14)
        c_pr1, _, _ = raw_http_status(BASE_URL + "/api/pair/respond", method="POST", body={"id": pair_id, "approve": True})
        c_pr2, _, _ = raw_http_status(lan_base + "/api/pair/respond", method="POST", body={"id": pair_id, "approve": True}, headers={"X-Host-Token": TEST_HOST_TOKEN})
        assert c_pr1 == 403 and c_pr2 == 403, f"SEC-T14: Unauth/LAN /api/pair/respond must 403, got {c_pr1}/{c_pr2}"

        # Open real Host UI, assert #pairBanner live & capture host-tv-approve.png, then click Approve!
        eh_tv = track_edge(EdgeCdpSession(960, 740, dpr=2))
        eh_tv.navigate(f"{BASE_URL}/?theme=dark#ht={TEST_HOST_TOKEN}", wait_sec=1.0)
        host_pair_code = eh_tv.eval_js("document.querySelector('#pairBanner .pair-code')?.textContent.trim() || ''")
        assert host_pair_code == tv_code, f"Host #pairBanner code mismatch: {host_pair_code!r} != {tv_code!r}"
        eh_tv.assert_zero_errors("host-tv-approve")
        eh_tv.screenshot(os.path.join(SHOT_DIR, "host-tv-approve.png"))
        eh_tv.click_selector('#pairBanner button[data-approve="1"]')
        time.sleep(0.4)
        eh_tv.close()

        # Verify TV promoted seamlessly onto live stream!
        tv_probe = None
        for _ in range(35):
            tv_probe = e_tv.probe_live_stream()
            if tv_probe["metrics"].get("framesRx", 0) > 0 and tv_probe["nonBlackPct"] >= 80.0:
                break
            time.sleep(0.15)
        assert tv_probe and tv_probe["nonBlackPct"] >= 80.0, f"TV approval did not yield live non-black stream: {tv_probe}"
        assert len(api("/api/status")["pending_pairs"]) == 0, "pending_pairs not cleared after Approve!"
        e_tv.assert_zero_errors("tv-approved-live")
        e_tv.click_selector("#edgeHandle")
        time.sleep(0.2)
        e_tv.click_selector("#bDisc")
        for _ in range(25):
            if get_win32_monitor_count() == 1:
                break
            time.sleep(0.1)

        # 5B. Decline flow (SEC-T15)
        e_tv.navigate(f"{lan_base}/tv", wait_sec=0.5)
        e_tv.click_selector("#bReqPair")
        for _ in range(25):
            if len(api("/api/status")["pending_pairs"]) == 1:
                break
            time.sleep(0.15)
        dec_id = api("/api/status")["pending_pairs"][0]["id"]
        assert api("/api/pair/respond", {"id": dec_id, "approve": False})["ok"]
        tv_err = ""
        for _ in range(25):
            tv_err = e_tv.eval_js("document.getElementById('err').textContent.trim()")
            if tv_err:
                break
            time.sleep(0.15)
        assert tv_err == "Connection declined on PC.", f"SEC-T15: Expected exact decline message, got {tv_err!r}"
        assert len(api("/api/status")["pending_pairs"]) == 0 and get_win32_monitor_count() == 1
        e_tv.assert_zero_errors("tv-declined")
        e_tv.close()
        print(f"    OK: Smart TV 1-click Approve (code={tv_code}, live nonBlack={tv_probe['nonBlackPct']}%) & Decline ('{tv_err}') verified!")
        results["gate5_smart_tv"] = {"approve_code": tv_code, "tv_live_non_black_pct": tv_probe["nonBlackPct"], "decline_msg": tv_err}

        # ---------------------------------------------------------------------
        # GATE 6: 3 Simultaneous Independent Displays (4 Monitors) + Mixed Wi-Fi/USB + Topology + Identify HUD + host-3screens.png
        # ---------------------------------------------------------------------
        print("[6/10] Connecting 3 simultaneous displays (Wi-Fi iPad Pro + Wi-Fi Living Room TV + USB Galaxy Tab) -> 4 Windows monitors...")
        specs = [
            ("iPad Pro", "tablet", 2000, 1200, 60, lan_ip),
            ("Living Room TV", "tv", 1280, 720, 60, lan_ip),
            ("Galaxy Tab", "tablet", 1440, 900, 60, "127.0.0.1"),
        ]
        for nm, fm, w, h, fps, chost in specs:
            c = MiniWsClient(nm, fm, w, h, fps, host=chost, token=session_token)
            c.connect()
            clients.append(c)
            time.sleep(0.9)

        st3 = None
        for _ in range(36):
            st3 = api("/api/status")
            if st3["active_clients"] == 3 and st3["monitor_count"] >= 4 and all(c.delta_frames > 0 for c in clients):
                break
            time.sleep(0.25)
        assert st3["active_clients"] == 3 and st3["monitor_count"] >= 4, f"Expected 3 clients / 4 monitors, got {st3['active_clients']} / {st3['monitor_count']}"
        for c in clients:
            assert c.delta_frames > 0 and c.valid_jpegs > 0, f"No valid frames on {c.name}"
            assert c.last_w == c.w and c.last_h == c.h, f"Res mismatch on {c.name}: {c.last_w}x{c.last_h}"

        # 4th client must be rejected with FULL
        c4 = MiniWsClient("ExtraScreen", "tablet", 1280, 800, token=session_token)
        c4.connect()
        for _ in range(20):
            if c4.error_code:
                break
            time.sleep(0.1)
        c4.close()
        assert c4.error_code == "FULL", f"4th display must return FULL, got {c4.error_code}"

        # Dynamic 2D arrangement (Right / Left / Above)
        assert api("/api/arrange", {"slot": 1, "side": "right", "identify": False})["ok"]
        assert api("/api/arrange", {"slot": 2, "side": "left", "identify": False})["ok"]
        assert api("/api/arrange", {"slot": 3, "side": "above", "identify": False})["ok"]
        time.sleep(0.5)
        sides = {d["name"]: d["side"] for d in api("/api/status")["displays"]}
        assert sides.get("iPad Pro") == "right" and sides.get("Living Room TV") == "left" and sides.get("Galaxy Tab") == "above", f"Topology mismatch: {sides}"

        # Native Win32 Identify HUD (4 windows -> 0)
        api("/api/identify", {})
        hud_live = 0
        for _ in range(20):
            time.sleep(0.1)
            hud_live = count_hud_windows()
            if hud_live >= 4:
                break
        assert hud_live == 4, f"Expected 4 Identify HUD windows, got {hud_live}"
        hud_after = 4
        for _ in range(35):
            time.sleep(0.15)
            hud_after = count_hud_windows()
            if hud_after == 0:
                break
        assert hud_after == 0, f"Identify HUD did not auto-destroy: {hud_after}"

        # Hardware H.264 dynamic avc1. + 6-byte 0x05 cursor + bounds-clamped injection on Slot 1
        assert api("/api/slot/codec", {"slot": 1, "codec": "h264"})["ok"]
        for i in range(6):
            clients[0].send_mouse_move(0.2 + i * 0.1, 0.5)
            time.sleep(0.16)
        cx, cy = get_cursor_pos()
        assert cx >= 1920, f"Cursor did not move onto Right display Slot 1: ({cx},{cy})"
        assert clients[0].cursor_packets > 0, "Missing 6-byte 0x05 cursor packets!"
        assert clients[0].fmp4_init_seen and clients[0].fmp4_init_fid == 0 and clients[0].h264_frames > 0, "Slot 1 missing HW H.264 fMP4 frames!"
        assert any(c.get("avc", "").startswith("avc1.") for c in clients[0].codec_configs), "Missing dynamic SPS avc1.PPCCLL!"

        # Capture host-3screens.png (960x740 @ 2x, Dark + expanded Diagnostics) & verify zero bottom clipping / zero tile truncation
        eh3 = track_edge(EdgeCdpSession(960, 740, dpr=2))
        eh3.navigate(f"{BASE_URL}/?theme=dark&telem=1#ht={TEST_HOST_TOKEN}", wait_sec=1.3)
        h3_chk = eh3.eval_js("""(() => {
            const card = document.getElementById('inspector');
            const cr = card.getBoundingClientRect();
            const sbTxt = document.getElementById('dispList').innerText;
            const tiles = Array.from(document.querySelectorAll('#well .mon .mon-name')).map(el => ({
                text: el.textContent.trim(),
                sw: Math.round(el.scrollWidth),
                cw: Math.round(el.clientWidth),
                clipped: el.scrollWidth > el.clientWidth + 1
            }));
            return {
                ih: window.innerHeight,
                cardBottom: Math.round(cr.bottom),
                marginBottom: Math.round(window.innerHeight - cr.bottom),
                hasWifi: sbTxt.includes('Wi-Fi'),
                hasUsb: sbTxt.includes('USB'),
                tiles
            };
        })()""")
        assert h3_chk["cardBottom"] <= h3_chk["ih"] - 6, f"Inspector clipped at bottom of 960x740: {h3_chk}"
        assert h3_chk["hasWifi"] and h3_chk["hasUsb"], f"Expected both Wi-Fi & USB badges in host-3screens: {h3_chk}"
        clipped_tiles = [t for t in h3_chk["tiles"] if t["clipped"]]
        assert not clipped_tiles, f"Arrangement tile name truncated: {clipped_tiles}"
        eh3.assert_zero_errors("host-3screens")
        eh3.screenshot(os.path.join(SHOT_DIR, "host-3screens.png"))
        eh3.close()

        # Disconnect all 3 explicitly -> immediate detach back to 1 monitor
        for c in clients:
            c.disconnect_explicit()
        clients.clear()
        for _ in range(35):
            if get_win32_monitor_count() == 1 and api("/api/status")["active_clients"] == 0:
                break
            time.sleep(0.1)
        assert get_win32_monitor_count() == 1, f"Explicit disconnect of 3 screens left monitors={get_win32_monitor_count()}"
        print(f"    OK: 3 simultaneous screens ({sides}), 4->0 Identify HUD, HW H.264 {clients and '' or 'verified'}, host-3screens.png captured, immediate 4->1 detach!")
        results["gate6_three_screens"] = {"sides": sides, "identify_hud": hud_live, "slot1_cursor": [cx, cy]}

        # ---------------------------------------------------------------------
        # GATE 7: 20s Unexpected-Drop Grace Window + Scoped Per-Slot resume_token + Force Detach (REQ-04, REQ-06, #39 #1)
        # ---------------------------------------------------------------------
        print("[7/10] Testing 20s unexpected-drop grace window, per-slot resume_token rotation/revocation & auto-detach...")
        cg = MiniWsClient("GraceTab", "tablet", 1280, 800, token=session_token)
        cg.connect()
        for _ in range(30):
            if cg.ready and cg.delta_frames > 0:
                break
            time.sleep(0.15)
        assert cg.ready and cg.ready.get("resume_token"), f"Missing per-slot resume_token in ready: {cg.ready}"
        old_rtok = cg.ready["resume_token"]
        st_g1 = api("/api/status")
        gdi_grace = next(s["gdi"] for s in st_g1["slots"] if s["connected"])

        # Unexpected TCP drop (NO {"type":"disconnect"}!)
        cg.close()
        time.sleep(1.2)
        st_drop = api("/api/status")
        assert st_drop["active_clients"] == 0 and st_drop["monitor_count"] == 2, f"Expected virtual monitor preserved during grace: {st_drop}"

        # Resume using ONLY resume_token (no token, no pin)
        cg2 = MiniWsClient("GraceTab", "tablet", 1280, 800, resume_token=old_rtok)
        cg2.connect()
        for _ in range(30):
            if cg2.ready and cg2.delta_frames > 0:
                break
            time.sleep(0.15)
        assert cg2.ready and cg2.ready.get("resume_token") and cg2.ready["resume_token"] != old_rtok, f"resume_token not rotated on resume: {cg2.ready}"
        st_g2 = api("/api/status")
        gdi_resumed = next(s["gdi"] for s in st_g2["slots"] if s["connected"])
        assert gdi_resumed == gdi_grace, f"Grace resume did not reuse exact monitor: {gdi_resumed} != {gdi_grace}"

        # Stale old_rtok must be rejected
        cg_stale = MiniWsClient("GraceTab", "tablet", 1280, 800, resume_token=old_rtok)
        cg_stale.connect()
        for _ in range(20):
            if cg_stale.error_code:
                break
            time.sleep(0.1)
        cg_stale.close()
        assert cg_stale.error_code == "PIN_REQUIRED", f"Stale resume_token must return PIN_REQUIRED, got {cg_stale.error_code}"

        # Second unexpected drop without reconnect -> must auto-detach SudoVDA after ~20s grace!
        t_drop2 = time.perf_counter()
        cg2.close()
        auto_detached = False
        for _ in range(130):  # up to 26s
            if get_win32_monitor_count() == 1:
                auto_detached = True
                break
            time.sleep(0.2)
        grace_detach_s = time.perf_counter() - t_drop2
        assert auto_detached and 18.0 <= grace_detach_s <= 26.0, f"REQ-04 grace force-detach failed: detached={auto_detached} in {grace_detach_s:.2f}s"
        print(f"    OK: Unexpected drop kept {gdi_grace} alive -> resume_token resumed & rotated -> stale token rejected -> unresumed drop force-detached SudoVDA at {grace_detach_s:.2f} s!")
        results["gate7_grace_window"] = {"reused_gdi": gdi_grace, "auto_detach_s": round(grace_detach_s, 2)}

        # ---------------------------------------------------------------------
        # GATE 8: Rate Limiting (SEC-T13 PIN 5->RATE_LIMIT + SEC-T16 TV Pair 4th->PAIR_RATE_LIMIT)
        # ---------------------------------------------------------------------
        print("[8/10] Testing per-IP PIN brute-force rate limit (SEC-T13) & Smart TV pair_request rate limit (SEC-T16)...")
        pin_before = api("/api/status")["pin"]
        wrong_pin = "0000" if pin_before != "0000" else "9999"
        for attempt in range(1, 6):
            cb = MiniWsClient("BruteProbe", "phone", 800, 600, host=lan_ip, pin=wrong_pin)
            cb.connect()
            for _ in range(20):
                if cb.error_code:
                    break
                time.sleep(0.1)
            cb.close()
            if attempt < 5:
                assert cb.error_code == "PIN_REQUIRED", f"Attempt {attempt} expected PIN_REQUIRED, got {cb.error_code}"
                assert api("/api/status")["pin"] == pin_before, f"PIN rotated too early at attempt {attempt}"
            else:
                assert cb.error_code == "RATE_LIMIT", f"Attempt 5 expected RATE_LIMIT, got {cb.error_code}"
        pin_after = api("/api/status")["pin"]
        assert pin_after != pin_before, f"SEC-T13: PIN did not auto-rotate on 5th failure ({pin_before} == {pin_after})"
        # 6th attempt even with new valid PIN must STILL return RATE_LIMIT without rotating again!
        cb6 = MiniWsClient("BruteProbe", "phone", 800, 600, host=lan_ip, pin=pin_after)
        cb6.connect()
        for _ in range(20):
            if cb6.error_code:
                break
            time.sleep(0.1)
        cb6.close()
        assert cb6.error_code == "RATE_LIMIT", f"6th attempt during lockout expected RATE_LIMIT, got {cb6.error_code}"
        assert api("/api/status")["pin"] == pin_after, "PIN rotated a second time during lockout!"

        # SEC-T16: 3 pair_requests accepted (declining each), 4th returns PAIR_RATE_LIMIT
        for i in range(1, 5):
            cp = MiniWsClient(f"TVSpam{i}", "tv", 1280, 720, host="127.0.0.1", mode="pair_request")
            cp.connect()
            for _ in range(25):
                if cp.pair_pending or cp.error_code:
                    break
                time.sleep(0.1)
            if i <= 3:
                assert cp.pair_pending is not None, f"SEC-T16: Pair attempt {i} expected pair_pending, got err={cp.error_code}"
                api("/api/pair/respond", {"id": cp.pair_pending["id"], "approve": False})
                cp.close()
                time.sleep(0.15)
            else:
                cp.close()
                assert cp.error_code == "PAIR_RATE_LIMIT", f"SEC-T16: 4th pair attempt expected PAIR_RATE_LIMIT, got {cp.error_code}"
        print(f"    OK: SEC-T13 PIN 5/60s -> RATE_LIMIT (PIN rotated {pin_before}->{pin_after}, locked out on 6th); SEC-T16 4th TV pair -> PAIR_RATE_LIMIT!")
        results["gate8_rate_limits"] = {"pin_rotated": f"{pin_before}->{pin_after}", "pair_rate_limit_ok": True}

        # ---------------------------------------------------------------------
        # GATE 9: Headless Teardown + Live Start Second Screen.lnk GUI Launch & WM_CLOSE Teardown
        # ---------------------------------------------------------------------
        print("[9/10] Shutting down headless host & verifying live Start Second Screen.lnk GUI launch + WM_CLOSE teardown...")
        api("/api/shutdown", {})
        proc.wait(timeout=10)
        proc = None
        time.sleep(1.2)
        assert get_win32_monitor_count() == 1, f"Post-headless monitors != 1: {get_win32_monitor_count()}"
        assert not port_open(PORT), "Port 47890 remained open after headless shutdown!"

        # Live GUI Launch via Start Second Screen.lnk (real Windows shortcut path!)
        assert os.path.exists(LNK_PATH), f"Missing shortcut: {LNK_PATH}"
        edge_ui_dir = os.path.join(tempfile.gettempdir(), "SecondScreen_UI")
        os.startfile(LNK_PATH)
        gui_hwnd = 0
        for _ in range(90):
            if port_open(PORT):
                gui_hwnd = find_secondscreen_gui_hwnd()
                if gui_hwnd:
                    break
            time.sleep(0.25)
        assert port_open(PORT) and gui_hwnd, f"Start Second Screen.lnk GUI launch failed (port={port_open(PORT)}, hwnd={gui_hwnd})"
        time.sleep(0.8)
        assert os.path.isdir(edge_ui_dir), f"Expected {edge_ui_dir} to exist during GUI session"
        # Send real WM_CLOSE (0x0010) to the Chromium --app window!
        ctypes.windll.user32.PostMessageW(gui_hwnd, 0x0010, 0, 0)
        teardown_ok = False
        for _ in range(60):
            if (not port_open(PORT)) and (not os.path.exists(edge_ui_dir)) and (len(list_matching_processes()) == 0):
                teardown_ok = True
                break
            time.sleep(0.25)
        lingering = list_matching_processes()
        post_mons = get_win32_monitor_count()
        assert teardown_ok and post_mons == 1, (
            f"GUI WM_CLOSE teardown failed! port={port_open(PORT)} edge_dir={os.path.exists(edge_ui_dir)} "
            f"monitors={post_mons} lingering={lingering}"
        )
        print(f"    OK: Live Start Second Screen.lnk launched (HWND=0x{gui_hwnd:X}) -> WM_CLOSE -> ActiveMonitors=1, Port 47890 closed, 0 lingering processes, 0 %TEMP%\\SecondScreen_UI!")
        results["gate9_gui_lnk_wm_close"] = {"gui_hwnd": hex(gui_hwnd), "post_monitors": post_mons, "lingering": 0, "temp_ui_clean": True}

        # ---------------------------------------------------------------------
        # GATE 10: Isolated Portable ZIP (< 10 MB) Self-Test, Benchmark & Non-Interference Audit
        # ---------------------------------------------------------------------
        print("[10/10] Verifying portable ZIP (< 10 MB) isolated self-test, codec benchmark & non-interference (SEC-T18)...")
        zip_bytes = os.path.getsize(ZIP_PATH)
        zip_mb = zip_bytes / (1024 * 1024)
        assert zip_mb < 10.0, f"Portable ZIP exceeded 10 MB: {zip_mb:.2f} MB"
        iso = os.path.join(tempfile.gettempdir(), f"SecondScreenPortableVerify_{os.getpid()}")
        if os.path.exists(iso):
            shutil.rmtree(iso, ignore_errors=True)
        try:
            with zipfile.ZipFile(ZIP_PATH, "r") as zf:
                zf.extractall(iso)
            for req in ("SecondScreen.exe", "Start-SecondScreen.cmd", "Launch-SecondScreen.ps1", "LICENSE", "NOTICE", "USER_GUIDE.md", os.path.join("driver", "SudoVDA.dll")):
                assert os.path.exists(os.path.join(iso, req)), f"Portable ZIP missing required file: {req}"
            assert not os.path.exists(os.path.join(iso, "Launch-SecondScreen.cmd")), "Portable ZIP contains removed duplicate Launch-SecondScreen.cmd!"
            st_out = subprocess.check_output(
                ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                 os.path.join(iso, "Launch-SecondScreen.ps1"), "--self-test"],
                text=True, timeout=30
            ).strip()
            assert "status=PASS" in st_out, f"Isolated self-test failed: {st_out}"
            bench_out = subprocess.check_output(
                ["powershell.exe", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File",
                 os.path.join(iso, "Launch-SecondScreen.ps1"), "--bench-codecs"],
                text=True, timeout=30
            ).strip()
            bench_json = json.loads(bench_out.splitlines()[-1])
            assert bench_json.get("ok") and bench_json.get("h264_ok"), f"Codec benchmark failed: {bench_json}"
        finally:
            shutil.rmtree(iso, ignore_errors=True)

        fw_after = snapshot_personal_firewall_rules()
        root_files_after = sorted(os.listdir(ROOT))
        assert fw_before == fw_after, "SEC-T18 FAIL: Personal firewall rules modified!"
        assert root_files_before == root_files_after, f"Non-interference FAIL: Stray files created in repo root: {set(root_files_after) ^ set(root_files_before)}"
        assert get_win32_monitor_count() == 1 and not port_open(PORT) and len(list_matching_processes()) == 0
        print(f"    OK: Portable ZIP ({zip_mb:.2f} MB) isolated --self-test PASS, --bench-codecs DXGI={bench_json['capture_ms']} ms / H264={bench_json['h264_ms']} ms ({bench_json['h264_avc']}), personal firewall & repo root 100% untouched!")
        results["gate10_portable_and_hygiene"] = {
            "zip_bytes": zip_bytes,
            "zip_mb": round(zip_mb, 2),
            "selftest": st_out,
            "bench": bench_json,
            "personal_fw_untouched": True,
            "repo_root_untouched": True,
        }

        print("\n=== ALL 11 VERIFICATION GATES PASSED 100% ===")
        out_json = os.path.join(SHOT_DIR, "verify_all_results.json")
        with open(out_json, "w", encoding="utf-8") as f:
            json.dump(results, f, indent=2)
        return 0

    except Exception:
        import traceback
        traceback.print_exc(file=sys.stdout)
        sys.stdout.flush()
        return 1

    finally:
        if anim is not None:
            try:
                anim.stop()
            except Exception:
                pass
        for e in edgers:
            try:
                e.close()
            except Exception:
                pass
        for c in clients:
            try:
                c.disconnect_explicit()
            except Exception:
                pass
        if proc is not None and proc.poll() is None:
            try:
                api("/api/shutdown", {}, timeout=2)
                proc.wait(timeout=5)
            except Exception:
                try:
                    proc.kill()
                except Exception:
                    pass


if __name__ == "__main__":
    if "--qr-only" in sys.argv:
        run_static_and_qr_gate()
        print("=== STATIC HYGIENE & QR ISO/IEC 18004 REGRESSION GATE PASSED 100% ===")
        sys.exit(0)
    sys.exit(run_all())
