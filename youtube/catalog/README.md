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

- `kind`: `trailer`, `teaser`, `pv`, `mv`, `opening`, `ending` o `clip`.
- `characters`: personajes que todavía no están en el elenco de AniList (temporada nueva). Van por
  nombre, sin retrato.
- Solo canales oficiales y **sin subtítulos quemados** (ver `youtube/METRAJE.md`).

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

```powershell
dotnet run --project scraper/AnimeIndex.Scraper -c Release -- --youtube --plan <dir>\plan.json `
  --catalog C:\S\SheicobAnime\youtube-output\catalog\cyberpunk-edgerunners --director-only
```

- 1 a 3 llamadas a Gemini (55 escenas por llamada), solo texto: el catálogo + el guion entero.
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
