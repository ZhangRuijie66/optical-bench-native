#!/usr/bin/env python3
# -*- coding: utf-8 -*-
"""
设计 token 生成器 —— 单一可信源。

输入（全部为已核实的外部来源，数值原样抄录，不做凭记忆的近似）：
  * Fluent 2 全局 token：微软官方 npm 包 @fluentui/tokens@1.0.0-alpha.25
      lib/global/colors.js           灰阶 grey[2..99]、white/black alpha
      lib/global/borderRadius.js     圆角
      lib/global/spacings.js         间距
      lib/global/strokeWidths.js     描边宽度
      lib/global/fonts.js            字号 / 行高 / 字重 / 字体栈
      lib/global/durations.js        动效时长
      lib/global/curves.js           动效曲线
      lib/utils/shadows.js           阴影合成公式
      lib/alias/lightColor.js        浅色语义映射
      lib/alias/darkColor.js         深色语义映射
      lib/global/colors.js           状态色（green / orange / cranberry）
  * 北大红标准色：北京大学视觉形象识别系统（VI 手册）与标识管理办公室 FAQ
      C0 M100 Y100 K45 / RGB(139,0,18) / Web #94070A
  * WCAG 2.2 AA：正文 >= 4.5:1、大字 >= 3:1、UI 控件与图形 >= 3:1

输出：
  docs/tokens.json                       机器可读 token（App 与文档共用）
  src/OpticalBench.App/Themes/Tokens.g.xaml   WinUI 主题资源字典（由本脚本生成，勿手改）

用法：python tools/build_tokens.py [--check]
  --check  只校验对比度与色阶，不写文件；任一条不达标则退出码 1
"""
from __future__ import annotations

import json
import math
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parent.parent

# --------------------------------------------------------------------------
# 1. Fluent 2 原始 token（抄录自 @fluentui/tokens@1.0.0-alpha.25）
# --------------------------------------------------------------------------

GREY = {
    "2": "#050505", "4": "#0a0a0a", "6": "#0f0f0f", "8": "#141414", "10": "#1a1a1a",
    "12": "#1f1f1f", "14": "#242424", "16": "#292929", "18": "#2e2e2e", "20": "#333333",
    "22": "#383838", "24": "#3d3d3d", "26": "#424242", "28": "#474747", "30": "#4d4d4d",
    "32": "#525252", "34": "#575757", "36": "#5c5c5c", "38": "#616161", "40": "#666666",
    "42": "#6b6b6b", "44": "#707070", "46": "#757575", "48": "#7a7a7a", "50": "#808080",
    "52": "#858585", "54": "#8a8a8a", "56": "#8f8f8f", "58": "#949494", "60": "#999999",
    "62": "#9e9e9e", "64": "#a3a3a3", "66": "#a8a8a8", "68": "#adadad", "70": "#b3b3b3",
    "72": "#b8b8b8", "74": "#bdbdbd", "76": "#c2c2c2", "78": "#c7c7c7", "80": "#cccccc",
    "82": "#d1d1d1", "84": "#d6d6d6", "86": "#dbdbdb", "88": "#e0e0e0", "90": "#e6e6e6",
    "92": "#ebebeb", "94": "#f0f0f0", "96": "#f5f5f5", "98": "#fafafa", "99": "#fcfcfc",
}
WHITE = "#ffffff"
BLACK = "#000000"

