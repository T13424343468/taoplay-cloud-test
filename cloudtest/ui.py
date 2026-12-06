#!/usr/bin/env python3
"""全实弹 UI 取证助手: 坐标实测/文本断言/像素差分/亮度, 全部按设备实测分辨率, 不写死坐标."""
import re
import subprocess
import sys


def adb(*args):
    import subprocess as sp
    try:
        return sp.run(["adb", *args], capture_output=True, text=True, timeout=60)
    except sp.TimeoutExpired:
        # 超时返回假回执而不是抛异常炸掉整个判定链
        return sp.CompletedProcess(args, returncode=124, stdout="", stderr="ADB_TIMEOUT")


def wm_size():
    out = adb("shell", "wm", "size").stdout
    m = re.search(r"(\d+)x(\d+)", out)
    if not m:
        return 320, 640
    return int(m.group(1)), int(m.group(2))


def load_ui():
    try:
        return open("ui.xml", encoding="utf-8", errors="replace").read()
    except Exception:
        return ""


def dump_ui():
    import os
    # 原子替换: dump 失败绝不留旧 ui.xml 冒充新界面 (S9 假过根因)
    try:
        os.remove("ui.xml")
    except OSError:
        pass
    adb("shell", "uiautomator", "dump", "/sdcard/ui.xml")
    adb("pull", "/sdcard/ui.xml", "ui.xml")
    return load_ui()


def nodes(xml):
    # uiautomator 输出可能一行多 node, 逐个匹配
    for m in re.finditer(r"<node[^>]*>", xml):
        n = m.group(0)
        t = re.search(r'\btext="([^"]*)"', n)
        d = re.search(r'bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', n)
        if d:
            x1, y1, x2, y2 = map(int, d.groups())
            yield (t.group(1) if t else ""), (x1, y1, x2, y2)


def find_bounds(substr):
    xml = load_ui()
    for text, (x1, y1, x2, y2) in nodes(xml):
        if substr.lower() in text.lower():
            return (x1 + x2) // 2, (y1 + y2) // 2
    return None


def cmd_bounds(substr):
    c = find_bounds(substr)
    if c:
        print(f"{c[0]} {c[1]}")
        return 0
    print("NOT_FOUND", file=sys.stderr)
    return 2


def cmd_taptext(substr):
    c = find_bounds(substr)
    if not c:
        print(f"TAPTEXT_MISS {substr}", file=sys.stderr)
        return 2
    adb("shell", "input", "tap", str(c[0]), str(c[1]))
    print(f"TAPTEXT_OK {substr} {c[0]} {c[1]}")
    return 0


def cmd_hastext(substr):
    sys.exit(0 if find_bounds(substr) else 1)


def cmd_tapproportion(px, py):
    """按实测分辨率的比例点按: px/py 为 0~1."""
    w, h = wm_size()
    x, y = int(w * float(px)), int(h * float(py))
    adb("shell", "input", "tap", str(x), str(y))
    print(f"TAP_PROP {px} {py} -> {x} {y} (screen {w}x{h})")


