# Reels programados

`programados.json` es el calendario de los reels hechos a mano ("Un día como hoy"). El workflow
`reel-programado.yml` publica el de cada fecha, desde las 12 de Argentina.

## Sumar uno

1. Agregar la entrada: `fecha`, `archivo` (`AAAA-MM-DD-nombre.mp4`), `sha256` (`sha256sum video.mp4`) y `texto`
   (hasta 5 hashtags y sin `@`). Un reel por fecha.
2. Cifrar el video con la clave del secret `REELS_PASSPHRASE` y subirlo:

   ```bash
   gpg --batch --pinentry-mode loopback --passphrase-file clave.txt --cipher-algo AES256 -c 2027-01-05-nombre.mp4
   gh release upload reels-programados 2027-01-05-nombre.mp4.gpg --repo PasmanStudio/SheicobAnime
   ```
3. Con el calendario en `main`, correr el workflow en modo `ensayo`: hace todo menos publicar con el próximo de la
   lista, y avisa si Meta encontró material con derechos de autor (la música).

## Frenar o cambiar

- **Todo:** Actions → *Instagram — Reels programados* → *Disable workflow*.
- **Uno solo:** sacar su entrada del calendario.
- **Cambiar el video:** hay que cambiar también su `sha256`. Con otra huella no se publica.

## Dónde esperan los videos

En el release `reels-programados`, cifrados, y cada uno se borra al publicarse. Es una excepción a la regla de
`AGENTS.md` de no guardar video: vale para ediciones propias de promoción, por unos días y siempre cifradas. Nunca
episodios, nunca sin cifrar y nunca dentro del repo, que es público.

Cualquiera puede bajar el archivo cifrado, así que la clave es la única barrera: tiene que ser larga y al azar.

```bash
openssl rand -base64 36 | tr -d '\n' > clave.txt
gh secret set REELS_PASSPHRASE --repo PasmanStudio/SheicobAnime < clave.txt
gh release create reels-programados --repo PasmanStudio/SheicobAnime --prerelease \
  --title "Reels programados (cifrados)" --notes "Material propio de Instagram, cifrado."
```