BORDER_RADIUS = {
    "None": "0", "Small": "2", "Medium": "4", "Large": "6", "XLarge": "8",
    "2XLarge": "12", "3XLarge": "16", "4XLarge": "24", "5XLarge": "32",
    "6XLarge": "40", "Circular": "10000",
}
SPACING = {
    "None": 0, "XXS": 2, "XS": 4, "SNudge": 6, "S": 8, "MNudge": 10,
    "M": 12, "L": 16, "XL": 20, "XXL": 24, "XXXL": 32,
}
STROKE_WIDTH = {"Thin": 1, "Thick": 2, "Thicker": 3, "Thickest": 4}
FONT_SIZE = {
    "Base100": 10, "Base200": 12, "Base300": 14, "Base400": 16, "Base500": 20,
    "Base600": 24, "Hero700": 28, "Hero800": 32, "Hero900": 40, "Hero1000": 68,
}
LINE_HEIGHT = {
    "Base100": 14, "Base200": 16, "Base300": 20, "Base400": 22, "Base500": 28,
    "Base600": 32, "Hero700": 36, "Hero800": 40, "Hero900": 52, "Hero1000": 92,
}
FONT_WEIGHT = {"Regular": 400, "Medium": 500, "Semibold": 600, "Bold": 700}
FONT_FAMILY = {
    "Base": "'Segoe UI', 'Segoe UI Web (West European)', -apple-system, BlinkMacSystemFont, Roboto, 'Helvetica Neue', sans-serif",
    "Monospace": "Consolas, 'Courier New', Courier, monospace",
    "Numeric": "Bahnschrift, 'Segoe UI', 'Segoe UI Web (West European)', -apple-system, BlinkMacSystemFont, Roboto, 'Helvetica Neue', sans-serif",
}
DURATION = {
    "UltraFast": 50, "Faster": 100, "Fast": 150, "Normal": 200,
    "Gentle": 250, "Slow": 300, "Slower": 400, "UltraSlow": 500,
}
CURVE = {
    "AccelerateMax": "0.9,0.1,1,0.2", "AccelerateMid": "1,0,1,1", "AccelerateMin": "0.8,0,0.78,1",
    "DecelerateMax": "0.1,0.9,0.2,1", "DecelerateMid": "0,0,0,1", "DecelerateMin": "0.33,0,0.1,1",
    "EasyEaseMax": "0.8,0,0.2,1", "EasyEase": "0.33,0,0.67,1", "Linear": "0,0,1,1",
}
SHADOW_SPEC = {
    "2": (0, 0, 2, 0, 1, 2), "4": (0, 0, 2, 0, 2, 4), "8": (0, 0, 2, 0, 4, 8),
    "16": (0, 0, 2, 0, 8, 16), "28": (0, 0, 8, 0, 14, 28), "64": (0, 0, 8, 0, 32, 64),
}

# 状态色（lib/global/colors.js：green=success、orange=warning、cranberry=danger）
STATUS = {
    "green": {
        "shade50": "#031403", "shade40": "#052505", "shade30": "#094509", "shade20": "#0c5e0c",
        "shade10": "#0e700e", "primary": "#107c10", "tint10": "#218c21", "tint20": "#359b35",
        "tint30": "#54b054", "tint40": "#9fd89f", "tint50": "#c9eac9", "tint60": "#f1faf1",
    },
    "orange": {
        "shade50": "#271002", "shade40": "#4a1e04", "shade30": "#8a3707", "shade20": "#bc4b09",
        "shade10": "#de590b", "primary": "#f7630c", "tint10": "#f87528", "tint20": "#f98845",
        "tint30": "#faa06b", "tint40": "#fdcfb4", "tint50": "#fee5d7", "tint60": "#fff9f5",
    },
    "cranberry": {
        "shade50": "#200205", "shade40": "#3b0509", "shade30": "#6e0811", "shade20": "#960b18",
        "shade10": "#b10e1c", "primary": "#c50f1f", "tint10": "#cc2635", "tint20": "#d33f4c",
        "tint30": "#dc626d", "tint40": "#eeacb2", "tint50": "#f6d1d5", "tint60": "#fdf3f4",
    },
}

