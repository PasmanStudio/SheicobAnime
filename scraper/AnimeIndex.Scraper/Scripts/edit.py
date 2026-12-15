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
   "pops":[{"kind":"image|score|award|count|end", "start":900, "frames":75, "slot":0, "of":1, "image":"…", "logo":"…",
            "title":"100%", "detail":"reseñas positivas", "source":"Rotten Tomatoes"}],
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

VERSION = 9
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


def reframe(box, shot):
    """Un plano que vuelve entra más cerca y corrido: se lee como otra toma, no como un repetido."""
    if not shot.get("again"):
        return box
    x, y, w, h = box
    side = (shot["seed"] // 7) % 3 / 2
    return x + w * 0.28 * side, y + h * 0.28 * 0.3, w * 0.72, h * 0.72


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
        self.box = reframe(content_box(samples, shot.get("subs")), shot)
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


# ── Carteles ────────────────────────────────────────────────────────────────
# Medido en las dos ediciones de referencia (15-dic-2026): el cartel entra desde un borde en
# ~7 cuadros con desenfoque de movimiento, queda con sombra mientras el metraje sigue
# cortando debajo, y lo acompaña un clic brillante de ~0,15 s.

POP_IN, POP_OUT = 8, 5
GOLD, INK = (255, 196, 70), (22, 24, 34)


def fit(img, w, h):
    s = min(w / img.width, h / img.height)
    return img.resize((max(1, round(img.width * s)), max(1, round(img.height * s))), Image.LANCZOS)


def rounded(img, radius, border=0, color=WHITE):
    """Esquinas redondeadas y marco."""
    out = Image.new("RGBA", (img.width + border * 2, img.height + border * 2), color + (255,))
    out.paste(img.convert("RGB"), (border, border), img if img.mode == "RGBA" else None)
    mask = Image.new("L", (out.width * 2, out.height * 2), 0)
    ImageDraw.Draw(mask).rounded_rectangle((0, 0, mask.width - 1, mask.height - 1), radius * 2, fill=255)
    out.putalpha(mask.resize(out.size, Image.LANCZOS))
    return out


def premultiplied(img):
    """PIL RGBA → BGRA premultiplicada, lo que espera paste()."""
    a = np.asarray(img).astype(np.float32)
    a[:, :, :3] *= a[:, :, 3:] / 255
    return a[:, :, [2, 1, 0, 3]]


def transparent(path):
    img = Image.open(path).convert("RGBA")
    return img.getchannel("A").resize((64, 64)).getextrema()[0] < 128


def trimmed(path):
    img = Image.open(path).convert("RGBA")
    box = img.getchannel("A").point(lambda a: 255 if a > 12 else 0).getbbox()
    return img.crop(box) if box else img


def logo_card(path, w, h):
    """El logo sobre blanco, o sobre oscuro si es claro."""
    logo = trimmed(path)
    a = np.asarray(logo).astype(np.float32)
    ink = a[a[:, :, 3] > 128][:, :3]
    solid = np.asarray(logo)[:, :, 3].min() > 200
    if solid:  # ya trae su fondo
        return rounded(fit(logo, w, h), 22)
    light = len(ink) > 0 and np.median(ink @ np.float32([0.299, 0.587, 0.114])) > 185
    card = Image.new("RGBA", (w, h), (INK if light else WHITE) + (255,))
    logo = fit(logo, int(w * 0.80), int(h * 0.62))
    card.alpha_composite(logo, ((w - logo.width) // 2, (h - logo.height) // 2))
    return rounded(card, 26)


def text_at(draw, xy, text, size, color, width, font=BOLD, anchor="lm"):
    while size > 22 and font_of(font, size).getlength(text) > width:
        size -= 2
    draw.text(xy, text, font=font_of(font, size), fill=color, anchor=anchor)
    return size


def laurel(draw, cx, cy, r, color):
    for side in (-1, 1):
        for k in range(9):
            a = math.radians(100 + k * 17)
            x, y = cx + side * -r * math.cos(a) * -1, cy + r * math.sin(a) * 1.0
            leaf = [(x + 17 * math.cos(t) * (1 if k % 2 else 0.8), y + 8 * math.sin(t)) for t in np.linspace(0, 6.28, 14)]
            rot = math.radians(90 - (100 + k * 17)) * side
            pts = [((px - x) * math.cos(rot) - (py - y) * math.sin(rot) + x, (px - x) * math.sin(rot) + (py - y) * math.cos(rot) + y) for px, py in leaf]
            draw.polygon(pts, fill=color)


def counted(text, t):
    """«20.000.000» o «100%» a medio contar (t de 0 a 1), con los mismos separadores."""
    digits = "".join(c for c in text if c.isdigit())
    if not digits or t >= 1:
        return text
    now = str(int(int(digits) * t)).rjust(len(digits), " ")
    out, k = [], 0
    for c in text:
        if c.isdigit():
            out.append(now[k])
            k += 1
        else:
            out.append(c if k == 0 or now[k - 1] != " " else " ")
    return "".join(out).strip()


def panel(pop, value):
    """Cartel con datos: portada a la izquierda, dato grande y quién lo dice."""
    kind, w, h = pop["kind"], 1180, 470
    light = kind == "score"
    back = (247, 247, 250) if light else INK
    im = Image.new("RGBA", (w, h), back + (255,))
    d = ImageDraw.Draw(im)
    if not light:
        for x in range(w):
            k = x / w
            d.line((x, 0, x, h), fill=(int(20 + 26 * k), int(22 + 12 * k), int(36 + 46 * k), 255))
        d.rectangle((0, 0, w, 9), fill=(GOLD if kind == "award" else YELLOW) + (255,))
        d.rectangle((0, h - 9, w, h), fill=(GOLD if kind == "award" else YELLOW) + (255,))
    left = 46
    if pop.get("image"):
        cover_ = fit(Image.open(pop["image"]).convert("RGB"), 330, h - 56)
        im.paste(rounded(cover_, 14), (28, (h - cover_.height) // 2), rounded(cover_, 14))
        left = 28 + cover_.width + 46
    room, mid = w - left - 46, left + (w - left - 46) / 2
    detail, source = pop.get("detail") or "", pop.get("source") or ""
    if kind == "award":
        laurel(d, mid, h * 0.43, 150, GOLD + (255,))
        lines = wrap(value.upper(), 62, 250)[:3]
        for k, l in enumerate(lines):
            text_at(d, (mid, h * 0.42 + (k - (len(lines) - 1) / 2) * 62), l, 60, WHITE + (255,), 250, anchor="mm")
        text_at(d, (mid, h - 62), detail, 46, GOLD + (255,), room, SEMI, "mm")
    else:
        text_at(d, (left, h * 0.34), value, 176 if len(value) < 7 else 132, (INK if light else YELLOW) + (255,), room - (250 if light and len(value) < 7 else 0))
        text_at(d, (left, h * 0.63), detail[:1].upper() + detail[1:], 58, ((70, 72, 84) if light else WHITE) + (255,), room, SEMI)
        if pop.get("logo"):
            logo = fit(trimmed(pop["logo"]), min(room, 420), 74)
            im.alpha_composite(logo, (int(left), int(h * 0.76)))
        elif source:
            text_at(d, (left, h * 0.83), source, 44, ((120, 122, 134) if light else (196, 198, 212)) + (255,), room, SEMI)
    return rounded(im, 28)


class Pop:
    """Un cartel: sprite con sombra, lugar en pantalla e inclinación."""

    def __init__(self, pop):
        self.pop, self.n, k, of = pop, pop["frames"], pop.get("slot", 0), pop.get("of", 1)
        self.first = pop["first"]  # cuadro del cartel en el que arranca esta toma
        self.counts = pop["kind"] in ("score", "count")
        self.tilt = (-2.0 if of == 1 else (-4.5, 3.5, -2.5, 4.5, -3.5)[k % 5])
        self.from_below = k % 2 == 0
        self.cy = H * 0.425 + (0 if of < 3 else (-26 if k % 2 else 26))
        self.cx = W / 2 if of == 1 else W * (0.5 + (k - (of - 1) / 2) * min(0.36, 0.80 / of))
        if pop["kind"] == "image":
            mw, mh = {1: (980, 640), 2: (640, 600), 3: (540, 560)}.get(of, (430, 520))
            # La imagen de un juego en Wikipedia a veces es su logo, con fondo transparente.
            logo = pop.get("logo") or (pop["image"] if transparent(pop["image"]) else None)
            if logo:
                img = logo_card(logo, min(760, mw), int(min(760, mw) * 0.56))
            else:
                img = rounded(fit(Image.open(pop["image"]).convert("RGB"), mw, mh), 16, 7)
            self.sprite, self.shadow = self.ready(img)
        elif not self.counts:
            self.sprite, self.shadow = self.ready(panel(pop, pop["title"]))

    def ready(self, img):
        img = img.rotate(self.tilt, Image.BICUBIC, expand=True)
        a = cv2.copyMakeBorder(premultiplied(img), 70, 70, 70, 70, cv2.BORDER_CONSTANT, value=(0, 0, 0, 0))
        glow = cv2.GaussianBlur(a[:, :, 3], (0, 0), 22)
        return a, np.dstack([np.zeros((*glow.shape, 3), np.float32), glow * 0.80])

    def draw(self, img, i, _):
        f = self.first + i
        left = self.n - 1 - f
        if f < 0 or left < 0:
            return
        if self.counts:  # la cifra sube mientras el cartel se acomoda
            t = min(1.0, max(0.0, (f - 3) / 20))
            if t < 1 or not hasattr(self, "done"):
                self.sprite, self.shadow = self.ready(panel(self.pop, counted(self.pop["title"], ease_out(t))))
                if t >= 1:
                    self.done = True
        side, dy, speed = (1 if self.from_below else -1), 0.0, 0.0
        travel = H * 0.95
        if f < POP_IN:
            go = lambda x: side * travel * (1 - ease_out(x / POP_IN))
            dy, speed = go(f + 1), abs(go(f + 1) - go(f))
        elif f < POP_IN + 6:
            dy = -side * 13 * math.sin((f - POP_IN + 1) / 7 * math.pi)  # se pasa apenas y vuelve
        if left < POP_OUT:
            t = (POP_OUT - left) / POP_OUT
            dy, speed = side * travel * t * t, travel * 2 * t / POP_OUT
        spr, shade = self.sprite, self.shadow
        if speed > 12:
            blur = int(min(speed * 0.55, 190)) | 1
            spr = cv2.blur(cv2.copyMakeBorder(spr, blur // 2, blur // 2, 0, 0, cv2.BORDER_CONSTANT, value=(0, 0, 0, 0)), (1, blur))
        z = 1 + 0.035 * f / max(1, self.n)
        paste(img, shade, self.cx + 10, self.cy + 20 + dy, z)
        paste(img, spr, self.cx, self.cy + dy, z)


class EndCard:
    """Pantalla final: pregunta, canal y una ventana con el plano nítido, donde va el elemento de video de YouTube."""

    BOX = (1010, 290, 800, 450)

    def __init__(self, pop):
        self.n, self.first = pop["frames"], pop["first"]
        self.title = Words([(pop["title"].upper(), 112, YELLOW, 10, BOLD), (pop["detail"], 50, WHITE, 6, SEMI)], 500, 270, stagger=3, start=8)
        self.logo = premultiplied(fit(trimmed(pop["logo"]), 560, 300)) if pop.get("logo") else None
        self.label = sprite("SIGUE VIENDO", 50, YELLOW, 6)

    def draw(self, img, i, _, sharp=None):
        f = self.first + i
        x, y, w, h = self.BOX
        e = ease_out((f - 14) / 12)
        if e > 0 and sharp is not None:
            dx = int((W - x) * (1 - e))
            x0, vis = x + dx, min(w, W - x - dx)
            if vis > 12:
                win = cv2.resize(sharp, (w, h), interpolation=cv2.INTER_AREA)
                cv2.rectangle(img, (x0 - 7, y - 7), (x0 + w + 6, y + h + 6), YELLOW[::-1], -1)
                img[y:y + h, x0:x0 + vis] = win[:, :vis]
            paste(img, self.label, x + w / 2 + dx, y - 52)
        self.title.draw(img, f, self.n + 99)
        t = (f - 20) / 10
        if t > 0 and self.logo is not None:
            pulse = 1 + 0.018 * math.sin(f / 9)
            paste(img, self.logo, 500, 610, (0.5 + 0.5 * ease_out(t) + 0.10 * math.sin(min(1, t) * math.pi)) * pulse, min(1, t * 2))
        left = self.n - 1 - f
        if left < 30:
            img[:] = cv2.convertScaleAbs(img, alpha=ease_in_out(left / 30))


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
    pops = [EndCard(p) if p["kind"] == "end" else Pop(p) for p in shot.get("pops") or []]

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
        sharp = img
        if shot.get("end"):
            img = cv2.resize(cv2.GaussianBlur(cv2.resize(img, (W // 4, H // 4), interpolation=cv2.INTER_AREA), (0, 0), 4), (W, H))
            img = cv2.convertScaleAbs(img, alpha=0.42)
        img = vignette(img)
        for text in (layer.label if layer else None, card, hook):
            if text:
                text.draw(img, i, n)
        for pop in pops:
            pop.draw(img, i, n, sharp) if isinstance(pop, EndCard) else pop.draw(img, i, n)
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


def snap(rng):
    """Aparece un cartel: dos golpecitos brillantes (como un obturador) sobre un «pop» grave y corto."""
    n = int(0.17 * RATE)
    t = np.arange(n) / RATE
    x = rng.standard_normal(n)
    bright = np.diff(x, prepend=0.0)  # más agudos que graves
    env = np.exp(-t * 60) + 0.75 * np.where(t > 0.055, np.exp(-(t - 0.055) * 42), 0)
    body = np.sin(2 * np.pi * (210 * t + 900 * t * t)) * np.exp(-t * 38)
    y = bright / np.abs(bright).max() * env * 0.9 + body * 0.55
    y[:48] *= np.linspace(0, 1, 48)
    return y / np.abs(y).max()


def sfx(shots, fps, seconds, path, pops=()):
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
    pop, rise = snap(rng), whoosh(0.30, rng, 500, 5200)
    for p in pops:
        t = p["start"] / fps
        if p["kind"] == "end":
            add(zoom, t - 0.05, 0.10)
            add(pop, t + 0.55, 0.14)
            add(pop, t + 0.80, 0.12)
            continue
        add(rise, t - 0.06, 0.060)
        add(pop, t + 0.13, 0.17)
        if p["kind"] in ("score", "count"):
            for k in range(9):  # la cifra sube
                add(click, t + 0.16 + 0.068 * k, 0.030)
            add(pop, t + 0.80, 0.09)
        if p["kind"] == "award":
            add(bass, t + 0.12, 0.10)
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
    pops, at = tl.get("pops") or [], 0
    for k, s in enumerate(shots):
        s = dict(s, fps=fps, next=shots[k + 1]["cut"] if k + 1 < len(shots) else None)
        s.setdefault("seed", k * 7 + 3)
        # Un cartel sigue en pantalla aunque debajo corte: cada toma dibuja su parte.
        mine = [dict(p, first=at - p["start"]) for p in pops if p["start"] < at + s["frames"] and p["start"] + p["frames"] > at]
        if mine:
            s["pops"] = mine
        at += s["frames"]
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
    sfx(shots, fps, tl["seconds"], os.path.join(folder, "sfx.wav"), pops)
    print("edit: listo", flush=True)


if __name__ == "__main__":
    main()
