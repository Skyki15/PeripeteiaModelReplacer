using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Il2CppInterop.Runtime;
using ModelReplacer.Gltf;
using UnityEngine;

namespace ModelReplacer;

/// <summary>
/// Writes a reference model of every weapon, magazine, attachment and melee weapon to the Reference folder, for
/// modelling replacements in Blender (File > Import > glTF):
///   - an empty for every part of the item, named and placed as in the game ("Slide", "Mag", ...). Model parts
///     parented to one of these follow that part when the game animates it;
///   - "#MUZZLE", "#AIM", "#RIGHT_HAND", "#LEFT_HAND", "#MAGAZINE", ... marker empties at the points the game uses
///     (where bullets come out, where the eye goes when aiming, where the hands hold it, ...);
///   - "REF &lt;part&gt;" meshes: the game's own model, for size and placement. They're ignored when the model is
///     loaded, so they can stay in the file.
/// The item's origin is the file's origin. Textures go to Reference\Textures, shared between the files.
/// Runs once in a level when [Modding] ExportReferences is switched on, then switches it off again.
/// </summary>
internal static class Exporter
{
    private static float _nextCheck;
    private static bool _told;
    private static readonly Dictionary<IntPtr, string> TexFiles = new();
    private static readonly HashSet<string> TexNames = new(StringComparer.OrdinalIgnoreCase);

    public static string RefDir => Path.Combine(Plugin.Dir, "Reference");
    private static string TexDir => Path.Combine(RefDir, "Textures");

    private enum Phase { Idle, Reading }
    private static Phase _phase;
    private static float _readStart;
    private static List<(GameObject go, ItemInfo ii, string kind)> _items;

    public static void Tick()
    {
        if (!Plugin.ExportReferences.Value) { _told = false; _phase = Phase.Idle; return; }
        float now = Time.unscaledTime;
        if (_phase == Phase.Reading)
        {
            // Waiting for the render thread to copy the meshes' buffers back from the graphics card.
            if (!D3D11Reader.Done && now - _readStart < 20f) return;
            if (!D3D11Reader.Done) Plugin.L.LogWarning("Reference export: the graphics card copy didn't finish in time; the meshes it holds are left out.");
            else if (D3D11Reader.Error != null) Plugin.L.LogWarning($"Reference export: reading from the graphics card: {D3D11Reader.Error}");
            Finish();
            return;
        }
        if (now < _nextCheck) return;
        _nextCheck = now + 2f;
        // The game's item prefabs are all loaded in a level: wait for the player to be there.
        var player = UnityEngine.Object.FindObjectOfType(Il2CppType.Of<PlayerShootScript>());
        if (player == null)
        {
            if (!_told) Plugin.L.LogInfo("Reference export: waiting for a level to be loaded.");
            _told = true;
            return;
        }
        try { Begin(); }
        catch (Exception e)
        {
            Plugin.L.LogError($"Reference export failed: {e}");
            _phase = Phase.Idle;
            Plugin.ExportReferences.Value = false;
        }
    }

    private static string Kind(GameObject go)
    {
        if (go.GetComponent<Shoot>() is { } s && Util.Alive(s)) return "gun";
        if (go.GetComponentInChildren<meleeWeapon>(true) is { } m && Util.Alive(m)) return "melee";
        if (go.GetComponent<ammobox>() is { } a && Util.Alive(a)) return "ammo";
        if (go.GetComponentInChildren<GunAttachment>(true) is { } g && Util.Alive(g)) return "attachment";
        return null;
    }

    private static Mesh MeshOf(Renderer r)
    {
        if (r.TryCast<MeshRenderer>() is not null)
        {
            var mf = r.GetComponent<MeshFilter>();
            return Util.Alive(mf) ? mf.sharedMesh : null;
        }
        return r.TryCast<SkinnedMeshRenderer>() is { } smr ? smr.sharedMesh : null;
    }