# 浅色语义映射（lib/alias/lightColor.js）
LIGHT_ALIAS = {
    "NeutralForeground1": ("grey", "14"), "NeutralForeground2": ("grey", "26"),
    "NeutralForeground3": ("grey", "38"), "NeutralForeground4": ("grey", "44"),
    "NeutralForegroundDisabled": ("grey", "74"),
    "NeutralBackground1": ("white", None), "NeutralBackground1Hover": ("grey", "96"),
    "NeutralBackground1Pressed": ("grey", "88"), "NeutralBackground1Selected": ("grey", "92"),
    "NeutralBackground2": ("grey", "98"), "NeutralBackground3": ("grey", "96"),
    "NeutralBackground4": ("grey", "94"), "NeutralBackground5": ("grey", "92"),
    "NeutralBackground6": ("grey", "90"), "NeutralCardBackground": ("grey", "98"),
    "NeutralCardBackgroundHover": ("white", None),
    "NeutralStrokeAccessible": ("grey", "38"), "NeutralStroke1": ("grey", "82"),
    "NeutralStroke2": ("grey", "88"), "NeutralStroke3": ("grey", "94"),
    "NeutralStrokeSubtle": ("grey", "88"), "NeutralStrokeDisabled": ("grey", "88"),
    "NeutralShadowAmbient": ("rgba", "0,0,0,0.12"), "NeutralShadowKey": ("rgba", "0,0,0,0.14"),
}
# 深色语义映射（lib/alias/darkColor.js）
DARK_ALIAS = {
    "NeutralForeground1": ("white", None), "NeutralForeground2": ("grey", "84"),
    "NeutralForeground3": ("grey", "68"), "NeutralForeground4": ("grey", "60"),
    "NeutralForegroundDisabled": ("grey", "36"),
    "NeutralBackground1": ("grey", "16"), "NeutralBackground1Hover": ("grey", "24"),
    "NeutralBackground1Pressed": ("grey", "12"), "NeutralBackground1Selected": ("grey", "22"),
    "NeutralBackground2": ("grey", "12"), "NeutralBackground3": ("grey", "8"),
    "NeutralBackground4": ("grey", "4"), "NeutralBackground5": ("black", None),
    "NeutralBackground6": ("grey", "20"), "NeutralCardBackground": ("grey", "20"),
    "NeutralCardBackgroundHover": ("grey", "24"),
    "NeutralStrokeAccessible": ("grey", "68"), "NeutralStroke1": ("grey", "40"),
    "NeutralStroke2": ("grey", "32"), "NeutralStroke3": ("grey", "24"),
    "NeutralStrokeSubtle": ("grey", "4"), "NeutralStrokeDisabled": ("grey", "26"),
    "NeutralShadowAmbient": ("rgba", "0,0,0,0.24"), "NeutralShadowKey": ("rgba", "0,0,0,0.28"),
}

# 品牌色在浅/深主题里的角色映射（lightColor.js / darkColor.js 的 brand[...] 档位）
BRAND_ROLES_LIGHT = {
    "BrandBackground": 80, "BrandBackgroundHover": 70, "BrandBackgroundPressed": 40,
    "BrandBackgroundSelected": 60, "CompoundBrandBackground": 80,
    "CompoundBrandBackgroundHover": 70, "CompoundBrandBackgroundPressed": 60,
    "BrandForeground1": 80, "BrandForeground2": 70, "BrandForegroundLink": 70,
    "BrandBackground2": 160, "BrandBackground2Hover": 150, "BrandBackground2Pressed": 130,
    "BrandStroke1": 80, "BrandStroke2": 140, "BrandStroke2Contrast": 140,
}
BRAND_ROLES_DARK = {
    "BrandBackground": 70, "BrandBackgroundHover": 80, "BrandBackgroundPressed": 40,
    "BrandBackgroundSelected": 60, "CompoundBrandBackground": 100,
    "CompoundBrandBackgroundHover": 110, "CompoundBrandBackgroundPressed": 90,
    "BrandForeground1": 100, "BrandForeground2": 110, "BrandForegroundLink": 100,
    "BrandBackground2": 20, "BrandBackground2Hover": 40, "BrandBackground2Pressed": 10,
    "BrandStroke1": 100, "BrandStroke2": 50, "BrandStroke2Contrast": 50,
}

# --------------------------------------------------------------------------
# 2. 颜色数学：sRGB <-> OKLab/OKLCH、WCAG 对比度
# --------------------------------------------------------------------------


def hex_to_rgb(h: str) -> tuple[float, float, float]:
    h = h.lstrip("#")
    return tuple(int(h[i:i + 2], 16) / 255.0 for i in (0, 2, 4))  # type: ignore[return-value]


def rgb_to_hex(rgb: tuple[float, float, float]) -> str:
    return "#" + "".join(f"{max(0, min(255, round(c * 255))):02x}" for c in rgb)


def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def linear_to_srgb(c: float) -> float:
    c = max(0.0, min(1.0, c))
    return 12.92 * c if c <= 0.0031308 else 1.055 * (c ** (1 / 2.4)) - 0.055


def relative_luminance(hex_color: str) -> float:
    r, g, b = (srgb_to_linear(c) for c in hex_to_rgb(hex_color))
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def contrast_ratio(fg: str, bg: str) -> float:
    a, b = relative_luminance(fg), relative_luminance(bg)
    hi, lo = max(a, b), min(a, b)
    return (hi + 0.05) / (lo + 0.05)


