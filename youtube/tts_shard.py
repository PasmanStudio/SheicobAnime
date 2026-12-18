"""Genera la voz clonada (Qwen3-TTS) de UNA PARTE de las escenas de un plan.

El workflow youtube-video.yml lo corre en N runners en paralelo: cada uno toma
su parte, así un video de 10 minutos sale en ~15 min en vez de ~2 h (benchmark
del 24-nov-2026 en un runner de 4 CPU: 12,3 s de cómputo por segundo de audio).

La voz se genera por PÁRRAFOS (varias escenas seguidas, hasta ~BLOCK_LETTERS letras)
y no frase por frase: con una toma por frase la entonación caía al final de cada
una y la siguiente arrancaba ~2,8 dB más fuerte, justo donde cambia la imagen
(medido el 15-dic-2026 en 156 empalmes). Scripts/voice_blocks.py parte después cada
párrafo en escenas sin perder una muestra.

Con modelo=voxcpm2 (receta "F" elegida el 18-dic-2026): VoxCPM2 toma el TIMBRE de <ref.wav>
y copia la pronunciación y el ritmo del molde PRON_WAV/PRON_TXT (variables de entorno; si
faltan, el mismo ref). Ahí sí va frase por frase: a cada frase se le recorta el silencio
propio y se le pone una pausa por código (0,5 s tras pregunta, 0,22 s tras punto) dentro de
la escena; entre escenas solo 0,12 s, porque la pausa de fin de escena la pone el render
(VideoRenderService.PauseAfter).

Uso: python tts_shard.py <plan.json> <ref.wav> <ref.txt> <out_dir> <shard> <shards> [modelo=1.7B|voxcpm2]
Escribe out_dir/block_NNN.wav + block_NNN.json ({"scenes": [1, 2, 3], "texts": [...]}).
Un párrafo ya generado con el mismo texto no se repite.
"""
import json
import re
import os
import sys
import time


# ~22 s de voz: más corto vuelve a oírse por pedazos; más largo, Qwen3 empieza a saltear texto.
BLOCK_LETTERS = 340


def blocks(lengths, limit=BLOCK_LETTERS):
    """Índices de escenas seguidas agrupados en párrafos de hasta `limit` letras,
    parejos entre sí (sin un último párrafo de una frase suelta)."""
    total = sum(lengths)
    if not total:
        return []
    target = total / max(1, round(total / limit))
    out, cur, acc, done = [], [], 0, 0
    for i, n in enumerate(lengths):
        cur.append(i)
        acc += n
        if done + acc >= target * (len(out) + 1) - n / 2 or acc >= limit * 1.25:
            out.append(cur)
            done += acc
            cur, acc = [], 0
    if cur:
        if out and acc < limit * 0.35:
            out[-1].extend(cur)
        else:
            out.append(cur)
    return out


def assign(lengths, shards):
    """Reparte escenas entre runners equilibrando letras (lo que cuesta generar):
    la escena más larga va al runner con menos carga. Determinístico: todos los
    runners calculan el mismo reparto sin coordinarse."""
    load = [0] * shards
    owner = {}
    for i in sorted(range(len(lengths)), key=lambda k: (-lengths[k], k)):
        target = min(range(shards), key=lambda s: (load[s], s))
        owner[i] = target
        load[target] += lengths[i]
    return owner


def for_speech(text, pron):
    """Igual que VideoPlan.ForSpeech en C#: palabra completa, términos largos primero."""
    for term in sorted(pron, key=len, reverse=True):
        text = re.sub(rf"(?<![\w]){re.escape(term)}(?![\w])", pron[term], text)
    return text


def sentences(text):
    """Frases de una escena, cada una con su signo final."""
    return [p.strip() for p in re.findall(r"[^.?!…]+[.?!…]+[»\")]*|\S[^.?!…]*$", text) if p.strip()]


def pause_after(sentence):
    """Pausa dentro de la escena: más larga tras una pregunta (el suspenso está en el silencio)."""
    s = sentence.rstrip(" »\")")
    return 0.5 if s.endswith("?") else 0.22 if s[-1:] in ".!…:;" else 0.0


SCENE_GAP = 0.12  # la pausa de fin de escena la agrega el render


def trim(wav, sr):
    """Saca el silencio que VoxCPM2 deja antes y después de cada frase."""
    import numpy as np
    hop = int(sr * 0.01)
    n = len(wav) // hop
    if n == 0:
        return wav
    rms = np.sqrt(np.mean(wav[: n * hop].reshape(n, hop) ** 2, axis=1))
    voiced = np.where(rms > rms.max() * 0.03)[0]
    if len(voiced) == 0:
        return wav
    return wav[max(0, (voiced[0] - 3) * hop): min(len(wav), (voiced[-1] + 6) * hop)]


