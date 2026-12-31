"""Crea una voz por descripción con VoxCPM2 (sin copiar a nadie) y prueba si se puede reutilizar.

1. Genera varios moldes con la misma descripción y elige uno: que diga el texto, a ritmo medio y con melodía.
2. Con ese molde de timbre y de entonación (la receta "timbre": "pron" de tts_shard.py) lee otros textos.
3. Mide cuánto se parece la voz entre el molde y cada lectura.

Uso: python crear.py <voz> <semilla> <carpeta de salida>
"""
import difflib
import json
import os
import re
import sys
import time
import unicodedata

import librosa
import numpy as np
import soundfile as sf
import torch
import voxcpm.model.voxcpm2 as vox
from faster_whisper import WhisperModel
from voxcpm import VoxCPM

AQUI = os.path.dirname(os.path.abspath(__file__))
MOLDES = 4


def letras(texto):
    texto = unicodedata.normalize("NFD", texto.lower())
    return re.sub(r"[^a-z0-9 ]", "", "".join(c for c in texto if unicodedata.category(c) != "Mn"))


def leer_json(ruta):
    with open(ruta, encoding="utf-8") as f:
        return json.load(f)


def main():
    nombre, semilla, salida = sys.argv[1], int(sys.argv[2]), sys.argv[3]
    os.makedirs(salida, exist_ok=True)
    datos = leer_json(os.path.join(AQUI, "voces.json"))
    pronunciacion = {**leer_json(os.path.join(AQUI, "..", "pronunciations.json")), **datos["grafias"]}
    vox.pick_runtime_dtype = lambda device, configured: "float32"
    modelo = VoxCPM.from_pretrained("openbmb/VoxCPM2", load_denoiser=False)
    oido = WhisperModel("small", device="cpu", compute_type="int8")
    sr = modelo.tts_model.sample_rate

    def medir(wav, texto):
        y = librosa.resample(wav, orig_sr=sr, target_sr=16000)
        dicho = " ".join(s.text.strip() for s in oido.transcribe(y, language="es", beam_size=3, condition_on_previous_text=False)[0])
        f0 = librosa.pyin(y, fmin=65, fmax=400, sr=16000, frame_length=1024, hop_length=256)[0]
        f0 = f0[~np.isnan(f0)]
        media = float(np.median(f0)) if len(f0) else 0.0
        return {"segundos": round(len(y) / 16000, 1), "ppm": round(60 * len(texto.split()) / (len(y) / 16000)),
                "hz": round(media), "melodia": round(float(np.std(12 * np.log2(f0 / media))), 1) if media else 0.0,
                "parecido_texto": round(difflib.SequenceMatcher(None, letras(texto), letras(dicho), autojunk=False).ratio(), 3),
                "preguntas": f"{dicho.count('?')}/{texto.count('?')}", "oido": dicho}

    def decir(texto, sem, **molde):
        torch.manual_seed(sem)
        t = time.time()
        wav = np.asarray(modelo.generate(text=texto, cfg_value=2.0, inference_timesteps=10, normalize=False, **molde), dtype=np.float32)
        wav = librosa.effects.trim(wav, top_db=45)[0]
        print(f"{len(wav) / sr:.1f} s de audio en {time.time() - t:.0f} s", flush=True)
        return wav

    informe = {"voz": nombre, "semilla": semilla, "descripcion": datos["voces"][nombre], "moldes": [], "lecturas": {}}
    mejor = None
    for k in range(MOLDES):
        wav = decir(f"({datos['voces'][nombre]}){datos['molde']}", semilla * 1000 + k)
        m = medir(wav, datos["molde"])
        si, pide = map(int, m["preguntas"].split("/"))
        # Ritmo medio, voz de hombre y melodía: el modelo copia todo eso del molde.
        m["puntos"] = round(40 * (1 - m["parecido_texto"]) + abs(m["ppm"] - 175) / 12 + 2 * max(0, 5 - m["melodia"])
                            + 1.5 * max(0, pide - si) + (6 if not 80 <= m["hz"] <= 175 else 0), 2)
        informe["moldes"].append(m)
        print(k, m, flush=True)
        sf.write(os.path.join(salida, f"molde_{k}.wav"), wav, sr)
        if mejor is None or m["puntos"] < mejor[0]:
            mejor = (m["puntos"], k, wav)
    molde = os.path.join(salida, "molde.wav")
    sf.write(molde, mejor[2], sr)
    informe["molde_elegido"] = mejor[1]

    audios = {"molde": mejor[2]}
    for titulo, texto in datos["textos"].items():
        dicho = texto
        if titulo == "nombres":
            for original, como in sorted(pronunciacion.items(), key=lambda p: -len(p[0])):
                dicho = re.sub(rf"(?<!\w){re.escape(original)}(?!\w)", como, dicho)
        wav = decir(dicho, semilla, reference_wav_path=molde, prompt_wav_path=molde, prompt_text=datos["molde"])
        sf.write(os.path.join(salida, f"{titulo}.wav"), wav, sr)
        informe["lecturas"][titulo] = medir(wav, texto)
        audios[titulo] = wav

    try:
        from resemblyzer import VoiceEncoder, preprocess_wav
        codificador = VoiceEncoder("cpu", verbose=False)
        huella = {t: codificador.embed_utterance(preprocess_wav(librosa.resample(w, orig_sr=sr, target_sr=16000))) for t, w in audios.items()}
        informe["huella"] = {t: [round(float(x), 5) for x in h] for t, h in huella.items()}
        informe["misma_voz"] = {t: round(float(np.dot(huella["molde"], h)), 3) for t, h in huella.items()}
    except Exception as e:  # la comparación es un extra: sin ella los audios sirven igual
        informe["misma_voz"] = f"sin medir: {e}"
    with open(os.path.join(salida, "informe.json"), "w", encoding="utf-8") as f:
        json.dump(informe, f, ensure_ascii=False, indent=1)
    print(json.dumps({k: v for k, v in informe.items() if k != "huella"}, ensure_ascii=False, indent=1))


if __name__ == "__main__":
    main()
