#!/usr/bin/env bash
# Empaqueta y CIFRA el catálogo de planos de una serie para el workflow youtube-video.yml.
# Uso: youtube/catalog/pack.sh <slug> [carpeta del catálogo]
# Pide la clave (la de la voz, VOICE_REF_PASSPHRASE) y deja <slug>.tar.gpg en una carpeta temporal.
# Las hojas de contacto (sheets/) no viajan: el render no las usa.
set -euo pipefail
slug="${1:?uso: pack.sh <slug> [carpeta]}"
case "$slug" in *[!a-z0-9-]*) echo "slug inválido: $slug" >&2; exit 1;; esac
dir="${2:-youtube-output/catalog/$slug}"
[ -f "$dir/catalog.json" ] || { echo "no existe $dir/catalog.json" >&2; exit 1; }
out="$(mktemp -d)/$slug.tar.gpg"
read -rsp "Clave (VOICE_REF_PASSPHRASE): " pass; echo
tar -C "$dir" --exclude=./sheets -cf - . |
  gpg --batch --yes --pinentry-mode loopback --passphrase-fd 3 --symmetric --cipher-algo AES256 -o "$out" 3<<< "$pass"
ls -lh "$out"
echo "Subir: gh release upload youtube-catalog '$out' --repo PasmanStudio/SheicobAnime --clobber"
