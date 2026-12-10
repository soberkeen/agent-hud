# -*- coding: utf-8 -*-
# v2 痴呆稳定化：从原始素材出发，反旋转消除倾斜摇摆 + 脚底锚定消除平移
#   1) 每帧估计倾角：上半区 alpha 质心相对脚底质心的水平偏移
#   2) 符号自动试错：选使帧间宽度方差最小的旋转方向
#   3) 脚底质心水平对齐中位数（消平移）
import math, statistics
from PIL import Image, ImageSequence

SRC = r"assets\anim-df-daze.gif"
DST = r"assets\anim-df-daze.gif"

im = Image.open(SRC)
delays, raws = [], []
for fr in ImageSequence.Iterator(im):
    delays.append(fr.info.get("duration", 40) or 40)
    raws.append(fr.convert("RGBA"))

boxes = [f.getchannel("A").getbbox() for f in raws]

def com_x_y(img, y_from, y_to):
    """区域 alpha 质心"""
    a = img.getchannel("A").crop((0, y_from, img.size[0], y_to))
    px = a.load()
    W, H = a.size
    sx = sy = tot = 0
    for yy in range(H):
        for xx in range(W):
            v = px[xx, yy]
            if v > 0:
                sx += xx; sy += yy; tot += 1
    return (sx / tot, (sy / tot) + y_from) if tot else (None, None)

def measure(frames):
    ws, hs, fxs = [], [], []
    for f in frames:
        b = f.getchannel("A").getbbox()
        ws.append(b[2] - b[0]); hs.append(b[3] - b[1]); fxs.append(b[0])
    return ws, hs, fxs

def rotated_frames(sign):
    out = []
    for f, b in zip(raws, boxes):
        # 上半区质心（头部方向）
        hx, hy = com_x_y(f, b[1], b[1] + (b[3] - b[1]) // 2)
        # 脚底质心（底部 15%）
        fx, fy = com_x_y(f, b[3] - int((b[3] - b[1]) * 0.15), b[3])
        if hx is None or fx is None:
            out.append(f); continue
        lean = math.degrees(math.atan2(hx - fx, max(1, fy - hy)))
        out.append(f.rotate(sign * lean, center=(fx, fy), resample=Image.BICUBIC))
    return out

# 符号试错：两种旋转方向各测宽度标准差，取小者
cands = {}
for sign in (+1, -1):
    ws, hs, _ = measure(rotated_frames(sign))
    cands[sign] = (statistics.pstdev(ws), statistics.pstdev(hs), ws, hs)
    print("sign=%+d 宽度σ=%.2f 高度σ=%.2f 宽范围=%d..%d" % (sign, cands[sign][0], cands[sign][1], min(ws), max(ws)))
best_sign = min(cands, key=lambda k: cands[k][0])
frames = rotated_frames(best_sign)
ws, hs, fxs = measure(frames)
print("选定 sign=%+d" % best_sign)

# 脚底水平对齐：每帧 bbox 左缘对齐中位数（消残余平移）
med_x = statistics.median(fxs)
final = []
for f, b in zip(frames, [f.getchannel("A").getbbox() for f in frames]):
    dx = round(med_x - b[0])
    if dx:
        canvas = Image.new("RGBA", f.size, (0, 0, 0, 0))
        canvas.paste(f, (dx, 0), f)
        final.append(canvas)
    else:
        final.append(f)

# 保存：统一 40ms
final[0].info["duration"] = 40
final[0].save(DST, save_all=True, append_images=final[1:], duration=40, loop=0, disposal=2)

# 验证
im2 = Image.open(DST)
out_boxes = [fr.convert("RGBA").getchannel("A").getbbox() for fr in ImageSequence.Iterator(im2)]
out_w = [b[2] - b[0] for b in out_boxes]
out_h = [b[3] - b[1] for b in out_boxes]
out_x = [b[0] for b in out_boxes]
print("稳定化后: 宽 σ=%.2f 范围=%d..%d | 高 σ=%.2f 范围=%d..%d | 左缘 σ=%.2f" % (
    statistics.pstdev(out_w), min(out_w), max(out_w),
    statistics.pstdev(out_h), min(out_h), max(out_h), statistics.pstdev(out_x)))
print("帧数:", len(out_boxes))
