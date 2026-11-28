using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ModelReplacer.Gltf;
using UnityEngine;

namespace ModelReplacer;

/// <summary>How a model is placed on its item: as modelled (None), or fitted by the mod (see Fitter).</summary>
internal enum FitMode { None, Auto, Reversed }

/// <summary>A model folder's settings.txt (all optional).</summary>
internal sealed class ModelSettings
{
    public readonly List<string> Targets = new();               // which items it replaces (default: the folder name)
    public Vector3 Offset = Vector3.zero;                       // metres, in the item's own axes (x right, y up, z forward)
    public Vector3 Rotation = Vector3.zero;                     // degrees
    public Vector3 Scale = Vector3.one;
    public readonly HashSet<string> Keep = new(StringComparer.OrdinalIgnoreCase); // original parts left visible
    public float Emission = 1f;                                 // glow strength multiplier
    public FitMode Fit = FitMode.None;                          // fit the model onto the item by itself
    public bool HideMagazine;                                   // don't draw the magazine while it's in this gun

    public static ModelSettings Read(string folder, string folderName)
    {
        var s = new ModelSettings();
        string path = Path.Combine(folder, "settings.txt");
        if (File.Exists(path))
        {
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = raw;
                int hash = line.IndexOf('#');
                if (hash >= 0) line = line.Substring(0, hash);
                int eq = line.IndexOf('=');
                if (eq < 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();
                try
                {
                    switch (key)
                    {
                        case "replace":
                            s.Targets.AddRange(List(val));
                            break;
                        case "offset": s.Offset = Vec(val, 0f); break;
                        case "rotation": s.Rotation = Vec(val, 0f); break;
                        case "scale": s.Scale = Vec(val, 1f); break;
                        case "keep": foreach (var k in List(val)) s.Keep.Add(k); break;
                        case "emission": s.Emission = Num(val); break;
                        case "magazine":
                            s.HideMagazine = val.Trim().ToLowerInvariant() is "hide" or "hidden" or "no" or "off" or "none";
                            break;
                        case "fit":
                            s.Fit = val.Trim().ToLowerInvariant() switch
                            {
                                "auto" or "yes" or "on" => FitMode.Auto,
                                "reversed" or "auto reversed" or "reverse" => FitMode.Reversed,
                                _ => FitMode.None
                            };
                            break;
                        default: Plugin.L.LogWarning($"{folderName}\\settings.txt: unknown setting '{key}'"); break;
                    }
                }
                catch { Plugin.L.LogWarning($"{folderName}\\settings.txt: couldn't read '{raw.Trim()}'"); }
            }
        }
        if (s.Targets.Count == 0) s.Targets.Add(folderName);
        return s;
    }

    private static IEnumerable<string> List(string v) =>
        v.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0);

    private static float Num(string v) => float.Parse(v.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static Vector3 Vec(string v, float fill)
    {
        var parts = v.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1) { float f = Num(parts[0]); return new Vector3(f, f, f); }
        var r = new Vector3(fill, fill, fill);
        for (int i = 0; i < Math.Min(3, parts.Length); i++) r[i] = Num(parts[i]);
        return r;
    }
}

/// <summary>One folder in Models: its model file, settings, the loaded glTF and what's been built from it.</summary>
internal sealed class ModelEntry
{
    public string Folder, Name, File;
    public ModelSettings Settings;
    public long Stamp, Seen;
    public float SeenAt;
    public bool Loaded;
    public GltfScene Scene;
    public readonly Dictionary<string, BuiltModel> Built = new(StringComparer.OrdinalIgnoreCase); // per item (prefab) name

    public GltfScene GetScene()
    {
        if (Loaded) return Scene;
        Loaded = true;
        try
        {
            var t0 = DateTime.UtcNow;
            Scene = File.EndsWith(".obj", StringComparison.OrdinalIgnoreCase) ? ObjReader.Load(File) : GltfReader.Load(File);
            int tris = Scene.Meshes.Sum(m => m.Primitives.Sum(p => p.Indices.Length / 3));
            Plugin.L.LogInfo($"Model '{Name}': {Path.GetFileName(File)} read, {Scene.Nodes.Count} node(s), {Scene.Meshes.Count} mesh(es), {tris} triangles, {Scene.Materials.Count} material(s), {Scene.Images.Count} image(s) ({(DateTime.UtcNow - t0).TotalMilliseconds:0} ms).");
            foreach (var w in Scene.Warnings) Plugin.L.LogWarning($"Model '{Name}': {w}");
        }
        catch (Exception e)
        {
            Scene = null;
            Plugin.L.LogError($"Model '{Name}': {Path.GetFileName(File)} couldn't be read: {e.Message}");
        }
        return Scene;
    }
}

