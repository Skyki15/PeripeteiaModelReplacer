# Peripeteia Model Replacer

BepInEx mod for Peripeteia: replace weapon models with your own from Blender (glTF). No Unity needed.

- Works for guns, magazines, attachments and melee weapons, including the ones enemies carry.
- Models are loaded at runtime from `.glb` files. Only the look changes: damage, muzzle, hand positions and animations stay the game's own.
- Parts of your model can follow the weapon's animated parts (slide, bolt, magazine).
- A reference export writes the game's weapons (meshes, part empties, marker points such as `#MUZZLE` and `#AIM`) as glTF files to model by in Blender.
- Models update in the game within a second when you export them again.

## Install

Requires BepInEx 6 bleeding edge build 793 (`BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip` from https://builds.bepinex.dev/projects/bepinex_be).

Put `ModelReplacer.dll` into `Peripeteia\BepInEx\plugins\ModelReplacer\` and model folders into `BepInEx\plugins\ModelReplacer\Models\`.

## Making models

See [README.txt](README.txt) for the full guide. In short:

1. Turn on `[Modding] ExportReferences` (config file or Mod Configurator) and load a level: the weapons are written to `BepInEx\plugins\ModelReplacer\Reference`.
2. Import the weapon's `.gltf` into Blender and model around the `REF` meshes. Parent moving pieces to the weapon's part empties.
3. Export as glTF Binary (`.glb`) to `BepInEx\plugins\ModelReplacer\Models\<name>\model.glb`.

The reference files contain the game's own models and textures: keep them on your PC, don't share them.

## Building

```
dotnet build -c Release -p:GameDir="C:\path\to\Peripeteia"
```

The game folder must have BepInEx installed and started once (for the `BepInEx\interop` assemblies). The build copies the DLL into `BepInEx\plugins\ModelReplacer`.

## License

MIT