    /// <summary>Finds the items, then asks the render thread for the buffers of the meshes the game keeps unreadable.</summary>
    private static void Begin()
    {
        _items = new List<(GameObject go, ItemInfo ii, string kind)>();
        var seen = new HashSet<IntPtr>();
        foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppType.Of<ItemInfo>()))
        {
            var ii = obj?.TryCast<ItemInfo>();
            if (!Util.Alive(ii)) continue;
            var go = ii.gameObject;
            if (go.scene.IsValid() || ii.transform.parent != null || !seen.Add(go.Pointer)) continue; // prefabs only
            string kind = Kind(go);
            if (kind != null) _items.Add((go, ii, kind));
        }
        var buffers = new HashSet<IntPtr>();
        var meshes = new HashSet<IntPtr>();
        foreach (var (go, _, _) in _items)
            foreach (var r in go.GetComponentsInChildren<Renderer>(true))
            {
                if (!Util.Alive(r)) continue;
                var mesh = MeshOf(r);
                if (!Util.Alive(mesh) || mesh.isReadable || !meshes.Add(mesh.Pointer)) continue;
                foreach (var b in MeshReader.Buffers(mesh)) buffers.Add(b);
            }
        if (buffers.Count > 0 && D3D11Reader.Supported)
        {
            Plugin.L.LogInfo($"Reference export: {_items.Count} item(s); copying {buffers.Count} buffer(s) of {meshes.Count} mesh(es) back from the graphics card.");
            D3D11Reader.Request(buffers);
            _phase = Phase.Reading;
            _readStart = Time.unscaledTime;
            return;
        }
        if (buffers.Count > 0)
            Plugin.L.LogWarning($"Reference export: the game isn't running on Direct3D 11 ({SystemInfo.graphicsDeviceType}), so the {meshes.Count} mesh(es) it keeps on the graphics card are left out.");
        Finish();
    }

    private static void Finish()
    {
        try { Write(); }
        catch (Exception e) { Plugin.L.LogError($"Reference export failed: {e}"); }
        finally
        {
            _phase = Phase.Idle;
            _items = null;
            D3D11Reader.Clear();
            Plugin.ExportReferences.Value = false;
        }
    }

    private static void Write()
    {
        var t0 = DateTime.UtcNow;
        var items = _items ?? new List<(GameObject go, ItemInfo ii, string kind)>();
        Directory.CreateDirectory(TexDir);
        TexFiles.Clear();
        TexNames.Clear();
        var list = new StringBuilder();
        list.Append("Reference models (file, kind, name in the game). Make a folder named like the file in\r\n");
        list.Append("BepInEx\\plugins\\ModelReplacer\\Models and put your model.glb in it.\r\n\r\n");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int done = 0, unreadable = 0;
        _gpuReads = 0;
        _gpuChecked = 0;
        foreach (var (go, ii, kind) in items.OrderBy(i => i.kind).ThenBy(i => i.go.name, StringComparer.OrdinalIgnoreCase))
        {
            if (!Util.Alive(go)) continue;
            string name = Util.SafeFileName(Replacer.PrefabName(go.name));
            string file = name;
            for (int k = 2; !names.Add(file); k++) file = $"{name}~{k}";
            try
            {
                ExportOne(go, Path.Combine(RefDir, file + ".gltf"), out int skipped);
                unreadable += skipped;
                done++;
                list.Append($"{file,-28} {kind,-11} {(ii.ItemName ?? "").Trim()}\r\n");
            }
            catch (Exception e) { Plugin.L.LogWarning($"Reference export of '{go.name}' failed: {e.Message}"); }
        }
        File.WriteAllText(Path.Combine(RefDir, "_list.txt"), list.ToString(), Encoding.ASCII);
        File.WriteAllText(Path.Combine(RefDir, "_README.txt"), Readme, Encoding.ASCII);
        Plugin.L.LogInfo($"Reference export: {done} item(s) written to {RefDir} with {TexFiles.Count} texture(s)"
                         + (_gpuReads > 0 ? $"; {_gpuReads} mesh(es) read back from the graphics card" : "")
                         + (unreadable > 0 ? $"; {unreadable} mesh(es) couldn't be read and were left out" : "")
                         + $" ({(DateTime.UtcNow - t0).TotalSeconds:0.0} s).");
    }

    // The points the game looks up by name when a gun starts (Shoot.onStart: findTransformInChildren).
    private static readonly (string label, Func<Shoot, Transform> get, string[] names)[] GunMarkers =
    {
        ("MUZZLE", s => s.muzzle, new[] { "Muzzle" }),
        ("BACK", s => s.back, new[] { "Back" }),
        ("AIM", s => s.AimPosition, new[] { "SightPoint" }),
        ("MAGAZINE", s => s.magPosition, new[] { "MagPoint", "MagPosition" }),
        ("RIGHT_HAND", s => s.RightGrab, new[] { "GrabPoint" }),
        ("LEFT_HAND", s => s.LeftGrab, new[] { "LeftGrab" }),
        ("SIGHT_MOUNT", s => s.sightAttachment, new[] { "SightAttachment" }),
        ("LASER_MOUNT", s => s.laserAttachment, new[] { "LaserAttachment" }),
    };

    private static Transform FindDeep(Transform t, string name, int depth = 0)
    {
        if (depth > 64) return null;
        for (int i = 0; i < t.childCount; i++)
        {
            var c = t.GetChild(i);
            if (c.name == name) return c;
            var r = FindDeep(c, name, depth + 1);
            if (r is not null) return r;
        }
        return null;
    }

    private static int _gpuReads, _gpuChecked;

    private static void ExportOne(GameObject go, string path, out int unreadable)
    {
        unreadable = 0;
        var w = new GltfWriter();
        var root = go.transform;
        var parts = Replacer.Parts(root);
        var nodeOf = new Dictionary<IntPtr, int>();
        var nameOf = new Dictionary<IntPtr, string>();
        foreach (var (name, t) in parts)
        {
            var parent = t.parent;
            int pn = parent is not null && nodeOf.TryGetValue(parent.Pointer, out int p) ? p : -1;
            var lp = t.localPosition;
            var lr = t.localRotation;
            var ls = t.localScale;
            nodeOf[t.Pointer] = w.AddNode(name, pn, new[] { -lp.x, lp.y, lp.z }, new[] { lr.x, -lr.y, -lr.z, lr.w }, new[] { ls.x, ls.y, ls.z });
            nameOf[t.Pointer] = name;
        }

        var shoot = go.GetComponent<Shoot>();
        if (Util.Alive(shoot))
            foreach (var (label, get, names) in GunMarkers)
            {
                Transform t = null;
                try { t = get(shoot); } catch { }
                if (t is null || !Util.Alive(t))
                    foreach (var n in names)
                        if ((t = FindDeep(root, n)) is not null) break;
                if (t is null || !Util.Alive(t)) continue;
                if (t.Pointer == root.Pointer) w.AddNode("#" + label, -1);
                else if (nodeOf.TryGetValue(t.Pointer, out int n2)) w.AddNode("#" + label, n2);
            }

        // The game's meshes, each under its own part (in that part's own space, as the game draws it).
        var mats = new Dictionary<IntPtr, int>();
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!Util.Alive(r)) continue;
            Mesh mesh = null;
            if (r.TryCast<MeshRenderer>() is not null)
            {
                var mf = r.GetComponent<MeshFilter>();
                if (Util.Alive(mf)) mesh = mf.sharedMesh;
            }
            else if (r.TryCast<SkinnedMeshRenderer>() is { } smr) mesh = smr.sharedMesh;
            else continue;
            if (!Util.Alive(mesh)) continue;
            var data = MeshReader.Read(mesh, D3D11Reader.Get);
            if (data == null) { unreadable++; continue; }
            if (!mesh.isReadable)
            {
                _gpuReads++;
                if (_gpuChecked < 3)
                {
                    _gpuChecked++;
                    var b = mesh.bounds;
                    float tol = 0.01f * Math.Max(1f, b.size.magnitude);
                    bool match = (data.Min - b.min).magnitude < tol && (data.Max - b.max).magnitude < tol;
                    Plugin.L.LogInfo($"Reference export: '{mesh.name}' read from the graphics card: {data.V.Length} vertices, bounds {data.Min} - {data.Max}, the game says {b.min} - {b.max}: " + (match ? "they match." : "THEY DO NOT MATCH."));
                }
            }

            var t = r.transform;
            string part = nameOf.TryGetValue(t.Pointer, out var pn) ? pn : t.name;
            int n = data.V.Length;
            var pos = new float[n * 3];
            var nor = data.N != null ? new float[n * 3] : null;
            var tex = data.UV != null ? new float[n * 2] : null;
            for (int i = 0; i < n; i++)
            {
                var v = data.V[i];
                pos[3 * i] = -v.x; pos[3 * i + 1] = v.y; pos[3 * i + 2] = v.z;
                if (nor != null) { var q = data.N[i]; nor[3 * i] = -q.x; nor[3 * i + 1] = q.y; nor[3 * i + 2] = q.z; }
                if (tex != null) { tex[2 * i] = data.UV[i].x; tex[2 * i + 1] = 1f - data.UV[i].y; }
            }
            int meshIndex = w.AddMesh("REF " + part);
            var shared = r.sharedMaterials;
            int added = 0;
            for (int s = 0; s < data.Sub.Length; s++)
            {
                var tris = data.Sub[s];
                if (tris == null || tris.Length < 3) continue;
                var idx = new int[tris.Length - tris.Length % 3];
                for (int k = 0; k + 2 < tris.Length; k += 3)
                {
                    // Unity to glTF reverses the winding.
                    idx[k] = tris[k];
                    idx[k + 1] = tris[k + 2];
                    idx[k + 2] = tris[k + 1];
                }
                var mat = shared != null && s < shared.Length ? shared[s] : null;
                w.AddPrimitive(meshIndex, pos, nor, tex, idx, RefMaterial(w, mat, mats));
                added++;
            }
            if (added == 0) continue;
            int parentNode = t.Pointer != root.Pointer && nodeOf.TryGetValue(t.Pointer, out int an) ? an : -1;
            int node = w.AddNode("REF " + part, parentNode);
            w.SetMesh(node, meshIndex);
        }
        w.SaveGltf(path);
    }

    private static int RefMaterial(GltfWriter w, Material mat, Dictionary<IntPtr, int> cache)
    {
        if (!Util.Alive(mat)) return -1;
        if (cache.TryGetValue(mat.Pointer, out int i)) return i;
        Texture tex = null;
        try
        {
            foreach (var prop in new[] { "_BaseColorMap", "_MainTex", "_BaseMap", "_UnlitColorMap" })
                if (mat.HasProperty(prop) && mat.GetTexture(prop) is { } t && Util.Alive(t)) { tex = t; break; }
        }
        catch { }
        string uri = tex is not null ? TextureFile(tex) : null;
        int ti = uri != null ? w.AddTextureUri(uri) : -1;
        i = w.AddMaterial(mat.name ?? "material", new[] { 1f, 1f, 1f, 1f }, ti, 0f, 0.6f);
        cache[mat.Pointer] = i;
        return i;
    }

    /// <summary>The texture as a PNG in Reference\Textures (at most 1024 pixels), written once per export.</summary>
    private static string TextureFile(Texture tex)
    {
        if (TexFiles.TryGetValue(tex.Pointer, out var known)) return known;
        string uri = null;
        try
        {
            string baseName = Util.SafeFileName(string.IsNullOrEmpty(tex.name) ? "texture" : tex.name);
            string file = baseName + ".png";
            for (int k = 2; !TexNames.Add(file); k++) file = $"{baseName}~{k}.png";
            int w = Math.Max(1, tex.width), h = Math.Max(1, tex.height);
            float scale = Math.Min(1f, 1024f / Math.Max(w, h));
            int w2 = Math.Max(1, (int)(w * scale)), h2 = Math.Max(1, (int)(h * scale));
            var rt = RenderTexture.GetTemporary(w2, h2, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
            var prev = RenderTexture.active;
            Texture2D read = null;
            try
            {
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                read = new Texture2D(w2, h2, TextureFormat.RGBA32, false, false);
                read.ReadPixels(new Rect(0, 0, w2, h2), 0, 0, false);
                read.Apply(false, false);
            }
            finally
            {
                RenderTexture.active = prev;
                RenderTexture.ReleaseTemporary(rt);
            }
            var png = ImageConversion.EncodeToPNG(read);
            UnityEngine.Object.Destroy(read);
            var bytes = new byte[png.Length];
            for (int i = 0; i < bytes.Length; i++) bytes[i] = png[i];
            File.WriteAllBytes(Path.Combine(TexDir, file), bytes);
            uri = "Textures/" + Uri.EscapeDataString(file);
        }
        catch (Exception e) { Util.Warn("texture-export", e); }
        TexFiles[tex.Pointer] = uri;
        return uri;
    }

    private const string Readme =
        "Model Replacer - reference models\r\n" +
        "=================================\r\n" +
        "\r\n" +
        "Each .gltf here is one item of the game (see _list.txt). Import it into\r\n" +
        "Blender with File > Import > glTF 2.0. It contains:\r\n" +
        "\r\n" +
        "- REF <part>   the game's own model, to model around. Ignored when your\r\n" +
        "               model is loaded, so you can leave it in.\r\n" +
        "- <part>       an empty for every part of the item, named and placed as\r\n" +
        "               in the game. Parent a piece of your model to one of these\r\n" +
        "               (Slide, Bolt, Mag, ...) and it moves with that part when\r\n" +
        "               the game animates it. Don't move or rename these empties.\r\n" +
        "- #MUZZLE ...  marker empties at the points the game uses: #MUZZLE (where\r\n" +
        "               bullets and the flash come out), #AIM (where the eye goes\r\n" +
        "               when aiming), #RIGHT_HAND / #LEFT_HAND (the grips),\r\n" +
        "               #MAGAZINE, #SIGHT_MOUNT, #LASER_MOUNT. Ignored on loading.\r\n" +
        "\r\n" +
        "The origin of the file is the item's origin, and the scale is metres:\r\n" +
        "model your gun where the REF model is and it lines up in the game.\r\n" +
        "\r\n" +
        "Export with File > Export > glTF 2.0 (.glb), default settings (+Y Up on).\r\n" +
        "Save it as BepInEx\\plugins\\ModelReplacer\\Models\\<name>\\model.glb, where\r\n" +
        "<name> is the file name here without .gltf. While the game runs, every\r\n" +
        "new export shows up in the game within a second.\r\n";
}
