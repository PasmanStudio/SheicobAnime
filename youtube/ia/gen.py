"""Imágenes en estilo anime para lo que no tiene metraje oficial, en CPU y sin claves.
Modelo: Animagine XL 4.0 (CreativeML OpenRAIL++-M, permite uso comercial). Entiende etiquetas, no frases.
Uso: python gen.py <pedidos.json> <nombre> <semilla> <salida.png>"""
import gc
import json
import sys
import time

import torch
from diffusers import EulerAncestralDiscreteScheduler, StableDiffusionXLPipeline, UNet2DConditionModel

MODEL = "cagliostrolab/animagine-xl-4.0"
QUALITY = "masterpiece, high score, great score, absurdres"
NEGATIVE = ("lowres, bad anatomy, bad hands, text, error, missing finger, extra digits, fewer digits, cropped, worst quality, "
            "low quality, low score, bad score, average score, signature, watermark, username, logo, blurry, nsfw, sensitive")

orders, name, seed, out = sys.argv[1], sys.argv[2], int(sys.argv[3]), sys.argv[4]
with open(orders, encoding="utf-8") as f:
    order = json.load(f)[name]
torch.set_num_threads(4)

# Primero los textos, y se sueltan los codificadores: con la UNet en float32 no entran juntos en 16 GB.
pipe = StableDiffusionXLPipeline.from_pretrained(MODEL, unet=None, torch_dtype=torch.float32)
pipe.scheduler = EulerAncestralDiscreteScheduler.from_config(pipe.scheduler.config)

def chunks(text):
    """Etiquetas en tandas de 75 tokens o menos: CLIP corta ahí, y las de calidad van al final."""
    out = [[]]
    for tag in text.split(", "):
        if len(pipe.tokenizer(", ".join(out[-1] + [tag])).input_ids) > 77:
            out.append([])
        out[-1].append(tag)
    return [", ".join(c) for c in out]


pos_text = chunks(f"{order['prompt']}, {QUALITY}")
neg_text = chunks(", ".join(filter(None, [NEGATIVE, order.get("negative")])))
size = max(len(pos_text), len(neg_text))
with torch.no_grad():
    parts = [pipe.encode_prompt(prompt=(pos_text + [""] * size)[i], negative_prompt=(neg_text + [""] * size)[i], device="cpu",
                                num_images_per_prompt=1, do_classifier_free_guidance=True) for i in range(size)]
pos, neg = torch.cat([p[0] for p in parts], 1), torch.cat([p[1] for p in parts], 1)
pooled, neg_pooled = parts[0][2], parts[0][3]
pipe.text_encoder = pipe.text_encoder_2 = None
gc.collect()
pipe.unet = UNet2DConditionModel.from_pretrained(MODEL, subfolder="unet", torch_dtype=torch.float32, low_cpu_mem_usage=True)
pipe.unet.to(memory_format=torch.channels_last)
pipe.vae.enable_slicing()

start = time.time()
image = pipe(prompt_embeds=pos, negative_prompt_embeds=neg, pooled_prompt_embeds=pooled, negative_pooled_prompt_embeds=neg_pooled,
             width=1344, height=768, num_inference_steps=order.get("steps", 28), guidance_scale=order.get("cfg", 5.0),
             generator=torch.Generator("cpu").manual_seed(seed)).images[0]
image.save(out)
print(name, seed, round((time.time() - start) / 60, 1), "min")