def rgb_to_oklab(rgb: tuple[float, float, float]) -> tuple[float, float, float]:
    r, g, b = (srgb_to_linear(c) for c in rgb)
    l = 0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * b
    m = 0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * b
    s = 0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * b
    l_, m_, s_ = (math.copysign(abs(v) ** (1 / 3), v) for v in (l, m, s))
    return (
        0.2104542553 * l_ + 0.7936177850 * m_ - 0.0040720468 * s_,
        1.9779984951 * l_ - 2.4285922050 * m_ + 0.4505937099 * s_,
        0.0259040371 * l_ + 0.7827717662 * m_ - 0.8086757660 * s_,
    )


def oklab_to_rgb(lab: tuple[float, float, float]) -> tuple[float, float, float]:
    L, a, b = lab
    l_ = L + 0.3963377774 * a + 0.2158037573 * b
    m_ = L - 0.1055613458 * a - 0.0638541728 * b
    s_ = L - 0.0894841775 * a - 1.2914855480 * b
    l, m, s = (v ** 3 for v in (l_, m_, s_))
    return (
        linear_to_srgb(4.0767416621 * l - 3.3077115913 * m + 0.2309699292 * s),
        linear_to_srgb(-1.2684380046 * l + 2.6097574011 * m - 0.3413193965 * s),
        linear_to_srgb(-0.0041960863 * l - 0.7034186147 * m + 1.7076147010 * s),
    )


def in_gamut(rgb: tuple[float, float, float], eps: float = 1e-4) -> bool:
    return all(-eps <= c <= 1 + eps for c in rgb)


def oklch_to_hex(L: float, C: float, h_deg: float) -> str:
    """OKLCH -> sRGB，色度超出 gamut 时按比例降色度直到可显示。"""
    h = math.radians(h_deg)
    c = C
    for _ in range(64):
        rgb = oklab_to_rgb((L, c * math.cos(h), c * math.sin(h)))
        if in_gamut(rgb):
            return rgb_to_hex(rgb)
        c *= 0.97
    return rgb_to_hex(oklab_to_rgb((L, 0.0, 0.0)))


def hex_to_oklch(hex_color: str) -> tuple[float, float, float]:
    L, a, b = rgb_to_oklab(hex_to_rgb(hex_color))
    C = math.hypot(a, b)
    h = math.degrees(math.atan2(b, a)) % 360.0
    return L, C, h


# --------------------------------------------------------------------------
# 3. 北大红品牌色阶（10..160，档位语义与 Fluent brand 档一致）
# --------------------------------------------------------------------------

PKU_RED = "#94070a"  # 官方 Web 值（VI 手册 A7 / 标识办 FAQ）
BRAND_STEPS = [10, 20, 30, 40, 50, 60, 70, 80, 90, 100, 110, 120, 130, 140, 150, 160]


def luminance_from_rgb(rgb: tuple[float, float, float]) -> float:
    r, g, b = (srgb_to_linear(max(0.0, min(1.0, c))) for c in rgb)
    return 0.2126 * r + 0.7152 * g + 0.0722 * b


def oklch_for_luminance(target: float, chroma: float, hue_deg: float) -> str:
    """固定色相与色度，二分 OKLab L 使相对亮度命中 target；色度超 gamut 时由 oklch_to_hex 收敛。"""
    h = math.radians(hue_deg)
    lo, hi = 0.0, 1.0
    for _ in range(48):
        mid = (lo + hi) / 2
        rgb = oklab_to_rgb((mid, chroma * math.cos(h), chroma * math.sin(h)))
        if luminance_from_rgb(rgb) < target:
            lo = mid
        else:
            hi = mid
    return oklch_to_hex((lo + hi) / 2, chroma, hue_deg)


# 各档位的目标相对亮度（relative luminance）。80 档固定为北大红官方值本身。
# 亮端按「深色主题下 brand[100]/[110] 要当文字用」反推：
#   深色主表面 #292929 的相对亮度≈0.0223，正文 4.5:1 要求前景亮度 ≥ 0.275。
BRAND_LUMINANCE = {
    10: 0.0030, 20: 0.0065, 30: 0.0120, 40: 0.0200, 50: 0.0300, 60: 0.0420, 70: 0.0520,
    90: 0.1100, 100: 0.2900, 110: 0.3600, 120: 0.4400, 130: 0.5300,
    140: 0.6300, 150: 0.7300, 160: 0.8400,
}
# 各档位的色度系数（两端收敛，避免荧光感与发灰）
BRAND_CHROMA_FACTOR = {
    10: 0.45, 20: 0.58, 30: 0.70, 40: 0.80, 50: 0.88, 60: 0.94, 70: 0.98,
    80: 1.00, 90: 0.98, 100: 0.92, 110: 0.86, 120: 0.78, 130: 0.68,
    140: 0.56, 150: 0.42, 160: 0.28,
}