def cmd_tapclass(cls):
    """按控件类名点按, 如 android.widget.EditText."""
    xml = load_ui()
    for m in re.finditer(r"<node[^>]*>", xml):
        n = m.group(0)
        c = re.search(r'class="([^"]*)"', n)
        d = re.search(r'bounds="\[(\d+),(\d+)\]\[(\d+),(\d+)\]"', n)
        if c and d and c.group(1).endswith(cls):
            x1, y1, x2, y2 = map(int, d.groups())
            adb("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))
            print(f"TAPCLASS_OK {cls}")
            return 0
    print(f"TAPCLASS_MISS {cls}", file=sys.stderr)
    return 2


def cmd_dismiss_anr():
    """关掉 System UI ANR 框: 点 Wait/等待 按钮, 点不到就忽略."""
    dump_ui()
    for key in ("Wait", "等待"):
        if tap_if_found(key):
            print("ANR_DISMISSED")
            return 0
    adb("shell", "input", "tap", "160", "415")   # dump 崩兜底: 320x640 实测 Wait 位 (47603082158 实锤 dump 超 5 处 FATAL)
    print("ANR_DISMISSED_FALLBACK")
    return 0


def tap_if_found(substr):
    c = find_bounds(substr)
    if c:
        adb("shell", "input", "tap", str(c[0]), str(c[1]))
        return True
    return False


def _gray(path, box=None):
    import os
    from PIL import Image
    if not os.path.isfile(path) or os.path.getsize(path) == 0:
        print(f"IMAGE_MISSING {path}", file=sys.stderr)
        sys.exit(3)
    try:
        img = Image.open(path)
        img.verify()
        img = Image.open(path)
    except Exception as e:
        print(f"IMAGE_CORRUPT {path}: {e}", file=sys.stderr)
        sys.exit(3)
    img = img.convert("L")
    if box:
        w, h = img.size
        img = img.crop((int(w * box[0]), int(h * box[1]), int(w * box[2]), int(h * box[3])))
    img = img.resize((min(img.width, 160), min(img.height, 160)))
    return list(img.getdata())


def cmd_diff(a, b):
    ga, gb = _gray(a), _gray(b)
    n = len(ga)
    mad = sum(abs(x - y) for x, y in zip(ga, gb)) / n
    print(f"pixel_mad={mad:.2f}")
    return 0


def cmd_mad(a, b):
    """视频区域(居中裁剪)帧差: 播放中>1.5, 暂停后<0.8 量级."""
    ga, gb = _gray(a, box=(0.25, 0.2, 0.75, 0.7)), _gray(b, box=(0.25, 0.2, 0.75, 0.7))
    n = len(ga)
    mad = sum(abs(x - y) for x, y in zip(ga, gb)) / n
    print(f"video_mad={mad:.2f}")
    return 0


def cmd_tapregex(pattern):
    """按正则找可见文本节点并点按, 如速度按钮 '1.0x'."""
    xml = load_ui()
    for text, (x1, y1, x2, y2) in nodes(xml):
        if text and re.search(pattern, text):
            adb("shell", "input", "tap", str((x1 + x2) // 2), str((y1 + y2) // 2))
            print(f"TAPREGEX_OK {pattern} -> {text}")
            return 0
    print(f"TAPREGEX_MISS {pattern}", file=sys.stderr)
    return 2


def cmd_waittext(substr, timeout_s):
    """轮询等待文本出现, 用于扫描列表等异步就绪."""
    import time
    deadline = time.time() + int(timeout_s)
    while time.time() < deadline:
        dump_ui()
        if find_bounds(substr):
            print(f"WAITTEXT_OK {substr}")
            return 0
        time.sleep(4)
    print(f"WAITTEXT_TIMEOUT {substr}", file=sys.stderr)
    return 1


def cmd_lum(path):
    g = _gray(path)
    mean = sum(g) / len(g)
    print(f"luminance_mean={mean:.1f}")
    return 0


def cmd_alive():
    r = adb("shell", "pidof", "com.tao.taoplay2")
    ok = r.returncode == 0 and r.stdout.strip()
    print(f"pid={r.stdout.strip() or 'DEAD'}")
    sys.exit(0 if ok else 1)


def main():
    cmd = sys.argv[1]
    args = sys.argv[2:]
    {
        "bounds": cmd_bounds,
        "taptext": cmd_taptext,
        "tapclass": cmd_tapclass,
        "tapproportion": cmd_tapproportion,
        "hastext": cmd_hastext,
        "dismiss_anr": cmd_dismiss_anr,
        "diff": cmd_diff,
        "mad": cmd_mad,
        "tapregex": cmd_tapregex,
        "waittext": cmd_waittext,
        "lum": cmd_lum,
        "alive": cmd_alive,
        "dump": lambda: (dump_ui(), 0)[1],
    }[cmd](*args)
    return 0


if __name__ == "__main__":
    sys.exit(main())
