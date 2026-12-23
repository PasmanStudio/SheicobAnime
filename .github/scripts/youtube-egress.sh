#!/usr/bin/env bash
# Deja lista una salida a internet que YouTube NO bloquee, sin intervención.
#
# El "Sign in to confirm you're not a bot" depende de la IP. Medido el
# 22-dic-2026 en 8 runners (8 videos por IP): casi todas dan todo bien o todo
# bloqueado, pero algunas responden a medias, así que un solo video no alcanza.
# Reiniciar el túnel de WARP da otra IP, y con eso se busca una sana ANTES de
# gastar noticias.
#
# Sin cookies a propósito: en esa misma medición no destrabaron las IPs
# bloqueadas, y con el uso empezaron a fallar en IPs que sin ellas andaban.
#
# Escribe en $GITHUB_ENV: YTDLP_PROXY y YT_EGRESS (ok | blocked).
# Siempre sale con 0: qué hacer con un "blocked" lo decide el workflow.
set -u

MAX_IPS="${MAX_IPS:-6}"
BUDGET_SECONDS="${BUDGET_SECONDS:-180}"
WARP_WAIT_SECONDS="${WARP_WAIT_SECONDS:-20}"
# Un solo bloqueo descarta la IP. Un video borrado o restringido no cuenta.
PROBE_VIDEOS="${PROBE_VIDEOS:-81NKxsWgdvM jNQXAC9IVRw IL2yBUx2Lpc Adda8uxkS6A}"
# Puertos UDP en los que atiende WARP (2408 es el normal).
WARP_PORTS=(2408 500 1701 4500)
SOCKS="socks5h://127.0.0.1:1080"

cd "$RUNNER_TEMP" || exit 0

finish() { # estado proxy
  {
    echo "YT_EGRESS=$1"
    echo "YTDLP_PROXY=$2"
  } >> "$GITHUB_ENV"
  echo "Salida a YouTube: $1"
  exit 0
}

# 0 = YouTube responde, 1 = bot-check, 2 = no se pudo saber.
probe() {
  local out video good=0
  for video in $PROBE_VIDEOS; do
    if out=$(timeout 30 yt-dlp --simulate --quiet --no-warnings --js-runtimes node \
               --socket-timeout 15 --proxy "$SOCKS" "https://www.youtube.com/watch?v=$video" 2>&1); then
      good=$((good + 1))
      continue
    fi
    case "$out" in *"Sign in to confirm"*bot*) return 1 ;; esac
    echo "  prueba con $video no concluyente: $(printf '%s' "$out" | tail -n 1 | cut -c1-160)"
  done
  [ "$good" -ge 2 ] && return 0
  return 2
}

start_warp() { # puerto
  pkill -f '[w]ireproxy -c' 2>/dev/null || true
  sleep 1
  sed -E "s/^([[:space:]]*Endpoint[[:space:]]*=.*:)[0-9]+[[:space:]]*$/\1$1/" wp-base.conf > wp.conf
  nohup ./wireproxy -c wp.conf > wireproxy.log 2>&1 &
  local deadline=$((SECONDS + WARP_WAIT_SECONDS))
  while [ "$SECONDS" -lt "$deadline" ]; do
    WARP_IP=$(curl -s -m 5 --proxy "$SOCKS" https://ifconfig.me || true)
    [ -n "$WARP_IP" ] && return 0
    sleep 1
  done
  return 1
}

if [ -z "${WARP_WIREGUARD_CONFIG:-}" ]; then
  echo "::warning::Falta el secret WARP_WIREGUARD_CONFIG — YouTube va a bloquear al runner"
  finish blocked ""
fi

if [ ! -x ./wireproxy ]; then
  # Versión pineada con URL directa (la API de releases devolvía null desde CI).
  curl -sL -o wireproxy.tar.gz \
    "https://github.com/whyvl/wireproxy/releases/download/v1.1.2/wireproxy_linux_amd64.tar.gz"
  tar -xzf wireproxy.tar.gz
fi
(umask 077 && printf '%s\n\n[Socks5]\nBindAddress = 127.0.0.1:1080\n' "$WARP_WIREGUARD_CONFIG" | tr -d '\r' > wp-base.conf)

UNSURE=""
START=$SECONDS
for ((i = 0; i < MAX_IPS; i++)); do
  if [ $((SECONDS - START)) -ge "$BUDGET_SECONDS" ]; then
    echo "se agotaron los $BUDGET_SECONDS s para buscar IP"
    break
  fi
  port=${WARP_PORTS[$((i % ${#WARP_PORTS[@]}))]}
  if ! start_warp "$port"; then
    echo "intento $((i + 1)) (puerto $port): WARP no respondió"
    continue
  fi
  UNSURE=""
  echo "intento $((i + 1)) (puerto $port): WARP arriba, IP de salida $WARP_IP"

  probe
  case $? in
    0) finish ok "$SOCKS" ;;
    1) echo "  bloqueada por YouTube" ;;
    *) UNSURE=1 ;;
  esac
done

# Prueba no concluyente (videos de prueba caídos, yt-dlp roto): no es un bloqueo
# demostrado, así que se sigue con el túnel en vez de relanzar en vano.
if [ -n "$UNSURE" ]; then
  echo "::warning::No se pudo comprobar si YouTube bloquea esta IP — se sigue igual"
  finish ok "$SOCKS"
fi

if curl -s -m 5 --proxy "$SOCKS" https://ifconfig.me > /dev/null; then
  finish blocked "$SOCKS"
fi
finish blocked ""
