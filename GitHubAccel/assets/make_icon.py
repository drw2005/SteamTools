# 生成 GitHubAccel 应用图标 app.ico（蓝底白色粗体 G）
from PIL import Image, ImageDraw, ImageFont
import os

HERE = os.path.dirname(os.path.abspath(__file__))
S = 256  # 主画布

def render_base():
    img = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    top = (47, 128, 237)
    bottom = (17, 66, 150)
    grad = Image.new("RGBA", (S, S))
    px = grad.load()
    for y in range(S):
        t = y / (S - 1)
        c = tuple(int(top[i] + (bottom[i] - top[i]) * t) for i in range(3)) + (255,)
        for x in range(S):
            px[x, y] = c
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, S - 1, S - 1], radius=58, fill=255)
    img.paste(grad, (0, 0), mask)

    d = ImageDraw.Draw(img)
    font = ImageFont.truetype(r"C:/Windows/Fonts/arialbd.ttf", 176)
    text = "G"
    bb = d.textbbox((0, 0), text, font=font)
    w, h = bb[2] - bb[0], bb[3] - bb[1]
    x = (S - w) // 2 - bb[0]
    y = (S - h) // 2 - bb[1] - 4
    d.text((x, y), text, font=font, fill=(255, 255, 255, 255))
    return img

base = render_base()
sizes = [16, 24, 32, 48, 64, 128, 256]
base.save(os.path.join(HERE, "app.ico"), format="ICO", sizes=[(s, s) for s in sizes])

# 预览拼图（白底）
pad = 16
strip = Image.new("RGBA", (sum(sizes) + pad * (len(sizes) + 1), 272), (245, 245, 245, 255))
xx = pad
for s in sizes:
    im = base.resize((s, s), Image.LANCZOS)
    strip.alpha_composite(im, (xx, 8))
    xx += s + pad
strip.save(os.path.join(HERE, "icon_preview.png"))
print("icon ok:", os.path.getsize(os.path.join(HERE, "app.ico")), "bytes")