/// <summary>
/// The Models folder: one sub-folder per replaced item, named after it (the item's prefab name, as in the Reference
/// export, or its in-game name), holding a .glb or .gltf model and optionally a settings.txt. Watches the folders for
/// changes so a model re-exported from Blender shows up in the game right away.
/// </summary>
internal static class Library
{
    public static string ModelsDir => Path.Combine(Plugin.Dir, "Models");

    private static readonly Dictionary<string, ModelEntry> ByFolder = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, ModelEntry> ByTarget = new(StringComparer.OrdinalIgnoreCase);
    private static float _nextPoll, _nextScan;

    public static int Count => ByFolder.Count;
    public static IEnumerable<ModelEntry> Entries => ByFolder.Values;

    public static string Norm(string s) => (s ?? "").Trim().ToLowerInvariant();

    public static ModelEntry Find(string prefabName, string itemName)
    {
        if (ByTarget.TryGetValue(Norm(prefabName), out var e)) return e;
        if (!string.IsNullOrWhiteSpace(itemName) && ByTarget.TryGetValue(Norm(itemName), out e)) return e;
        return null;
    }

    private static string ModelFile(string dir)
    {
        foreach (var n in new[] { "model.glb", "model.gltf", "model.obj" })
        {
            string p = Path.Combine(dir, n);
            if (System.IO.File.Exists(p)) return p;
        }
        var files = Directory.GetFiles(dir, "*.glb").Concat(Directory.GetFiles(dir, "*.gltf")).Concat(Directory.GetFiles(dir, "*.obj"))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        return files.Count > 0 ? files[0] : null;
    }

    private static long StampOf(string dir)
    {
        long stamp = 0;
        int count = 0;
        try
        {
            foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                stamp = Math.Max(stamp, System.IO.File.GetLastWriteTimeUtc(f).Ticks);
                count++;
            }
        }
        catch { }
        return stamp ^ ((long)count << 56);
    }

    /// <summary>Finds new model folders and drops removed ones.</summary>
    public static void Scan()
    {
        if (!Directory.Exists(ModelsDir)) return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool changed = false;
        foreach (var dir in Directory.GetDirectories(ModelsDir))
        {
            string file;
            try { file = ModelFile(dir); }
            catch { continue; }
            if (file == null) continue;
            seen.Add(dir);
            if (ByFolder.ContainsKey(dir)) continue;
            string name = Path.GetFileName(dir);
            var e = new ModelEntry { Folder = dir, Name = name, File = file, Settings = ModelSettings.Read(dir, name), Stamp = StampOf(dir) };
            e.Seen = e.Stamp;
            ByFolder[dir] = e;
            changed = true;
            Plugin.L.LogInfo($"Model '{name}' found ({Path.GetFileName(file)}), replaces: {string.Join(", ", e.Settings.Targets)}.");
        }
        foreach (var dir in ByFolder.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            Plugin.L.LogInfo($"Model '{ByFolder[dir].Name}' removed (items already in the level keep it until they're spawned again).");
            ByFolder.Remove(dir);
            changed = true;
        }
        if (changed) RebuildTargets();
    }

    private static void RebuildTargets()
    {
        ByTarget.Clear();
        foreach (var e in ByFolder.Values.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            foreach (var t in e.Settings.Targets)
            {
                if (ByTarget.TryGetValue(Norm(t), out var other) && other != e)
                    Plugin.L.LogWarning($"Models '{other.Name}' and '{e.Name}' both replace '{t}': '{other.Name}' is used.");
                else ByTarget[Norm(t)] = e;
            }
    }

    /// <summary>Every frame: watches the model folders (when [Modding] AutoReload is on).</summary>
    public static void Tick()
    {
        float now = Time.unscaledTime;
        if (!Plugin.AutoReload.Value) return;
        if (now >= _nextScan)
        {
            _nextScan = now + 3f;
            Scan();
        }
        if (now < _nextPoll) return;
        _nextPoll = now + 0.5f;
        foreach (var e in ByFolder.Values.ToList())
        {
            long s = StampOf(e.Folder);
            if (s == e.Stamp) continue;
            if (s != e.Seen) { e.Seen = s; e.SeenAt = now; continue; } // still being written: wait until it settles
            if (now - e.SeenAt < 0.75f) continue;
            Reload(e, s);
        }
    }

    private static void Reload(ModelEntry e, long stamp)
    {
        e.Stamp = stamp;
        string file = ModelFile(e.Folder);
        if (file == null) return;
        e.File = file;
        e.Settings = ModelSettings.Read(e.Folder, e.Name);
        RebuildTargets();
        var old = e.Scene;
        e.Loaded = false;
        if (e.GetScene() == null)
        {
            // A broken file (or one Blender is still writing): what's in the game stays as it is.
            e.Scene = old;
            e.Loaded = old != null;
            return;
        }
        Plugin.L.LogInfo($"Model '{e.Name}' changed on disk: updating it.");
        Replacer.ModelChanged(e);
    }
}
