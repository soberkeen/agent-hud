# -*- coding: utf-8 -*-
# 痴呆 GIF 摇摆稳定化：逐帧按高度归一化角色尺寸、头顶锚定，消除规律性"心跳"脉冲
# 表情（眩晕脸）与循环时长保留；原始文件在 git 历史可随时还原
from PIL import Image, ImageSequence

SRC = r"assets\anim-df-daze.gif"
DST = r"assets\anim-df-daze.gif"

im = Image.open(SRC)
delays = []
raws = []
for fr in ImageSequence.Iterator(im):
    delays.append(fr.info.get("duration", 40))
    raws.append(fr.convert("RGBA"))

# 1) 每帧 alpha 包围盒
boxes = []
for fr in raws:
    a = fr.getchannel("A")
    boxes.append(a.getbbox())
heights = [b[3] - b[1] for b in boxes]
ref_h = sorted(heights)[len(heights) // 2]          # 参考高度 = 中位数
ref_cx = sum((b[0] + b[2]) / 2 for b in boxes) / len(boxes)   # 参考水平中心 = 各帧中心均值
ref_top = sorted(b[1] for b in boxes)[len(boxes) // 2]        # 参考头顶 = 中位数

print("参考: 高=%d 中心x=%.1f 头顶y=%d" % (ref_h, ref_cx, ref_top))

# 2) 逐帧：按高度缩放到参考值，头顶对齐参考线，水平中心对齐参考中心
out_frames = []
for fr, box in zip(raws, boxes):
    x0, y0, x1, y1 = box
    fw, fh = x1 - x0, y1 - y0
    sc = ref_h / max(1, fh)
    char = fr.crop(box)
    nw, nh = max(1, round(fw * sc)), max(1, round(fh * sc))
    char = char.resize((nw, nh), Image.LANCZOS)
    canvas = Image.new("RGBA", raws[0].size, (0, 0, 0, 0))
    px = round(ref_cx - nw / 2)
    py = round(ref_top + (y0 - boxes[0][1]) * 0)   # 头顶统一贴参考线
    canvas.paste(char, (px, py), char)
    out_frames.append(canvas)

# 3) 重编码 GIF（全帧 256x256，40ms，disposal=2 逐帧独立）
out_frames[0].save(
    DST, save_all=True, append_images=out_frames[1:],
    duration=delays, loop=0, disposal=2,
)

# 4) 回读验证：新文件所有帧 bbox 应完全一致
im2 = Image.open(DST)
new_boxes = []
for fr in ImageSequence.Iterator(im2):
    new_boxes.append(fr.convert("RGBA").getchannel("A").getbbox())
widths = sorted(set(b[2] - b[0] for b in new_boxes))
heights2 = sorted(set(b[3] - b[1] for b in new_boxes))
tops = sorted(set(b[1] for b in new_boxes))
print("稳定化后: 帧数=%d 宽度集合=%s 高度集合=%s 头顶集合=%s" % (
    len(new_boxes), widths[:4], heights2[:4], tops[:4]))
