# -*- coding: utf-8 -*-
# v3：反旋转 + 左缘锚定 + 宽度归一（右缘钉死）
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

def safe_bbox(img):
    try:
        b = img.getchannel("A").getbbox()
        if b is None:
            return None
        return tuple(int(v) for v in b)
    except Exception:
        return None

def com_x_y(img, y_from, y_to):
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

def rotated_frames(sign):
    out = []
    for f, b in zip(raws, boxes):
        hy0, hy1 = b[1], b[1] + (b[3] - b[1]) // 2
        fy0 = b[3] - int((b[3] - b[1]) * 0.15)
        hx, hy = com_x_y(f, hy0, hy1)
        fx, fy = com_x_y(f, fy0, b[3])
        if hx is None or fx is None:
            out.append(f.copy()); continue
        lean = math.degrees(math.atan2(hx - fx, max(1, fy - hy)))
        if lean != lean or abs(lean) > 45:   # NaN/异常值防呆
            lean = 0.0
        out.append(f.rotate(sign * lean, center=(fx, fy), resample=Image.BICUBIC))
    return out

def measure(frames):
    ws, hs, xs = [], [], []
    for f in frames:
        b = safe_bbox(f)
        if b is None:
            continue
        ws.append(b[2] - b[0]); hs.append(b[3] - b[1]); xs.append(b[0])
    return ws, hs, xs

cands = {}
for sign in (+1, -1):
    frames = rotated_frames(sign)
    ws, hs, _ = measure(frames)
    cands[sign] = (statistics.pstdev(ws), statistics.pstdev(hs), frames)
    print("sign=%+d 宽σ=%.2f 高σ=%.2f" % (sign, cands[sign][0], cands[sign][1]))
best = min(cands, key=lambda k: cands[k][0])
frames = cands[best][2]

bb = [safe_bbox(f) for f in frames]
bb = [b if b else (2150, 0, 2151, 1) for b in bb]   # 兜底
med_w = int(statistics.median(b[2] - b[0] for b in bb))
med_x = int(statistics.median(b[0] for b in bb))
print("中位宽=%d 中位左缘=%d" % (med_w, med_x))

final = []
for f, b in zip(frames, bb):
    char = f.crop((b[0], b[1], b[2], b[3]))
    char = char.resize((med_w, char.size[1]), Image.LANCZOS)   # x 归一到中位宽（±3% 微拉伸不可见）
    canvas = Image.new("RGBA", f.size, (0, 0, 0, 0))
    canvas.paste(char, (med_x, b[1]), char)
    final.append(canvas)

final[0].info["duration"] = 40
final[0].save(DST, save_all=True, append_images=final[1:], duration=40, loop=0, disposal=2)

im2 = Image.open(DST)
obs = [safe_bbox(fr.convert("RGBA")) for fr in ImageSequence.Iterator(im2)]
ows = [b[2] - b[0] for b in obs]
print("最终: 宽 集合=%s (σ=%.2f) 帧数=%d" % (sorted(set(ows)), statistics.pstdev(ows), len(obs)))
