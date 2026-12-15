"""Editor del video: línea de tiempo (JSON) → visuals.mp4 con montaje dinámico, subtítulos .ass y efectos de sonido.

Reemplaza las tomas sueltas de ffmpeg (zoom lineal + corte). La gramática sale de medir
el Short de referencia cuadro por cuadro (15-dic-2026): la cámara nunca está quieta, la
mayoría de los cortes son secos con un pequeño golpe de entrada, unos pocos son zoom con
desenfoque (encadenados en los momentos fuertes), el color cambia con el tono, y el texto
va animado ENCIMA de la imagen, nunca en una placa quieta.

Uso: python edit.py <timeline.json>
  {"fps":30, "dir":"…", "out":"visuals.mp4", "fonts":"…/Fonts", "accent":"glitch|flash", "workers":3,
   "shots":[{"frames":75, "kind":"clip", "path":"…", "start":12.3, "length":2.1, "subs":"bottom", "mood":"tenso"},
            {"frames":90, "kind":"image", "path":"…"},
            {"frames":90, "kind":"layer", "bg":"…", "fg":"…png o jpg", "label":"WEAK KINGSLEY"},
            … "cut":"cut|zoom|whip|flash|impact|dip", "card":{"title":"…","detail":"…"}, "hook":["línea 1","línea 2"]}],
   "words":[["Pues",0.12,0.31], …], "seconds":649.6}
Deja además subs.ass y sfx.wav (48 kHz estéreo, del largo del video).
Cada toma se guarda por contenido (cuts/cut_<hash>.mp4): volver a correr solo rehace lo que cambió.
"""
import hashlib
import json
import math
import os
import random
import subprocess
import sys
import wave
from concurrent.futures import ProcessPoolExecutor

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont

VERSION = 8
W, H = 1920, 1080
YELLOW, RED, WHITE = (255, 225, 0), (255, 36, 36), (255, 255, 255)
BOLD, SEMI = "Poppins-ExtraBold.ttf", "Poppins-SemiBold.ttf"

# Cuadros que dura la entrada / la salida de cada transición.
IN_FRAMES = {"cut": 7, "zoom": 10, "whip": 7, "flash": 8, "impact": 11, "dip": 6}
OUT_FRAMES = {"zoom": 3, "whip": 4, "dip": 5}


def ease_out(t):
    return 1 - (1 - min(1.0, max(0.0, t))) ** 3


def ease_in_out(t):
    t = min(1.0, max(0.0, t))
    return t * t * (3 - 2 * t)


# ── Imagen de origen ────────────────────────────────────────────────────────

def black_bars(frames):
    """(arriba, abajo, izquierda, derecha) en px de las franjas negras presentes en TODOS los cuadros."""
    peak = np.max([f.max(axis=2) for f in frames], axis=0)
    h, w = peak.shape

    def run(lines):
        n = 0
        for v in lines:
            if v > 26:
                break
            n += 1
        return n
    rows, cols = np.percentile(peak, 99, axis=1), np.percentile(peak, 99, axis=0)
    t, b, l, r = run(rows), run(rows[::-1]), run(cols), run(cols[::-1])
    # Solo franjas de verdad: parejas y no más de un cuarto del cuadro (una escena oscura no cuenta).
    if not (0.02 * h < t < 0.25 * h and abs(t - b) < 0.03 * h):
        t = b = 0
    if not (0.02 * w < l < 0.25 * w and abs(l - r) < 0.03 * w):
        l = r = 0
    return t, b, l, r


def content_box(frames, subs):
    """Rectángulo útil 16:9 (x, y, ancho, alto): sin franjas negras ni el borde con subtítulos quemados."""
    h, w = frames[0].shape[:2]
    t, b, l, r = black_bars(frames)
    y0, y1, x0, x1 = t, h - b, l, w - r
    if subs == "bottom":
        y1 = min(y1, int(h * 0.76))
    elif subs == "top":
        y0 = max(y0, int(h * 0.27))
    bw, bh = x1 - x0, y1 - y0
    tw = min(bw, bh * W / H)
    th = tw * H / W
    cx, cy = (x0 + x1) / 2, (y0 + y1) / 2
    return cx - tw / 2, cy - th / 2, tw, th


