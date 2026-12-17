"""生成「光学平台」应用图标（移植自现有网站 assets/make_icon.py，设计不变）。

用法：python tools/make_icon.py
产物：
  src/OpticalBench.App/Assets/AppIcon.ico   多尺寸（256/128/64/48/32/24/16），WinUI 应用图标
  src/OpticalBench.App/Assets/icon.png      512 预览

设计：北大红圆角底 + 半透明双凸透镜 + 三条平行入射光会聚到焦点。
"""
import math
from pathlib import Path

from PIL import Image, ImageDraw, ImageFilter

S = 2048  # 工作分辨率，画完再缩小做抗锯齿
OUT = Path(__file__).resolve().parent.parent / "src" / "OpticalBench.App" / "Assets"
SIZES = [256, 128, 64, 48, 32, 24, 16]


def rounded_mask(size: int, radius: int) -> Image.Image:
    m = Image.new("L", (size, size), 0)
    ImageDraw.Draw(m).rounded_rectangle([0, 0, size - 1, size - 1], radius=radius, fill=255)
    return m


def vertical_gradient(size: int, top, bottom) -> Image.Image:
    g = Image.new("RGB", (1, size))
    px = g.load()
    for y in range(size):
        t = y / (size - 1)
        px[0, y] = tuple(round(top[i] + (bottom[i] - top[i]) * t) for i in range(3))
    return g.resize((size, size))


def lens_polygon(cx: float, cy: float, h: float, t: float, n: int = 240):
    """双凸透镜 = 两段等半径圆弧的交集。h=半高，t=中心厚度。"""
    r = (h * h + t * t / 4) / t
    left, right = [], []
    for i in range(n + 1):
        y = -h + 2 * h * i / n
        x = math.sqrt(max(0.0, r * r - y * y)) - (r - t / 2)
        left.append((cx - x, cy + y))
        right.append((cx + x, cy + y))
    return left + right[::-1], r


def draw_icon() -> Image.Image:
    canvas = Image.new("RGBA", (S, S), (0, 0, 0, 0))

    # 1) 背景：北大红渐变 + 左上柔光
    bg = vertical_gradient(S, (178, 22, 26), (96, 6, 9)).convert("RGBA")
    glow = Image.new("L", (S, S), 0)
    ImageDraw.Draw(glow).ellipse([-S * 0.35, -S * 0.45, S * 0.78, S * 0.55], fill=90)
    glow = glow.filter(ImageFilter.GaussianBlur(S * 0.09))
    hl = Image.new("RGBA", (S, S), (255, 255, 255, 0))
    hl.putalpha(glow.point(lambda v: int(v * 0.30)))
    bg = Image.alpha_composite(bg, hl)
    canvas = Image.alpha_composite(canvas, bg)

    # 2) 光线：平行入射 → 透镜 → 会聚到焦点
    cx, cy = S * 0.40, S * 0.50
    h, t = S * 0.27, S * 0.085
    poly, r = lens_polygon(cx, cy, h, t)
    focus = (S * 0.785, S * 0.50)
    ray_w = int(S * 0.020)
    ray_col = (255, 214, 92, 255)
    rays = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    rd = ImageDraw.Draw(rays)
    for dy in (-0.17, 0.0, 0.17):
        y = cy + dy * S
        x_front = cx - (math.sqrt(max(0.0, r * r - (dy * S) ** 2)) - (r - t / 2))
        x0 = S * 0.055
        rd.line([(x0, y), (x_front, y)], fill=ray_col, width=ray_w)
        rd.line([(x_front, y), focus], fill=ray_col, width=ray_w)
        for p in ((x0, y), (x_front, y)):
            rd.ellipse([p[0] - ray_w / 2, p[1] - ray_w / 2, p[0] + ray_w / 2, p[1] + ray_w / 2], fill=ray_col)
    canvas = Image.alpha_composite(canvas, rays)

    # 3) 透镜：半透明玻璃 + 白色描边 + 高光
    lens = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ld = ImageDraw.Draw(lens)
    ld.polygon(poly, fill=(232, 244, 255, 165))
    ld.line(poly + [poly[0]], fill=(255, 255, 255, 235), width=int(S * 0.008), joint="curve")
    ld.line(
        [(cx - t * 0.20, cy - h * 0.52), (cx - t * 0.06, cy + h * 0.30)],
        fill=(255, 255, 255, 210), width=int(S * 0.012),
    )
    canvas = Image.alpha_composite(canvas, lens)

    # 4) 焦点：柔光晕 + 亮斑
    halo = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(halo).ellipse(
        [focus[0] - S * 0.085, focus[1] - S * 0.085, focus[0] + S * 0.085, focus[1] + S * 0.085],
        fill=(255, 236, 150, 170),
    )
    canvas = Image.alpha_composite(canvas, halo.filter(ImageFilter.GaussianBlur(S * 0.035)))
    d = ImageDraw.Draw(canvas)
    d.ellipse(
        [focus[0] - S * 0.027, focus[1] - S * 0.027, focus[0] + S * 0.027, focus[1] + S * 0.027],
        fill=(255, 250, 224, 255),
    )

    # 5) 统一裁成圆角
    canvas.putalpha(rounded_mask(S, int(S * 0.22)))
    return canvas


def main() -> None:
    OUT.mkdir(parents=True, exist_ok=True)
    master = draw_icon().resize((1024, 1024), Image.LANCZOS)
    master.resize((512, 512), Image.LANCZOS).save(OUT / "icon.png")
    frames = [master.resize((s, s), Image.LANCZOS) for s in SIZES]
    frames[0].save(OUT / "AppIcon.ico", format="ICO", sizes=[(s, s) for s in SIZES], append_images=frames[1:])
    with Image.open(OUT / "AppIcon.ico") as ico:
        print("AppIcon.ico 尺寸:", sorted(ico.info.get("sizes", [])))
    print("已生成:", OUT / "AppIcon.ico", OUT / "icon.png")


if __name__ == "__main__":
    main()
