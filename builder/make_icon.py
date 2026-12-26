from PIL import Image, ImageDraw
from pathlib import Path
out = Path(r"D:\deepseek\pixcake_export\builder")
S = 1024
im = Image.new("RGBA", (S, S), (0, 0, 0, 0))
# vertical gradient rounded background
bg = Image.new("RGBA", (S, S), (0, 0, 0, 0))
bd = ImageDraw.Draw(bg)
top = (20, 45, 78); bottom = (35, 104, 188)
for y in range(S):
    t = y / (S - 1)
    c = tuple(int(top[i] * (1 - t) + bottom[i] * t) for i in range(3)) + (255,)
    bd.line([(0, y), (S, y)], fill=c)
mask = Image.new("L", (S, S), 0)
ImageDraw.Draw(mask).rounded_rectangle((24, 24, S - 24, S - 24), radius=210, fill=255)
im.paste(bg, (0, 0), mask)
d = ImageDraw.Draw(im)
# photo card
d.rounded_rectangle((132, 172, 876, 732), radius=74, fill=(248, 252, 255, 255))
d.rounded_rectangle((176, 226, 832, 678), radius=34, fill=(133, 215, 249, 255))
d.ellipse((690, 270, 778, 358), fill=(255, 215, 112, 255))
# hills
d.polygon([(176, 678), (358, 430), (520, 600), (680, 390), (832, 580), (832, 678)], fill=(55, 164, 124, 255))
d.polygon([(176, 678), (292, 558), (442, 678)], fill=(36, 124, 105, 255))
# download badge
d.ellipse((702, 646, 966, 910), fill=(22, 170, 119, 255), outline=(246, 252, 255, 255), width=24)
d.rounded_rectangle((814, 694, 854, 798), radius=14, fill="white")
d.polygon([(752, 770), (916, 770), (834, 862)], fill="white")
im.save(out / "app-icon.png")
sizes = [(16, 16), (24, 24), (32, 32), (48, 48), (64, 64), (128, 128), (256, 256)]
im.save(out / "app.ico", format="ICO", sizes=sizes)
print("icon written", (out / "app.ico").stat().st_size)