class Clip:
    """Tramo de un video, remuestreado a los cuadros de la toma (más lento si no alcanza)."""

    def __init__(self, shot, frames):
        self.cap = cv2.VideoCapture(shot["path"])
        if not self.cap.isOpened():
            raise RuntimeError(f"no abre {shot['path']}")
        self.fps = self.cap.get(cv2.CAP_PROP_FPS) or 24
        need = frames / shot["fps"]
        # Hasta 0,6x no se nota en animación (dibujada a 8-12 cuadros por segundo).
        self.speed = min(1.0, max(0.6, shot["length"] / need))
        self.first = int(round(shot["start"] * self.fps))
        self.count = max(1, int(shot["length"] * self.fps))
        self.out_fps = shot["fps"]
        samples = []
        for k in (0.1, 0.5, 0.9):
            self.cap.set(cv2.CAP_PROP_POS_FRAMES, self.first + int(self.count * k))
            ok, f = self.cap.read()
            if ok:
                samples.append(f)
        if not samples:
            raise RuntimeError(f"sin cuadros en {shot['path']} @{shot['start']}")
        self.box = content_box(samples, shot.get("subs"))
        self.cap.set(cv2.CAP_PROP_POS_FRAMES, self.first)
        self.at, self.last = -1, samples[0]

    def frame(self, i):
        want = min(self.count - 1, int(i / self.out_fps * self.speed * self.fps))
        while self.at < want:
            ok, f = self.cap.read()
            self.at += 1
            if ok:
                self.last = f
        return self.last, self.box


class Still:
    def __init__(self, shot):
        img = read(shot["path"])
        h, w = img.shape[:2]
        if w > h * 1.5:
            self.img, self.box = img, content_box([img], shot.get("subs"))
            return
        tw = min(w, h * W / H)
        # Imagen vertical: se encuadra la parte de arriba (la cara), no el centro.
        y = (h - tw * H / W) * (0.22 if h > w else 0.5)
        self.img, self.box = img, ((w - tw) / 2, y, tw, tw * H / W)

    def frame(self, _):
        return self.img, self.box


def read(path, alpha=False):
    data = np.fromfile(path, np.uint8)  # imread no abre rutas con tildes en Windows
    img = cv2.imdecode(data, cv2.IMREAD_UNCHANGED if alpha else cv2.IMREAD_COLOR)
    if img is None:
        raise RuntimeError(f"no abre {path}")
    if max(img.shape[:2]) > 2600:
        s = 2600 / max(img.shape[:2])
        img = cv2.resize(img, None, fx=s, fy=s, interpolation=cv2.INTER_AREA)
    return img


# ── Cámara ──────────────────────────────────────────────────────────────────

def camera(img, box, zoom=1.0, dx=0.0, dy=0.0):
    """Encuadra `box` al cuadro completo con zoom y desplazamiento (px de salida), en un solo remuestreo."""
    x, y, w, h = box
    s = W / w * zoom
    m = np.float32([[s, 0, W / 2 + dx - s * (x + w / 2)], [0, s, H / 2 + dy - s * (y + h / 2)]])
    return cv2.warpAffine(img, m, (W, H), flags=cv2.INTER_LINEAR, borderMode=cv2.BORDER_REFLECT)


