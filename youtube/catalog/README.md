# Catálogo de planos por serie + director de tomas

Para que lo que se ve en cada frase muestre lo que dice la narración (no solo que aparezca el
personaje nombrado), cada serie tiene un **catálogo**: cada plano de sus videos oficiales con una
descripción de lo que muestra. Con el guion entero y ese catálogo, el **director** (Gemini, solo
texto) elige el plano de cada frase y declara los huecos.

Medido el 27-nov-2026 sobre 39 escenas reales de Cyberpunk: Edgerunners (con modelos sustitutos):
las tomas que "muestran lo que dice" pasaron de 14% a 52% y las que "no tienen nada que ver", de
30% a 5%. CLIP texto→imagen (lo de antes) tenía precisión 0,2–0,7.

## 1. El manifiesto (en el repo): `youtube/catalog/<slug>.json`

Solo metadatos: qué videos oficiales entran, con id, temporada y tipo. Nada de metraje.

```json
{
  "series": "Cyberpunk: Edgerunners",
  "approved": true,
  "videos": [
    { "id": "s1-trailer", "youTube": "ax5YUmkWf_Y", "kind": "trailer", "season": 1 },
    { "id": "mv-watson", "youTube": "c8vjJ43bCVY", "kind": "mv", "season": 2 }
  ],
  "characters": ["Weak Kingsley", "Avida Yang"]
}
```

- `kind`: `trailer`, `teaser`, `pv`, `mv`, `opening`, `ending` o `clip`; `game` para el videojuego del
  que habla el guion y `making` para detrás de escena con gente real. Sin `season` si no es de una.
- **Juntá material de TODO lo que nombra el guion**, no solo de la serie: si se habla del videojuego,
  sus tráileres; si se cuenta la historia de dos personajes, sus clips y teasers oficiales; si se habla
  del director, el detrás de escena. Lo que falta acá es lo que después se rellena con otra cosa.
- `characters`: personajes que todavía no están en el elenco de AniList (temporada nueva). Van por
  nombre, sin retrato.
- Solo canales oficiales y **sin subtítulos quemados** (ver `youtube/METRAJE.md`).
- Un clip oficial que no está en YouTube (por ejemplo, del TikTok de la serie) lleva `"page": "https://…"` en
  lugar de `youTube`. No se baja solo: dejar el archivo, ya en horizontal, en `videos/<id>.mp4` del catálogo.

Sin manifiesto, el comando propone uno buscando en YouTube (solo canales verificados, hasta 6 min)
con `"approved": false`: revisarlo, sacar lo que no sirva y poner `true`.

## 2. Armar el catálogo (en LOCAL)

YouTube bloquea yt-dlp en los runners, así que se arma en una máquina propia:

```powershell
$env:Ai__ApiKey = "<clave de Gemini>"
dotnet run --project scraper/AnimeIndex.Scraper -c Release -- --youtube-catalog "Cyberpunk: Edgerunners" `
  --catalog-dir C:\S\SheicobAnime\youtube-output\catalog\cyberpunk-edgerunners
```

- Baja cada video a `videos/`, lo corta en planos con la misma detección de escenas del render
  (`gt(scene,0.3)`, planos de 0,6 s o más), descarta los casi iguales y guarda el fotograma central
  en `frames/`. Un plano igual a uno de otro video comparte su "momento": nunca salen los dos.
- Describe los planos con **Gemini Vision**: una llamada por hoja de contacto de 12 planos
  (`sheets/`), con una hoja del elenco de AniList (retrato + nombre) como referencia. Por plano:
  `desc`, `chars`, `place`, `mood`, `text` (lo que se lee en pantalla) y `usable` (false para
  logos, títulos, créditos, negros, subtítulos encima).
- Cuota: ~20 llamadas por serie, una sola vez (3 videos ≈ 230 planos). Sin grounding. Con
  `--max-calls N` se limita; si se corta (429, tope), volver a correr retoma lo que falta.
  `--max-calls 0` baja y corta sin llamar a Gemini.
- Se agregan videos al manifiesto y se vuelve a correr: solo procesa lo nuevo.

Todo queda en la carpeta del catálogo, **fuera del repo** (es público): `catalog.json`, `videos/`,
`frames/`, `sheets/`, `mentions/` (retratos).

## 3. El director (en cada video)

Antes de elegir planos, divide el guion en **temas** (`topics` en `plan.json`, se puede corregir a mano):

```json
{ "from": 100, "to": 127, "about": "la historia del videoclip", "sources": ["mv-watson"],
  "characters": ["Weak Kingsley", "Avida Yang"], "story": true }