def qwen3_voice(size, ref_wav, ref_text):
    import torch
    from qwen_tts import Qwen3TTSModel
    model = Qwen3TTSModel.from_pretrained(
        f"Qwen/Qwen3-TTS-12Hz-{size}-Base", device_map="cpu", dtype=torch.float32, attn_implementation="sdpa")
    prompt = model.create_voice_clone_prompt(ref_audio=ref_wav, ref_text=ref_text, x_vector_only_mode=False)

    def say(texts):
        wavs, sr = model.generate_voice_clone(text=" ".join(texts), language="Spanish", voice_clone_prompt=prompt)
        return wavs[0], sr
    return say


def voxcpm2_voice(timbre_wav, pron_wav, pron_text):
    import numpy as np
    from voxcpm import VoxCPM
    model = VoxCPM.from_pretrained("openbmb/VoxCPM2", load_denoiser=False)
    sr = model.tts_model.sample_rate

    def say(texts):
        parts = []
        for k, scene in enumerate(texts):
            frases = sentences(scene)
            for j, f in enumerate(frases):
                wav = model.generate(text=f, prompt_wav_path=pron_wav, prompt_text=pron_text,
                                     reference_wav_path=timbre_wav, cfg_value=2.0, inference_timesteps=10)
                parts.append(trim(np.asarray(wav, dtype=np.float32), sr))
                last = j == len(frases) - 1
                gap = (SCENE_GAP if k < len(texts) - 1 else 0.0) if last else pause_after(f)
                parts.append(np.zeros(int(gap * sr), np.float32))
        return np.concatenate(parts), sr
    return say


def main():
    plan_path, ref_wav, ref_txt, out_dir = sys.argv[1:5]
    shard, shards = int(sys.argv[5]), int(sys.argv[6])
    size = sys.argv[7] if len(sys.argv) > 7 else "1.7B"

    plan = json.load(open(plan_path, encoding="utf-8"))
    pron = {k: v for k, v in (plan.get("pronunciations") or {}).items() if not k.startswith("_") and v}
    glossary = os.path.join(os.path.dirname(os.path.abspath(__file__)), "pronunciations.json")
    if os.path.exists(glossary):  # el glosario del repo pisa lo que sugirió Gemini
        pron.update({k: v for k, v in json.load(open(glossary, encoding="utf-8")).items() if not k.startswith("_") and v})
    texts = [for_speech(s["narration"].strip(), pron) for s in plan["scenes"] if s.get("narration", "").strip()]
    groups = blocks([len(t) for t in texts])
    owner = assign([sum(len(texts[i]) for i in g) for g in groups], shards)
    mine = [b for b in range(len(groups)) if owner[b] == shard]
    print(f"runner {shard + 1}/{shards}: {len(mine)} de {len(groups)} párrafos, "
          f"{sum(len(texts[i]) for b in mine for i in groups[b])} letras", flush=True)
    if not mine:
        return

    import soundfile as sf
    import torch

    torch.set_num_threads(os.cpu_count() or 4)
    os.makedirs(out_dir, exist_ok=True)
    t0 = time.time()
    if size == "voxcpm2":
        say = voxcpm2_voice(ref_wav, os.environ.get("PRON_WAV") or ref_wav,
                            open(os.environ.get("PRON_TXT") or ref_txt, encoding="utf-8").read().strip())
    else:
        say = qwen3_voice(size, ref_wav, open(ref_txt, encoding="utf-8").read().strip())
    print(f"modelo {size} + molde de voz listos en {time.time() - t0:.0f}s", flush=True)

    for b in mine:
        stem = os.path.join(out_dir, f"block_{b + 1:03d}")
        info = {"scenes": [i + 1 for i in groups[b]], "texts": [texts[i] for i in groups[b]]}
        if os.path.exists(stem + ".json") and json.load(open(stem + ".json", encoding="utf-8")) == info:
            continue
        t = time.time()
        torch.manual_seed(1000 + b)
        wav, sr = say(info["texts"])
        sf.write(stem + ".wav", wav, sr)
        json.dump(info, open(stem + ".json", "w", encoding="utf-8"), ensure_ascii=False)
        audio = len(wav) / sr
        print(f"párrafo {b + 1} (escenas {info['scenes'][0]}-{info['scenes'][-1]}): "
              f"{audio:.1f}s de audio en {time.time() - t:.0f}s", flush=True)


if __name__ == "__main__":
    main()