def build_brand_ramp(base: str = PKU_RED) -> dict[int, str]:
    """
    以北大红为 80 档锚点生成 16 档品牌色阶：
      * 80 档 = 官方色值本身（不改动，保证品牌色准确）
      * 其余档位按目标相对亮度生成，色相全程锁定为北大红的 OKLCH 色相
      * 亮端亮度按「深色主题下 100/110 档要当文字用（≥4.5:1）」反推
    """
    _L0, C0, h0 = hex_to_oklch(base)
    ramp: dict[int, str] = {80: base.lower()}
    for step in BRAND_STEPS:
        if step == 80:
            continue
        ramp[step] = oklch_for_luminance(
            BRAND_LUMINANCE[step], C0 * BRAND_CHROMA_FACTOR[step], h0)
    return ramp


# --------------------------------------------------------------------------
# 4. 3D 场景配色（不在 Fluent 体系内，由本项目定义并同样做对比度校验）
# --------------------------------------------------------------------------

SCENE = {
    "light": {
        "ViewportBackground": "#f5f6f8",
        "TableTop": "#c3c9d1",
        "TableEdge": "#a9b0ba",
        "TableHole": "#7d8590",
        "MountAnodized": "#2b2f36",
        "MountSteel": "#9aa3ad",
        "MountBrass": "#b08d4f",
        "GlassTint": "#9fd4f0",
        "MirrorCoating": "#c9d3de",
        "ScreenWhite": "#ffffff",
        "SelectionOutline": PKU_RED,
    },
    "dark": {
        "ViewportBackground": "#101214",
        "TableTop": "#1b1e22",
        "TableEdge": "#2a2e34",
        "TableHole": "#0c0e10",
        "MountAnodized": "#3d434b",
        "MountSteel": "#7d8794",
        "MountBrass": "#8f7240",
        "GlassTint": "#7fc4ea",
        "MirrorCoating": "#aab6c4",
        "ScreenWhite": "#e8eaee",
        "SelectionOutline": "#e0565c",
    },
}


# --------------------------------------------------------------------------
# 5. 对比度校验（WCAG 2.2 AA）
# --------------------------------------------------------------------------

# 校验口径按 WCAG 2.2 分类：
#   text      正文文字        >= 4.5:1（SC 1.4.3）
#   control   控件边框/图形   >= 3:1  （SC 1.4.11）
#   scene3d   3D 物体与台面   >= 1.4:1（项目自定：靠明暗+边缘着色区分，不适用 WCAG 文字口径）
#   decorative 装饰性分隔线/底色填充 —— 仅记录，不设阈值（不承载信息）
#   disabled  禁用态文字      —— WCAG 1.4.3 明确豁免（inactive component），仅记录
PAIRS: list[dict] = []
for _theme in ("light", "dark"):
    PAIRS += [
        {"theme": _theme, "kind": "text", "label": "正文 / 主表面", "fg": "NeutralForeground1", "bg": "NeutralBackground1", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "次要文字 / 主表面", "fg": "NeutralForeground2", "bg": "NeutralBackground1", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "三级文字 / 主表面", "fg": "NeutralForeground3", "bg": "NeutralBackground1", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "正文 / 卡片", "fg": "NeutralForeground1", "bg": "NeutralCardBackground", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "次要文字 / 卡片", "fg": "NeutralForeground2", "bg": "NeutralCardBackground", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "正文 / 选中底", "fg": "NeutralForeground1", "bg": "BrandBackground2", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "白字 / 品牌按钮", "fg": "ON_BRAND", "bg": "BrandBackground", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "白字 / 品牌按钮悬停", "fg": "ON_BRAND", "bg": "BrandBackgroundHover", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "白字 / 品牌按钮按下", "fg": "ON_BRAND", "bg": "BrandBackgroundPressed", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "白字 / 品牌按钮选中", "fg": "ON_BRAND", "bg": "BrandBackgroundSelected", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "品牌链接 / 主表面", "fg": "BrandForegroundLink", "bg": "NeutralBackground1", "need": 4.5},
        {"theme": _theme, "kind": "text", "label": "品牌前景1 / 主表面", "fg": "BrandForeground1", "bg": "NeutralBackground1", "need": 4.5},
        {"theme": _theme, "kind": "control", "label": "控件描边 / 主表面", "fg": "NeutralStrokeAccessible", "bg": "NeutralBackground1", "need": 3.0},
        {"theme": _theme, "kind": "control", "label": "选中描边(品牌) / 主表面", "fg": "BrandStroke1", "bg": "NeutralBackground1", "need": 3.0},
        {"theme": _theme, "kind": "control", "label": "3D 选中描边 / 视口背景", "fg": "SelectionOutline", "bg": "ViewportBackground", "need": 3.0},
        {"theme": _theme, "kind": "scene3d", "label": "结构件 / 台面", "fg": "MountAnodized", "bg": "TableTop", "need": 1.4},
        {"theme": _theme, "kind": "scene3d", "label": "光屏 / 台面", "fg": "ScreenWhite", "bg": "TableTop", "need": 1.4},
        {"theme": _theme, "kind": "decorative", "label": "分隔细描边 / 主表面", "fg": "NeutralStroke1", "bg": "NeutralBackground1", "need": None},
        {"theme": _theme, "kind": "decorative", "label": "品牌细描边 / 主表面", "fg": "BrandStroke2", "bg": "NeutralBackground1", "need": None},
        {"theme": _theme, "kind": "decorative", "label": "选中底填充 / 主表面", "fg": "BrandBackground2", "bg": "NeutralBackground1", "need": None},
        {"theme": _theme, "kind": "disabled", "label": "禁用文字 / 主表面", "fg": "NeutralForegroundDisabled", "bg": "NeutralBackground1", "need": None},
    ]


