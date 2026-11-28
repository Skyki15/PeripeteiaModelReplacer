Model Replacer 0.3.3 (Peripeteia)
=================================

Give weapons new models made in Blender: guns, magazines, attachments and
melee weapons. No Unity needed, the mod loads glTF (.glb) and OBJ files
while the game runs. Only the look changes: damage, the muzzle, the hands, the
animations and everything else stay the game's own. Enemies' guns use the
new models too.


FOR PLAYERS
-----------
Put the folders of a model pack into
    BepInEx\plugins\ModelReplacer\Models
Each folder replaces one item, for example Models\Makarov\model.glb.
Weapons that are already in the level keep their old look until they're
spawned again (reload the save or the level).


QUICK START WITH A DOWNLOADED MODEL
-----------------------------------
Many free gun models come as .obj files (with a .mtl file for colours) or
as .glb. Without Blender:
1. Make a folder in Models named after the gun to replace, for example
   Models\Makarov (names: see FOR MODDERS, step 1, or use the name the
   game shows).
2. Put the model in it (the .obj together with its .mtl and textures, or
   the .glb).
3. Put a text file settings.txt next to it with the line
       fit = auto
   The mod then fits the model onto the gun by itself: it turns the
   barrel to where the gun's muzzle is, scales it to the gun's length and
   lines up the front and the top. If the gun ends up the wrong way round,
   write "fit = reversed" instead. Fine-tune with offset, rotation and
   scale (see SETTINGS.TXT). If the model has its magazine built in, add
   the line "magazine = hide": the game's own magazine then isn't drawn
   while it's in the gun (it would show next to the new grip).
The model should stand upright (+Y up), as almost all models do. A fitted
model moves with the part of the gun the hand holds, so it stays in the
hand when reloading; its own parts don't move (the slide stays put): for
that, make the model on the reference files (FOR MODDERS).


FOR MODDERS
-----------
1. Get the reference models. In the Mod Configurator (or in
   BepInEx\config\community.peripeteia.modelreplacer.cfg) switch
   [Modding] ExportReferences on and load a level. A few seconds later
   every weapon, magazine and attachment of the game is written to
       BepInEx\plugins\ModelReplacer\Reference
   (about 50 MB; _list.txt says which file is which item). The setting
   switches itself off again.

2. In Blender: File > Import > glTF 2.0 and pick the item's .gltf file.
   It contains:
   - REF <part>  The game's own model, to model around. These meshes
                 are ignored when your model is loaded, so they can stay
                 in the file.
   - <part>      An empty for every part of the item, named and placed as
                 in the game. Parent a piece of your model to one of them
                 (the slide, the bolt, the magazine, ...) and it moves
                 with that part when the game animates it. Don't move or
                 rename these empties. Some come in with a scale of 100
                 (the game's models were made in centimetres): that's
                 expected.
   - #MUZZLE ... Marker empties at the points the game uses:
                 #MUZZLE      where bullets and the flash come out
                 #AIM         where the eye goes when aiming
                 #RIGHT_HAND  the right hand's grip
                 #LEFT_HAND   the left hand's grip
                 #MAGAZINE    where the magazine goes
                 #SIGHT_MOUNT, #LASER_MOUNT  attachment points
                 #BACK        the back end the game aims from
   The file's origin is the item's origin and the scale is metres: model
   your weapon where the REF model is and it lines up in the game.

3. Export with File > Export > glTF 2.0, format glTF Binary (.glb), with
   the default settings (+Y Up on), and save it as
       BepInEx\plugins\ModelReplacer\Models\<name>\model.glb
   where <name> is the name of the reference file without .gltf.

4. While the game runs, every new export updates the weapons in the level
   within a second (spawn one with the Cheat Menu to look at it). Adding
   or removing parts that follow one of the item's parts, or adding or
   removing materials, only shows on weapons spawned after the change.

OBJ models: the .mtl colours (Kd), transparency (d), shininess (Ns) and
textures (map_Kd, map_Bump) are used; parts can't follow the item's
animated parts (OBJ has no empties).

Materials: Blender's Principled BSDF with PNG or JPG textures: base
colour, metallic, roughness, normal map, ambient occlusion, emission, and
alpha clip (cut-out). Colour values are baked into the textures.
Not supported: see-through glass, a second UV map, texture tiling/offset
(apply it to the UVs instead), rigs and animations (parent the moving
pieces to the item's empties instead).


SETTINGS.TXT
------------
Optional, next to model.glb. All lines are optional:
    replace  = Makarov, SuicideMakarov   items to replace (default: the
                                         folder name; the reference file
                                         name or the name in the game)
    offset   = 0, 0, 0     move the model, metres (x right, y up,
                           z forward)
    rotation = 0, 0, 0     turn it, degrees
    scale    = 1           size (or x, y, z)
    keep     = Slide       original parts to leave visible (part names
                           as in the reference file)
    emission = 1           strength of emissive (glowing) materials
    fit      = auto        fit the model onto the item by itself (see
                           QUICK START); "reversed" turns it round.
                           Leave it out for models made on the reference
                           files: they're already in place
    magazine = hide        don't draw the game's magazine while it's in
                           the gun (for models with their own magazine)


SETTINGS
--------
BepInEx\config\community.peripeteia.modelreplacer.cfg (also in the Mod
Configurator):
[General]
- Enabled           Show the replacement models. Default on.
[Modding]
- AutoReload        Watch the Models folder: a model saved again updates
                    in the game within a second. Default on.
- ExportReferences  Write the reference models in the next level (see
                    above), then switch off again. Default off.
- LogDetails        Write details about each replaced item to the log.
                    Default off.


REQUIREMENTS
------------
- Peripeteia (Steam, PC).
- BepInEx 6 bleeding edge, build 793, Unity IL2CPP x64:
      BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip
  from https://builds.bepinex.dev/projects/bepinex_be
- The reference export reads the game's models from the graphics card and
  needs the game to run on Direct3D 11 (the default). Replacing models
  works with any graphics API.


INSTALLATION
------------
Extract the zip into the Peripeteia game folder, so the mod ends up at
    Peripeteia\BepInEx\plugins\ModelReplacer\ModelReplacer.dll


UNINSTALL
---------
Delete the folder BepInEx\plugins\ModelReplacer (that also removes the
models and the reference export inside it).