def radial_blur(img, strength, steps=7):
    """Desenfoque de zoom desde el centro."""
    if strength < 0.004:
        return img
    small = cv2.resize(img, (W // 2, H // 2), interpolation=cv2.INTER_AREA)
    acc = np.zeros(small.shape, np.float32)
    for k in range(steps):
        z = 1 + strength * k / (steps - 1)
        m = np.float32([[z, 0, W / 4 * (1 - z)], [0, z, H / 4 * (1 - z)]])
        acc += cv2.warpAffine(small, m, (W // 2, H // 2), borderMode=cv2.BORDER_REFLECT)
    return cv2.resize((acc / steps).astype(np.uint8), (W, H), interpolation=cv2.INTER_LINEAR)


def side_blur(img, px):
    k = int(px) | 1
    return img if k < 5 else cv2.blur(img, (k, 1), borderType=cv2.BORDER_REFLECT)


class Move:
    """Movimiento continuo de la toma: acercar, alejar o deriva, más fuerte en imágenes quietas."""

    def __init__(self, rng, still, energy):
        push = (0.13 if still else 0.055) * (1.15 if energy else 1)
        kind = rng.choice(["in", "in", "out", "drift"])
        self.z0, self.z1 = {"in": (1.0, 1 + push), "out": (1 + push, 1.0), "drift": (1 + push * .7, 1 + push * .8)}[kind]
        side = rng.choice([-1, 1])
        amount = (46 if still else 18) if kind == "drift" else (14 if still else 0)
        self.x0, self.x1 = -side * amount, side * amount
        self.shake = (3.2 if still else 2.0) if energy else 0
        self.phase = rng.uniform(0, 10)

    def at(self, i, n, fps):
        t = i / max(1, n - 1)
        z = self.z0 + (self.z1 - self.z0) * t
        x = self.x0 + (self.x1 - self.x0) * t
        s = i / fps + self.phase
        sx = self.shake * (math.sin(s * 9.1) + 0.6 * math.sin(s * 17.3))
        sy = self.shake * (math.sin(s * 7.7 + 1) + 0.6 * math.sin(s * 14.9))
        # El margen del zoom tapa el desplazamiento: nunca se ve el borde.
        return z + max(abs(self.x0), abs(self.x1)) / W * 2 + self.shake / 300, x + sx, sy


# ── Color y luz ─────────────────────────────────────────────────────────────

# tono → (saturación, contraste, tinte BGR)
GRADES = {
    "past": (0.50, 1.08, (0.90, 0.99, 1.07)),
    "sad": (0.62, 1.04, (1.08, 1.01, 0.92)),
    "dark": (0.85, 1.14, (1.06, 0.99, 0.95)),
    "warm": (1.12, 1.03, (0.94, 1.00, 1.05)),
    "hot": (1.18, 1.14, (0.95, 0.98, 1.06)),
    "none": (1.08, 1.06, (1.0, 1.0, 1.0)),
}
MOODS = {
    "past": ["recuerdo", "pasado", "flashback", "nostal"],
    "sad": ["trist", "melanc", "dolor", "llanto", "desol", "soledad", "dram"],
    "dark": ["tens", "oscur", "misteri", "amenaz", "miedo", "terror", "sombr", "inquiet", "frío"],
    "warm": ["román", "romant", "ternur", "tiern", "alegr", "feliz", "cálid", "íntim", "dulce", "esperanz"],
    "hot": ["acción", "eufór", "rabia", "furia", "violen", "explos", "intens", "caó", "agres", "épic"],
}


def grade_name(mood):
    m = (mood or "").lower()
    for name, stems in MOODS.items():
        if any(m.startswith(s) or f" {s}" in m for s in stems):
            return name
    return "none"


class Grade:
    def __init__(self, name):
        sat, contrast, tint = GRADES[name]
        g = np.array([0.114, 0.587, 0.299], np.float32)
        self.matrix = (np.eye(3, dtype=np.float32) * sat + np.tile(g, (3, 1)) * (1 - sat)) * np.array(tint, np.float32)[:, None]
        x = np.arange(256, dtype=np.float32)
        self.lut = np.clip((x - 118) * contrast + 118, 0, 255).astype(np.uint8)

    def __call__(self, img):
        return cv2.LUT(cv2.transform(img, self.matrix), self.lut)


_vignette = None


def vignette(img):
    global _vignette
    if _vignette is None:
        y, x = np.ogrid[-1:1:H * 1j, -1:1:W * 1j]
        v = 1 - 0.30 * np.clip((x * x + y * y - 0.55) / 1.45, 0, 1) ** 1.2
        _vignette = np.repeat((v * 255).astype(np.uint8)[:, :, None], 3, axis=2)
    return cv2.multiply(img, _vignette, scale=1 / 255)


def dust(img, i, seed, count=46):
    """Partículas de luz que suben despacio: dan vida a una ilustración quieta."""
    rng = random.Random(seed)
    layer = np.zeros((H // 2, W // 2, 3), np.uint8)
    for _ in range(count):
        x, y, v, r = rng.random() * W / 2, rng.random() * H / 2, rng.uniform(0.25, 1.1), rng.choice([1, 1, 2, 2, 3])
        px = int(x + 9 * math.sin(i / 21 + x)) % (W // 2)
        py = int(y - v * i) % (H // 2)
        a = int(150 * (0.55 + 0.45 * math.sin(i / 8 + y)))
        cv2.circle(layer, (px, py), r, (a, a, a), -1, cv2.LINE_AA)
    return cv2.add(img, cv2.resize(cv2.GaussianBlur(layer, (5, 5), 0), (W, H)))


def glitch(img, amount, rng):
    """Separación de color y franjas corridas."""
    s = int(amount * 26)
    if s < 1:
        return img
    out = img.copy()
    out[:, s:, 2] = img[:, :-s, 2]
    out[:, :-s, 0] = img[:, s:, 0]
    for _ in range(int(5 * amount) + 2):
        y, h = rng.randrange(0, H - 60), rng.randrange(8, 60)
        out[y:y + h] = np.roll(out[y:y + h], rng.randrange(-110, 110), axis=1)
    return out


def duotone(img, light, dark):
    """Cuadro de impacto: blanco y un color saturado, casi sin medios tonos."""
    g = cv2.cvtColor(img, cv2.COLOR_BGR2GRAY)
    g = cv2.LUT(g, np.clip((np.arange(256) - 105) * 4.0, 0, 255).astype(np.uint8)).astype(np.float32)[:, :, None] / 255
    return (np.array(light, np.float32) * g + np.array(dark, np.float32) * (1 - g)).astype(np.uint8)


# ── Texto ───────────────────────────────────────────────────────────────────

FONTS = ""


def font_of(name, size):
    return ImageFont.truetype(os.path.join(FONTS, name), size)


def sprite(text, size, color, stroke, font=BOLD):
    """Texto → imagen BGRA premultiplicada con borde negro."""
    f = font_of(font, size)
    x0, _, x1, _ = f.getbbox(text, stroke_width=stroke)
    asc, desc = f.getmetrics()
    im = Image.new("RGBA", (max(1, int(x1 - min(0, x0))) + 8, asc + desc + stroke * 2 + 8), (0, 0, 0, 0))
    ImageDraw.Draw(im).text((4 - min(0, x0), 4 + stroke), text, font=f, fill=color + (255,),
                            stroke_width=stroke, stroke_fill=(0, 0, 0, 255))
    a = np.asarray(im).astype(np.float32)
    a[:, :, :3] *= a[:, :, 3:] / 255
    return a[:, :, [2, 1, 0, 3]]


def paste(img, spr, cx, cy, scale=1.0, alpha=1.0):
    if alpha <= 0.01 or scale <= 0.01:
        return
    if abs(scale - 1) > 0.004:
        spr = cv2.resize(spr, None, fx=scale, fy=scale, interpolation=cv2.INTER_LINEAR)
    h, w = spr.shape[:2]
    x, y = int(round(cx - w / 2)), int(round(cy - h / 2))
    x0, y0, x1, y1 = max(0, x), max(0, y), min(W, x + w), min(H, y + h)
    if x0 >= x1 or y0 >= y1:
        return
    s = spr[y0 - y:y1 - y, x0 - x:x1 - x]
    roi = img[y0:y1, x0:x1]
    roi[:] = np.clip(roi * (1 - s[:, :, 3:] / 255 * alpha) + s[:, :, :3] * alpha, 0, 255).astype(np.uint8)


def wrap(text, size, width, font=BOLD):
    f = font_of(font, size)
    lines, cur = [], ""
    for w in text.split():
        t = (cur + " " + w).strip()
        if cur and f.getlength(t) > width:
            lines.append(cur)
            cur = w
        else:
            cur = t
    return lines + ([cur] if cur else [])


class Words:
    """Bloque de texto que entra palabra por palabra con un golpe de escala."""

    def __init__(self, lines, cx, cy, stagger=3, start=2):
        # lines: [(texto, tamaño, color, borde, fuente)]
        self.items = []
        y, order = cy - sum(size * 1.14 for _, size, _, _, _ in lines) / 2, 0
        for text, size, color, stroke, font in lines:
            f = font_of(font, size)
            space, words = f.getlength(" "), text.split()
            widths = [f.getlength(w) for w in words]
            x = cx - (sum(widths) + space * (len(words) - 1)) / 2
            for w, wd in zip(words, widths):
                self.items.append((sprite(w, size, color, stroke, font), x + wd / 2, y + size * 0.57, start + order * stagger))
                x += wd + space
                order += 1
            y += size * 1.14

    def draw(self, img, i, n):
        out = min(1.0, (n - i) / 4)
        for spr, x, y, at in self.items:
            t = (i - at) / 6
            if t <= 0:
                continue
            bump = 0.09 * math.sin(min(1, t) * math.pi)
            paste(img, spr, x, y, 1.75 - 0.75 * ease_out(t) - bump, min(1, t * 1.8) * out)


class Letters:
    """Título de apertura: letra por letra, como escrito a golpes."""

    def __init__(self, lines, cx, cy):
        self.items, order = [], 0
        y = cy - sum(s * 1.16 for _, s, _, _ in lines) / 2
        for text, size, color, stroke in lines:
            f = font_of(BOLD, size)
            x0 = cx - f.getlength(text) / 2
            for k, ch in enumerate(text):
                a, b = f.getlength(text[:k]), f.getlength(text[:k + 1])
                if ch != " ":
                    self.items.append((sprite(ch, size, color, stroke), x0 + (a + b) / 2, y + size * 0.58, 2 + order * 0.7))
                    order += 1
            y += size * 1.16

    def draw(self, img, i, n):
        pulse = 1 + 0.012 * math.sin(i / 5)
        for spr, x, y, at in self.items:
            t = (i - at) / 5
            if t > 0:
                e = ease_out(t)
                paste(img, spr, x, y - 26 * (1 - e), (0.35 + 0.65 * e + 0.22 * math.sin(min(1, t) * math.pi)) * pulse, min(1, t * 2))


# ── Composición de retratos y pósters ───────────────────────────────────────

def cover(img):
    h, w = img.shape[:2]
    s = max(W / w, H / h)
    img = cv2.resize(img, (max(W, int(w * s + 1)), max(H, int(h * s + 1))), interpolation=cv2.INTER_AREA if s < 1 else cv2.INTER_CUBIC)
    y, x = (img.shape[0] - H) // 2, (img.shape[1] - W) // 2
    return img[y:y + H, x:x + W]


class Layer:
    """Personaje recortado (o póster) que flota sobre un fondo que se mueve a otra velocidad."""

    def __init__(self, shot, rng):
        bg = cv2.GaussianBlur(cover(read(shot["bg"])), (0, 0), 14)
        g = cv2.cvtColor(cv2.cvtColor(bg, cv2.COLOR_BGR2GRAY), cv2.COLOR_GRAY2BGR)
        self.bg = (g * np.float32([0.46, 0.36, 0.36]) + bg * 0.34).clip(0, 255).astype(np.uint8)
        self.pair = Layer({"bg": shot["bg"], "fg": shot["fg2"], "half": True}, rng) if shot.get("fg2") else None
        fg = read(shot["fg"], alpha=True)
        cut = fg.ndim == 3 and fg.shape[2] == 4 and fg[:, :, 3].min() < 200
        self.side = rng.choice([-1, 1])
        self.label = None
        label = shot.get("label")
        if self.pair or shot.get("half"):  # dos protagonistas: uno a cada lado
            self.side, label = (-1, " ") if self.pair else (1, " ")
        if cut:
            ys, xs = np.where(fg[:, :, 3] > 24)
            fg = fg[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
            scale = min(H * 1.02 / fg.shape[0], W * 0.62 / fg.shape[1])
            fg = cv2.resize(fg, None, fx=scale, fy=scale, interpolation=cv2.INTER_CUBIC)
            self.cx, self.cy = W / 2 + self.side * W * (0.19 if label == " " else 0.17 if label else 0), H - fg.shape[0] / 2 + 34
        else:
            if fg.ndim == 2 or fg.shape[2] == 4:
                fg = cv2.cvtColor(fg, cv2.COLOR_GRAY2BGR if fg.ndim == 2 else cv2.COLOR_BGRA2BGR)
            scale = min(H * 0.80 / fg.shape[0], W * 0.62 / fg.shape[1])
            fg = cv2.resize(fg, None, fx=scale, fy=scale, interpolation=cv2.INTER_AREA if scale < 1 else cv2.INTER_CUBIC)
            fg = cv2.copyMakeBorder(fg, 7, 7, 7, 7, cv2.BORDER_CONSTANT, value=WHITE)
            fg = np.dstack([fg, np.full(fg.shape[:2], 255, np.uint8)])
            self.cx, self.cy = W / 2 + self.side * W * (0.17 if label else 0), H * 0.455
        a = fg.astype(np.float32)
        a[:, :, :3] *= a[:, :, 3:] / 255
        a = cv2.copyMakeBorder(a, 60, 60, 60, 60, cv2.BORDER_CONSTANT, value=(0, 0, 0, 0))
        glow = cv2.GaussianBlur(a[:, :, 3], (0, 0), 20)
        self.fg = a
        self.shadow = np.dstack([np.zeros((*glow.shape, 3), np.float32), glow * 0.75])
        if label and label.strip():
            size = 118 if len(label) < 16 else 92
            lines = [(l, size, YELLOW, 9, BOLD) for l in wrap(label.upper(), size, W * 0.44)]
            self.label = Words(lines, W / 2 - self.side * W * 0.23, H * 0.46, stagger=4, start=5)

    def frame(self, i, n, fps):
        t = i / max(1, n - 1)
        img = camera(self.bg, (0, 0, W, H), 1.16 - 0.08 * t, self.side * (26 - 52 * t))
        if self.pair:
            self.pair.put(img, i, n, fps)
        return self.put(img, i, n, fps)

    def put(self, img, i, n, fps):
        t = i / max(1, n - 1)
        x = self.cx + self.side * (190 * (1 - ease_out(i / 9)) - 16 + 32 * t)
        bob, z = 5 * math.sin(i / fps * 1.7), 1.0 + 0.055 * t
        paste(img, self.shadow, x + 16, self.cy + 18 + bob, z, min(1, (i + 1) / 4))
        paste(img, self.fg, x, self.cy + bob, z, min(1, (i + 1) / 4))
        return img


# ── Una toma ────────────────────────────────────────────────────────────────

def overlays(shot):
    """Textos de la toma: (tarjeta, título de apertura)."""
    card = hook = None
    if shot.get("card"):
        title, detail = shot["card"]["title"].upper(), shot["card"].get("detail") or ""
        size = 150 if len(title) <= 12 else 116 if len(title) <= 26 else 88
        lines = [(l, size, YELLOW, 10, BOLD) for l in wrap(title, size, W * 0.82)[:3]]
        lines += [(l, 58, WHITE, 7, SEMI) for l in wrap(detail, 58, W * 0.74, SEMI)[:2]]
        card = Words(lines, W / 2, H * 0.43)
    if shot.get("hook"):
        lines = []
        for k, text in enumerate(shot["hook"][:2]):
            size = 168
            while size > 40 and font_of(BOLD, size).getlength(text) > W * 0.86:
                size -= 6
            lines.append((text, size, YELLOW if k == 0 else RED, 12))
        # Sobre un personaje va a la altura del pecho: la cara queda libre.
        hook = Letters(lines, W / 2, H * (0.66 if shot["kind"] == "layer" else 0.48))
    return card, hook


def render_shot(job):
    shot, fonts, accent, out = job
    global FONTS
    FONTS = fonts
    cv2.setNumThreads(2)
    n, fps = shot["frames"], shot["fps"]
    rng = random.Random(shot["seed"])
    name = "past" if shot.get("past") else grade_name(shot.get("mood"))
    energy = name in ("hot", "dark") or shot["cut"] == "impact"
    grade = Grade(name)
    layer = Layer(shot, rng) if shot["kind"] == "layer" else None
    src = None if layer else Still(shot) if shot["kind"] == "image" else Clip(shot, n)
    still = shot["kind"] != "clip"
    move = Move(rng, still, energy)
    card, hook = overlays(shot)

    enter, leave = shot["cut"], shot.get("next")
    tin, tout = IN_FRAMES.get(enter, 0), OUT_FRAMES.get(leave, 0)
    side = -1 if shot["seed"] % 2 else 1
    tmp = out + ".part.mp4"
    ff = subprocess.Popen(
        ["ffmpeg", "-v", "error", "-y", "-f", "rawvideo", "-pix_fmt", "bgr24", "-s", f"{W}x{H}", "-r", str(fps), "-i", "-",
         "-an", "-c:v", "libx264", "-preset", "veryfast", "-crf", "17", "-pix_fmt", "yuv420p", "-video_track_timescale", "15360", tmp],
        stdin=subprocess.PIPE)
    for i in range(n):
        z, dx, dy = move.at(i, n, fps)
        blur = whip = 0.0
        trans = False
        if i < tin:
            k = 1 - ease_out(i / tin)
            if enter == "cut":
                z *= 1 + 0.055 * k
            elif enter == "zoom":
                k **= 1.15
                z *= 1 + 1.5 * k
                blur, trans = 0.42 * k, True
            elif enter == "whip":
                dx += side * W * 0.55 * k
                z *= 1 + 0.10 * k
                whip, trans = 230 * k, True
            elif enter == "flash":
                z *= 1 + 0.15 * k
                trans = True
            elif enter == "impact":
                k = (1 - i / tin) ** 2
                z *= 1 + 0.17 * k
                dx += 34 * k * math.sin(i * 2.6)
                dy += 26 * k * math.cos(i * 3.1)
                trans = True
        left = n - 1 - i
        if left < tout:
            t = 1 - left / tout
            if leave == "zoom":
                z *= 1 - 0.13 * t
                blur, trans = max(blur, 0.15 * t), True
            elif leave == "whip":
                dx -= side * W * 0.30 * t * t
                whip, trans = max(whip, 200 * t), True
        if layer:
            img = layer.frame(i, n, fps)
            if trans:  # la deriva ya la hace la capa: acá solo las transiciones
                img = camera(img, (0, 0, W, H), z, dx, dy)
        else:
            raw, box = src.frame(i)
            img = camera(raw, box, z, dx, dy)
        img = grade(img)
        if blur:
            img = radial_blur(img, blur)
        if whip:
            img = side_blur(img, whip)
        if still:
            # La luz respira: en el Short las ilustraciones nunca quedan congeladas.
            img = cv2.convertScaleAbs(img, alpha=1 + (0.055 if energy else 0.025) * math.sin(i / fps * (13 if energy else 5)))
            img = dust(img, i, shot["seed"])
        if enter == "impact" and i < 3:
            img = duotone(img, (40, 225, 255), (95, 0, 150)) if i == 1 else duotone(img, (255, 255, 255), (20, 0, 20))
        if enter == "flash" and i < 5:
            a = (0.85, 0.55, 0.32, 0.16, 0.07)[i]
            img = glitch(img, 1 - i / 5, rng) if accent == "glitch" else cv2.addWeighted(img, 1 - a, np.full_like(img, 255), a, 0)
        if enter == "dip" and i < tin:
            img = cv2.convertScaleAbs(img, alpha=ease_in_out((i + 1) / tin))
        if leave == "dip" and left < tout:
            img = cv2.convertScaleAbs(img, alpha=ease_in_out((left + 1) / (tout + 1)))
        if card or hook:
            img = cv2.convertScaleAbs(img, alpha=1 - (0.52 if card else 0.22) * ease_in_out(i / 7))
        img = vignette(img)
        for text in (layer.label if layer else None, card, hook):
            if text:
                text.draw(img, i, n)
        ff.stdin.write(img.tobytes())
    ff.stdin.close()
    if ff.wait() != 0:
        raise RuntimeError(f"ffmpeg falló en {out}")
    os.replace(tmp, out)
    return out


# ── Subtítulos ──────────────────────────────────────────────────────────────

# No terminar un grupo en una palabra que pide la siguiente ("la historia de | Weak").
WEAK = set("de la el los las un una y a en que con por su sus al del se lo no o para es te me le nos muy más sin e".split())


def groups(words, max_words=4, max_chars=25):
    """Palabras [texto, inicio, fin] → grupos de hasta 4, cortados en la puntuación."""
    out, cur = [], []
    for w in words:
        if cur and (len(cur) >= max_words or sum(len(x[0]) + 1 for x in cur) + len(w[0]) > max_chars):
            carry = []
            while len(cur) > 1 and cur[-1][0].lower().strip("¿¡«\"'") in WEAK:
                carry.insert(0, cur.pop())
            out.append(cur)
            cur = carry
        cur.append(w)
        if w[0].rstrip("»\"')")[-1:] in tuple(".,;:?!…"):
            out.append(cur)
            cur = []
    return out + ([cur] if cur else [])


def ass(words, seconds):
    def ts(t):
        t = max(0, t)
        return f"{int(t // 3600)}:{int(t // 60) % 60:02d}:{t % 60:05.2f}"
    lines = ["[Script Info]", "ScriptType: v4.00+", f"PlayResX: {W}", f"PlayResY: {H}", "WrapStyle: 2", "ScaledBorderAndShadow: yes", "",
             "[V4+ Styles]",
             "Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, "
             "StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding",
             "Style: S,Poppins SemiBold,92,&H0000E1FF,&H0000E1FF,&H00000000,&H90000000,0,0,0,0,100,100,0,0,1,4.5,1.5,2,60,60,78,1", "",
             "[Events]", "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text"]
    gs = groups(words)
    for k, g in enumerate(gs):
        start = g[0][1] - 0.03
        nxt = gs[k + 1][0][1] - 0.03 if k + 1 < len(gs) else seconds
        end = nxt if nxt - g[-1][2] < 0.45 else g[-1][2] + 0.25
        text = " ".join(w[0] for w in g).strip().rstrip(".,;:").replace("{", "(").replace("}", ")")
        lines.append(f"Dialogue: 0,{ts(start)},{ts(end)},S,,0,0,0,,"
                     "{\\fscx88\\fscy88\\t(0,90,\\fscx103\\fscy103)\\t(90,150,\\fscx100\\fscy100)}" + text)
    return "\n".join(lines) + "\n"


# ── Efectos de sonido (sintetizados: sin licencias) ─────────────────────────

RATE = 48000


def whoosh(seconds, rng, lo=300, hi=3800):
    """Aire que pasa: ruido filtrado con barrido y una envolvente que crece y se va."""
    n = int(seconds * RATE)
    x = rng.standard_normal(n)
    t = np.linspace(0, 1, n)
    g = 1 - np.exp(-2 * np.pi * (lo + (hi - lo) * np.sin(t * np.pi) ** 1.5) / RATE)
    y, low, low2 = np.empty(n), 0.0, 0.0
    for k in range(n):
        low += g[k] * (x[k] - low)
        low2 += g[k] * 0.35 * (low - low2)
        y[k] = low - low2
    y *= np.sin(t ** 0.8 * np.pi) ** 2
    return y / (np.abs(y).max() + 1e-9)


def boom(seconds=0.7):
    t = np.arange(int(seconds * RATE)) / RATE
    y = np.sin(2 * np.pi * (46 * t + 34 * (1 - np.exp(-t * 14)) / 14)) * np.exp(-t * 6.5)
    y[:240] *= np.linspace(0, 1, 240)
    return y / np.abs(y).max()


def tick():
    t = np.arange(int(0.05 * RATE)) / RATE
    return np.sin(2 * np.pi * 1900 * t) * np.exp(-t * 110)


def sfx(shots, fps, seconds, path):
    rng = np.random.default_rng(7)
    track = np.zeros(int(round(seconds * RATE)), np.float32)
    zoom, whip, air, bass, click = whoosh(0.46, rng), whoosh(0.34, rng, 700, 6500), whoosh(0.30, rng, 200, 1800), boom(), tick()

    def add(y, at, gain):
        a = max(0, int(at * RATE))
        b = min(len(track), a + len(y))
        if b > a:
            track[a:b] += (y[:b - a] * gain).astype(np.float32)
    at = 0
    for s in shots:
        t = at / fps
        if t > 0.5:
            if s["cut"] == "zoom":
                add(zoom, t - 0.20, 0.085)
            elif s["cut"] == "whip":
                add(whip, t - 0.15, 0.065)
            elif s["cut"] == "flash":
                add(air, t - 0.10, 0.070)
            elif s["cut"] == "impact":
                add(bass, t - 0.01, 0.20)
                add(air, t - 0.14, 0.060)
        if s.get("hook"):
            add(bass, t + 0.05, 0.17)
        if s.get("card") or s.get("label"):
            add(click, t + 0.10, 0.030)
            add(air, t, 0.035)
        at += s["frames"]
    with wave.open(path, "wb") as w:
        w.setnchannels(2)
        w.setsampwidth(2)
        w.setframerate(RATE)
        w.writeframes(np.repeat((np.clip(track, -1, 1) * 32767).astype("<i2"), 2).tobytes())


# ── Todo ────────────────────────────────────────────────────────────────────

def main():
    tl = json.load(open(sys.argv[1], encoding="utf-8-sig"))
    folder, fps, shots = tl["dir"], tl["fps"], tl["shots"]
    cuts = os.path.join(folder, "cuts")
    os.makedirs(cuts, exist_ok=True)
    jobs, files = [], []
    for k, s in enumerate(shots):
        s = dict(s, fps=fps, next=shots[k + 1]["cut"] if k + 1 < len(shots) else None)
        s.setdefault("seed", k * 7 + 3)
        key = hashlib.sha1(json.dumps([VERSION, tl.get("accent"), s], sort_keys=True).encode()).hexdigest()[:16]
        out = os.path.join(cuts, f"cut_{key}.mp4")
        files.append(out)
        if not os.path.exists(out):
            jobs.append((s, tl["fonts"], tl.get("accent", "flash"), out))
    print(f"edit: {len(shots)} tomas, {len(jobs)} por hacer", flush=True)
    with ProcessPoolExecutor(max_workers=tl.get("workers") or max(1, (os.cpu_count() or 4) // 2)) as pool:
        for done, _ in enumerate(pool.map(render_shot, jobs), 1):
            if done % 20 == 0:
                print(f"edit: {done}/{len(jobs)}", flush=True)
    listing = os.path.join(folder, "cuts.txt")
    with open(listing, "w", encoding="utf-8") as f:
        f.writelines(f"file 'cuts/{os.path.basename(p)}'\n" for p in files)
    subprocess.run(["ffmpeg", "-v", "error", "-y", "-f", "concat", "-safe", "0", "-i", listing, "-c", "copy",
                    os.path.join(folder, tl["out"])], check=True)
    with open(os.path.join(folder, "subs.ass"), "w", encoding="utf-8") as f:
        f.write(ass(tl["words"], tl["seconds"]))
    sfx(shots, fps, tl["seconds"], os.path.join(folder, "sfx.wav"))
    print("edit: listo", flush=True)


if __name__ == "__main__":
    main()