def resolve(theme: str, name: str, ramp: dict[int, str]) -> str:
    """把语义名解析成具体色值。"""
    alias = LIGHT_ALIAS if theme == "light" else DARK_ALIAS
    brand_roles = BRAND_ROLES_LIGHT if theme == "light" else BRAND_ROLES_DARK
    if name == "ON_BRAND":
        return WHITE
    if name in brand_roles:
        return ramp[brand_roles[name]]
    if name in alias:
        kind, key = alias[name]
        if kind == "grey":
            return GREY[key]
        if kind == "white":
            return WHITE
        if kind == "black":
            return BLACK
        if kind == "rgba":
            return f"rgba({key})"
        raise ValueError(f"无法解析 {name}")
    if name in SCENE[theme]:
        return SCENE[theme][name]
    raise KeyError(f"未知 token：{name}（主题 {theme}）")


def build_tokens() -> dict:
    ramp = build_brand_ramp()
    tokens = {
        "meta": {
            "fluentTokensPackage": "@fluentui/tokens@1.0.0-alpha.25",
            "pkuRed": PKU_RED,
            "pkuRedSource": "北京大学视觉形象识别系统 VI 手册 A7 / 标识管理办公室 FAQ（C0 M100 Y100 K45, RGB 139,0,18, Web #94070A）",
            "wcag": "WCAG 2.2 AA：正文 4.5:1、大字 3:1、UI 控件与图形 3:1",
            "generatedBy": "tools/build_tokens.py",
        },
        "grey": GREY,
        "brand": {str(k): v for k, v in sorted(ramp.items())},
        "borderRadius": BORDER_RADIUS,
        "spacing": SPACING,
        "strokeWidth": STROKE_WIDTH,
        "fontSize": FONT_SIZE,
        "lineHeight": LINE_HEIGHT,
        "fontWeight": FONT_WEIGHT,
        "fontFamily": FONT_FAMILY,
        "duration": DURATION,
        "curve": CURVE,
        "shadowSpec": {k: list(v) for k, v in SHADOW_SPEC.items()},
        "status": STATUS,
        "scene": SCENE,
        "alias": {"light": {}, "dark": {}},
    }
    for theme in ("light", "dark"):
        for name in list(LIGHT_ALIAS) + list(BRAND_ROLES_LIGHT):
            tokens["alias"][theme][name] = resolve(theme, name, ramp)
        for name in SCENE[theme]:
            tokens["alias"][theme][name] = SCENE[theme][name]
    return tokens


def check(tokens: dict) -> tuple[bool, list[dict]]:
    ramp = {int(k): v for k, v in tokens["brand"].items()}
    rows: list[dict] = []
    ok = True
    for p in PAIRS:
        theme = p["theme"]
        fg_hex = resolve(theme, p["fg"], ramp)
        bg_hex = resolve(theme, p["bg"], ramp)
        ratio = contrast_ratio(fg_hex, bg_hex)
        need = p["need"]
        passed = True if need is None else ratio >= need
        ok = ok and passed
        rows.append({
            "theme": theme, "kind": p["kind"], "pair": p["label"],
            "fg": fg_hex, "bg": bg_hex, "ratio": round(ratio, 2),
            "need": need, "pass": passed,
        })
    return ok, rows


