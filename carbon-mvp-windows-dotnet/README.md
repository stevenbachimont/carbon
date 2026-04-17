# Carbon MVP Windows — EXE portable (sans Python)

Objectif : un **exécutable portable** (pas d’installation sur le PC cible) qui suit l’**application au premier plan** et produit une **estimation** kWh/gCO₂ basée sur l’activité CPU.

## Build (sur une machine avec .NET SDK)

Prérequis build : .NET 8 SDK installé (sur ton PC de dev ou un CI).

Depuis `carbon-mvp-windows-dotnet/src` :

### EXE x64 (le plus courant)

```bash
dotnet publish -c Release -r win-x64 /p:PublishSingleFile=true /p:SelfContained=true
```

### EXE ARM64 (Surface / PC ARM)

```bash
dotnet publish -c Release -r win-arm64 /p:PublishSingleFile=true /p:SelfContained=true
```

Tu obtiens un EXE dans :

`bin/Release/net8.0-windows/<runtime>/publish/`

## Utilisation (sur n’importe quel PC Windows)

- Copier l’EXE où tu veux
- Double-cliquer (ou lancer depuis un terminal)
- Il écrit `samples.csv` dans le dossier courant
- Dashboard temps réel sur `http://127.0.0.1:8787`
- Arrêt : `Ctrl+C`

## Limites (MVP)

- Estimation basée CPU (pas de watts “réels”)
- Web/visio dans navigateur : heuristique simple (phase 2: extension)