```

- Los planos **y el relleno** salen de `sources`; si no alcanzan, de otro material oficial donde aparezcan
  `characters`; después vuelve un plano del tema que ya salió (la parte que no se vio, o con otro
  encuadre). Nunca otra temporada, otra obra u otro personaje, salvo que la frase los nombre.
- `story: true` (se cuenta paso a paso lo que pasa en un video): planos más largos, en el orden del video,
  y ese video se guarda: antes de la historia solo salen los planos que le sobran. La música también
  cambia de tema al empezar y al terminar.
- Reglas en `ShotFocus.cs`, sin IA.

Y elige los **carteles** (`pops` por escena): imágenes que aparecen encima del metraje cuando la voz las
nombra, con su sonido. `logo: Netflix`, `poster: Kill la Kill`, `photo: Fortnite`,
`score: 100% | reseñas positivas | Rotten Tomatoes`, `award: Anime del Año | Crunchyroll Anime Awards 2023`,
`count: 20.000.000 | copias vendidas | Cyberpunk 2077`. Nunca durante una historia.

Y las **miniaturas** (`thumbnail.posters`, hasta 3 para el "Test & Compare" de Studio): cara grande de un
plano real, 2 o 3 palabras enormes, cinta roja y una foto "prueba" con círculo. El encuadre es automático;
`"mv-watson-101@0.47x1.2"` lo corrige (dónde está la cara a lo ancho y cuánto se acerca). `--thumbnail-only`
rehace solo las miniaturas.

```powershell
dotnet run --project scraper/AnimeIndex.Scraper -c Release -- --youtube --plan <dir>\plan.json `
  --catalog C:\S\SheicobAnime\youtube-output\catalog\cyberpunk-edgerunners --director-only
```

- Unas 7 llamadas a Gemini (temas, planos clave, una cada 40 escenas, carteles), solo texto.
- Por frase: `plano:<id>`, `character:` (solo la primera presentación o si ningún plano lo muestra),
  `poster:`, `card:` o `gap:<qué falta>` con la tarjeta que va en su lugar.
- Se valida en código: el id existe y es usable, ningún plano (ni su mismo momento en otra fuente)
  dos veces, `at` copiado de la narración y en orden. Un personaje ya presentado que vuelve como
  retrato pasa a un plano sin usar donde aparece.
- Las tomas quedan en `plan.json` (`"catalog"` + `shots` con `plano: …`), así un `--plan` no vuelve
  a llamar al director (`--redirect` lo fuerza). Sin `--director-only`, sigue con el render.
- `director.md`: cada frase → la toma elegida con la descripción del plano, y la lista de huecos.
  Después del render suma el tiempo de cada toma. Las correcciones de la validación van a
  `director_validacion.md`.

En el render: cada `plano:` va como clip si dura el 60% de la toma (si no, su fotograma con
movimiento). Si la frase sigue más de lo que se puede mostrar un plano, va el plano siguiente del
mismo video (la misma escena), o el mismo plano otra vez; nunca uno cualquiera. Con catálogo no se
usa CLIP.

## 4. En CI (`youtube-video.yml`)

El catálogo viaja **cifrado** (misma clave que la voz, `VOICE_REF_PASSPHRASE`) como asset del
release `youtube-catalog` del repo. Con `"catalog": "<slug>"` en `youtube/request.json`, los jobs
`plan` (director) y `render` lo bajan y descifran.

Para subirlo (una persona, con la clave):

```bash
youtube/catalog/pack.sh cyberpunk-edgerunners /c/S/SheicobAnime/youtube-output/catalog/cyberpunk-edgerunners
# la primera vez:
gh release create youtube-catalog --repo PasmanStudio/SheicobAnime --prerelease \
  --title "Catálogos de planos (cifrados)" --notes "Material de los videos de YouTube, cifrado."
gh release upload youtube-catalog <archivo .tar.gpg que imprime pack.sh> --repo PasmanStudio/SheicobAnime --clobber
```

También se puede renderizar en local con `--catalog <dir>` (como el resto del pipeline).