def emit_xaml(tokens: dict) -> str:
    """
    生成 WinUI 主题资源字典：
      * 全局 token（间距/圆角/字号/字重/时长）放在根字典
      * 语义色放进 ThemeDictionaries 的 Light / Dark 子字典，同名 key 随主题自动解析
      * 每个语义色同时给出 Color 与 SolidColorBrush 两个 key（ObColorXxx / ObXxx）
    """
    lines = [
        "<!-- 由 tools/build_tokens.py 生成，请勿手改。",
        "     来源：@fluentui/tokens@1.0.0-alpha.25 + 北大红 #94070A + WCAG 2.2 AA -->",
        "<ResourceDictionary",
        '    xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"',
        '    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">',
        "",
        "    <ResourceDictionary.ThemeDictionaries>",
    ]

    for theme_key, theme in (("Light", "light"), ("Dark", "dark")):
        src = tokens["alias"][theme]
        lines += [f'        <ResourceDictionary x:Key="{theme_key}">']
        for name, hexv in src.items():
            if not hexv.startswith("#"):
                continue  # rgba 阴影不进 XAML，WinUI 侧用 ThemeShadow
            r, g, b = (int(hexv[i:i + 2], 16) for i in (1, 3, 5))
            lines.append(f'            <Color x:Key="ObColor{name}">#{r:02X}{g:02X}{b:02X}</Color>')
            lines.append(
                f'            <SolidColorBrush x:Key="Ob{name}" '
                f'Color="{{ThemeResource ObColor{name}}}" />')
        lines += ["        </ResourceDictionary>", ""]

    lines += ["    </ResourceDictionary.ThemeDictionaries>", "",
              "    <!-- 与主题无关的全局 token -->"]

    def add(key: str, value) -> None:
        lines.append(f'    <x:Double x:Key="{key}">{value}</x:Double>')

    for name, v in tokens["spacing"].items():
        add(f"ObSpacing{name}", v)
    for name, v in tokens["strokeWidth"].items():
        add(f"ObStroke{name}", v)
    for name, v in tokens["fontSize"].items():
        add(f"ObFontSize{name}", v)
    for name, v in tokens["lineHeight"].items():
        add(f"ObLineHeight{name}", v)
    for name, v in tokens["fontWeight"].items():
        add(f"ObFontWeight{name}", v)
    for name, v in tokens["duration"].items():
        add(f"ObDuration{name}", v)
    for name, v in tokens["borderRadius"].items():
        add(f"ObRadius{name}", v)

    lines += ["", "</ResourceDictionary>", ""]
    return "\n".join(lines)


def emit_csharp(tokens: dict) -> str:
    """
    生成 3D 场景配色（着色器不认 XAML 资源，必须走 C#）。
    输出 src/OpticalBench.Core/Theme/ScenePalette.g.cs
    """
    def color_struct(hexv: str) -> str:
        r, g, b = (int(hexv[i:i + 2], 16) for i in (1, 3, 5))
        return f"new({r / 255:.4f}f, {g / 255:.4f}f, {b / 255:.4f}f)"

    lines = [
        "// <auto-generated /> 由 tools/build_tokens.py 生成，请勿手改。",
        "// 来源：@fluentui/tokens@1.0.0-alpha.25 + 北大红 #94070A",
        "namespace OpticalBench.Core.Theme;",
        "",
        "/// <summary>3D 场景配色（线性工作流外的 sRGB 0..1 值，着色器侧再转线性）。</summary>",
        "public readonly record struct SceneColor(float R, float G, float B)",
        "{",
        "    public static SceneColor FromHex(string hex)",
        "    {",
        "        var h = hex.TrimStart('#');",
        "        return new SceneColor(",
        "            Convert.ToInt32(h.Substring(0, 2), 16) / 255f,",
        "            Convert.ToInt32(h.Substring(2, 2), 16) / 255f,",
        "            Convert.ToInt32(h.Substring(4, 2), 16) / 255f);",
        "    }",
        "}",
        "",
        "public static class ScenePalette",
        "{",
    ]
    for theme_key, theme in (("Light", "light"), ("Dark", "dark")):
        lines += [f"    public static class {theme_key}", "    {"]
        for name, hexv in tokens["scene"][theme].items():
            lines.append(f"        public static readonly SceneColor {name} = {color_struct(hexv)};")
        lines += ["    }", ""]
    lines += ["    public static SceneColor Get(string name, bool dark) => (dark, name) switch",
              "    {"]
    for theme_key, theme in (("Light", "light"), ("Dark", "dark")):
        for name in tokens["scene"][theme]:
            dark_flag = "true" if theme == "dark" else "false"
            lines.append(f'        ({dark_flag}, "{name}") => {theme_key}.{name},')
    lines += [
        '        _ => throw new ArgumentException($"未知场景色：{name}"),',
        "    };",
        "}",
        "",
    ]
    return "\n".join(lines)


