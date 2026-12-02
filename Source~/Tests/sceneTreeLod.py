"""sceneTreeLod.cs 결과 합성: python -I sceneTreeLod.py <Captures/2026-12-01_scene-tree-lod>
levels.png  : 레벨 고정 컷 L0 ~ L9 (Lit / LodLevel + 와이어), 삼각형 · meshlet 수
distance.png: 거리별 Unity LODGroup vs meshlet 자동 컷 (1080p, FOV 60, τ 1 px) — 실제 크기 (×2 확대) + 가까이서 본 형상 + 레벨 색"""
import os
import sys

from PIL import Image, ImageDraw, ImageFont

root = sys.argv[1]
tiles = os.path.join(root, "tiles")
meta = [l.rstrip("\n").split("\t") for l in open(os.path.join(root, "meta.txt"), encoding="utf-8")]
font = ImageFont.truetype("C:/Windows/Fonts/malgun.ttf", 17)
bold = ImageFont.truetype("C:/Windows/Fonts/malgunbd.ttf", 19)
small = ImageFont.truetype("C:/Windows/Fonts/malgun.ttf", 14)
BG, FG, MUTED = (24, 26, 31), (235, 236, 240), (160, 165, 175)
PALETTE = [(64, 140, 255), (77, 217, 102), (255, 217, 51), (255, 128, 38), (242, 64, 64), (204, 77, 230), (102, 230, 230), (230, 230, 230)]


def close(name, size):
    im = Image.open(os.path.join(tiles, name + ".png")).convert("RGB")
    c = 780
    x0, y0 = 540 - c // 2 - 30, 470 - c // 2
    return im.crop((x0, y0, x0 + c, y0 + c)).resize((size, size), Image.LANCZOS)


def actual(name, size, frac):
    """그 거리의 실제 픽셀: 나무 화면 높이 (frac × 1080) 의 1.25 배 정사각형을 잘라 타일 크기로 (작으면 최근접 확대, 크면 축소)"""
    im = Image.open(os.path.join(tiles, name + ".png")).convert("RGB")
    c = int(min(1080, max(64, frac * 1080 * 1.3)))
    box = (540 - c // 2, 540 - c // 2, 540 - c // 2 + c, 540 - c // 2 + c)
    crop = im.crop(box)
    return crop.resize((size, size), Image.NEAREST if c < size else Image.LANCZOS), size / c


def label(d, xy, text, f=font, fill=FG):
    x, y = xy
    w = d.textlength(text, font=f)
    d.rectangle([x - 4, y - 2, x + w + 4, y + f.size + 6], fill=(0, 0, 0, 160))
    d.text((x, y), text, font=f, fill=fill)


# ---------------- levels.png ----------------
levels = [(int(r[1]), int(r[2]), int(r[3])) for r in meta if r[0] == "level"]
build = next(r for r in meta if r[0] == "build")
T = 300
cols = min(5, len(levels))
rows = (len(levels) + cols - 1) // cols
head = 70
img = Image.new("RGB", (cols * T, head + rows * 2 * T), BG)
d = ImageDraw.Draw(img)
d.text((14, 10), f"씬의 벚나무 (_LOD0, 61,706 삼각형) — meshlet LOD 레벨 L0 ~ L{len(levels) - 1}", font=bold, fill=FG)
d.text((14, 40), f"메모리에서 빌드 {build[1]} · {build[2]} · {build[3]} (프로젝트의 LOD 에셋과 같은 데이터).  위: Lit  /  아래: 레벨 색 + 와이어", font=small, fill=MUTED)
for i, (lv, n, t) in enumerate(levels):
    cx, cy = (i % cols) * T, head + (i // cols) * 2 * T
    img.paste(close(f"level{lv}_lit", T), (cx, cy))
    img.paste(close(f"level{lv}_wire", T), (cx, cy + T))
    label(d, (cx + 8, cy + 6), f"L{lv}", bold)
    label(d, (cx + 8, cy + T - 28), f"{t:,} 삼각형 · {n} meshlet", small)
img.save(os.path.join(root, "levels.png"))

# ---------------- distance.png ----------------
unity = {int(r[1]): (r[2], int(r[3].split()[1])) for r in meta if r[0] == "unitylod"}
dists = [r for r in meta if r[0] == "dist"]
lod_bias = float(next(r for r in meta if r[0] == "unity")[1].split()[1])
T = 250
colsT = ["실제 크기 · Unity LODGroup", "실제 크기 · meshlet", "형상 · Unity LODGroup", "형상 · meshlet 컷", "meshlet 컷의 레벨"]
head = 112
img = Image.new("RGB", (len(colsT) * T + 150, head + len(dists) * T), BG)
d = ImageDraw.Draw(img)
d.text((14, 10), "거리별: Unity LODGroup (LOD 3단계, lodBias 2) vs meshlet LOD 자동 컷 (1080p · FOV 60 · τ 1 px)", font=bold, fill=FG)
d.text((14, 40), "실제 크기 = 그 거리에서 1080p 화면에 보이는 픽셀 (작으면 최근접 확대, 배율 표시).  형상 = 그 거리에서 고른 LOD 를 가까이서 본 모습.", font=small, fill=MUTED)
for i, c in enumerate(PALETTE[:min(len(PALETTE), len(levels))]):
    x = 14 + i * 74
    d.rectangle([x, 66, x + 16, 82], fill=c)
    d.text((x + 22, 64), f"L{i}", font=small, fill=MUTED)
for i, t in enumerate(colsT):
    d.text((150 + i * T + 8, 88), t, font=small, fill=MUTED)
for row, r in enumerate(dists):
    dist, rel, ui, utris, cn, ct = float(r[1]), float(r[2]), int(r[3]), int(r[4]), int(r[5]), int(r[6])
    y = head + row * T
    d.text((14, y + T // 2 - 30), f"{dist:g} m", font=bold, fill=FG)
    d.text((14, y + T // 2), f"화면 높이 {rel * 100 / lod_bias:.1f}%", font=small, fill=MUTED)
    tag = f"d{dist:g}"
    a_u, zoom = actual(f"{tag}_unity_far", T, rel / lod_bias)
    a_m, _ = actual(f"{tag}_meshlet_far", T, rel / lod_bias)
    img.paste(a_u, (150, y))
    img.paste(a_m, (150 + T, y))
    img.paste(close(f"{tag}_unity_close", T), (150 + 2 * T, y))
    img.paste(close(f"{tag}_meshlet_close", T), (150 + 3 * T, y))
    img.paste(close(f"{tag}_meshlet_closelevel", T), (150 + 4 * T, y))
    ulabel = f"LOD{ui} · {utris:,}" if ui >= 0 else "컬링됨"
    label(d, (150 + 2 * T + 6, y + T - 26), ulabel, small)
    label(d, (150 + 3 * T + 6, y + T - 26), f"{ct:,} 삼각형 · {cn} meshlet", small)
    label(d, (150 + 6, y + T - 26), ulabel, small)
    label(d, (150 + T + 6, y + T - 26), f"{ct:,}", small)
    if zoom > 1.01:
        label(d, (150 + T - 44, y + 6), f"×{zoom:.0f}", small)
        label(d, (150 + 2 * T - 44, y + 6), f"×{zoom:.0f}", small)
img.save(os.path.join(root, "distance.png"))
print("ok", os.path.join(root, "levels.png"), os.path.join(root, "distance.png"))
