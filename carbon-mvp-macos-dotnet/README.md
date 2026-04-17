# Carbon MVP macOS — dashboard local (sans sudo)

Clone macOS du MVP Windows :

- serveur local `http://127.0.0.1:8787`
- dashboard temps réel
- `samples.csv` dans le dossier courant
- estimation conso basée CPU (MVP non invasif)

## Lancer (dev)

```bash
cd "carbon-mvp-macos-dotnet/src"
dotnet run
```

Ouvre ensuite `http://127.0.0.1:8787`.

## Publier (app portable)

### Apple Silicon

```bash
dotnet publish -c Release -r osx-arm64 /p:PublishSingleFile=true /p:SelfContained=true
```

### Intel

```bash
dotnet publish -c Release -r osx-x64 /p:PublishSingleFile=true /p:SelfContained=true
```

## Notes

- Pour récupérer le nom de l’app au premier plan, on utilise `osascript` (System Events). Selon tes réglages macOS, le titre de fenêtre peut être vide tant que l’app n’a pas les droits “Accessibilité”.
- Pour une mesure “watts réels” sur Mac, il faudra une variante avec `powermetrics` (souvent `sudo`).