def generated_outputs(tokens: dict) -> list[tuple[Path, str]]:
    """本脚本负责写出的全部生成物（路径 + 期望内容）。"""
    return [
        (ROOT / "docs" / "tokens.json", json.dumps(tokens, ensure_ascii=False, indent=2)),
        (ROOT / "src" / "OpticalBench.App" / "Themes" / "Tokens.g.xaml", emit_xaml(tokens)),
        (ROOT / "src" / "OpticalBench.Core" / "Theme" / "ScenePalette.g.cs", emit_csharp(tokens)),
    ]


def check_generated_sync(tokens: dict) -> list[str]:
    """
    生成物与源是否同步：把「若现在重跑本脚本会写出的内容」与磁盘上的文件逐字符比对（忽略行尾差异）。
    只验对比度而不验生成物，会让「改了 token 源却忘了重新生成」这种漂移悄悄进入发布包。
    """
    problems: list[str] = []
    for path, expected in generated_outputs(tokens):
        rel = path.relative_to(ROOT)
        if not path.exists():
            problems.append(f"缺少生成物：{rel}")
            continue
        actual = path.read_text(encoding="utf-8")
        if actual.replace("\r\n", "\n").rstrip("\n") != expected.replace("\r\n", "\n").rstrip("\n"):
            problems.append(f"生成物与源不一致：{rel}（重跑 python tools/build_tokens.py）")
    return problems


def main() -> int:
    tokens = build_tokens()
    ok, rows = check(tokens)
    check_only = "--check" in sys.argv

    print("品牌色阶（北大红锚定 80 档）")
    for step, hexv in sorted(((int(k), v) for k, v in tokens["brand"].items())):
        print(f"  brand[{step:>3}] = {hexv}")
    print("\n对比度校验（WCAG 2.2 AA；decorative / disabled 仅记录）")
    for r in rows:
        need = r["need"]
        if need is None:
            flag, tail = "记录", "(豁免/仅记录)"
        else:
            flag, tail = ("OK " if r["pass"] else "FAIL"), f"(需 {need})"
        print(f"  [{flag}] {r['theme']:<5} {r['kind']:<10} {r['pair']:<22} "
              f"{r['fg']} on {r['bg']} = {r['ratio']:>5}:1 {tail}")

    if not check_only:
        (ROOT / "docs").mkdir(parents=True, exist_ok=True)
        (ROOT / "docs" / "tokens.json").write_text(
            json.dumps(tokens, ensure_ascii=False, indent=2), encoding="utf-8")
        app_themes = ROOT / "src" / "OpticalBench.App" / "Themes"
        app_themes.mkdir(parents=True, exist_ok=True)
        (app_themes / "Tokens.g.xaml").write_text(emit_xaml(tokens), encoding="utf-8")
        core_theme = ROOT / "src" / "OpticalBench.Core" / "Theme"
        core_theme.mkdir(parents=True, exist_ok=True)
        (core_theme / "ScenePalette.g.cs").write_text(emit_csharp(tokens), encoding="utf-8")
        print(f"\n已写出 docs/tokens.json、{app_themes / 'Tokens.g.xaml'}、"
              f"{core_theme / 'ScenePalette.g.cs'}")

    print(f"\n总计 {len(rows)} 项，{'全部达标' if ok else '存在不达标项'}")

    sync_problems = check_generated_sync(tokens)
    if sync_problems:
        print("\n生成物同步校验")
        for p in sync_problems:
            print("  [FAIL] " + p)
    else:
        print(f"\n生成物同步校验：{len(generated_outputs(tokens))} 个文件与源一致")

    return 0 if (ok and not sync_problems) else 1


if __name__ == "__main__":
    sys.exit(main())
