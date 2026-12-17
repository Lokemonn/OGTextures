# OG Textures

Brings back the OG Gorilla Tag forest textures (forest atlas, stumps, ground, leaves). BepInEx 5.

The textures are built into the DLL, so you only need one file.
It finds the right texture slot by comparing images, so it keeps working after game updates.

Client-side only: only you see the textures, nothing is sent over the network.

## Install

Download `OGTextures.dll` from **Releases**, put it into `Gorilla Tag\BepInEx\plugins` and start the game.

If you use another texture loader, remove it first so they don't fight.

## Keys

| Keys | Action |
| --- | --- |
| Ctrl + O | textures on/off |
| Ctrl + L | reload |

## Extra packs (optional)

More `.pack` files can go into `Gorilla Tag\BepInEx\config\OGTextures`.
They override built-in textures with the same name.

## A texture is in the wrong place?

`BepInEx\LogOutput.log` shows the 3 best matching slots for every texture.
In `BepInEx\config\ogtextures.loader.cfg` set `FesteZuordnung`, for example:

```
forestatlas=4;stump=9
```

## Build

`dotnet build OGTextures.csproj -c Release` (set `GameDir` in the `.csproj` to your Gorilla Tag folder).

## Credits

Textures: "OG Textures" pack by PizzaBander.
