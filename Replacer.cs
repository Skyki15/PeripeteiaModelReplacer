using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace ModelReplacer;

/// <summary>An item in the game showing a replacement model.</summary>
internal sealed class Instance
{
    public ItemInfo Item;
    public ModelEntry Entry;
    public BuiltModel Model;
    public Transform Holder;
    public readonly List<Renderer> Renderers = new();
    public readonly List<GameObject> Objects = new();
    public readonly List<(MeshFilter mf, Mesh mesh)> Emptied = new();
    public readonly List<SkinnedMeshRenderer> Hidden = new();
    public readonly List<Renderer> HiddenMags = new(); // renderers of magazines in this gun (settings.txt "magazine = hide")
    public readonly List<Renderer> HiddenCopyMags = new(); // the same in the gun's inventory and preview copies
}

/// <summary>
/// Puts the replacement models on items as they start (ItemInfo.onStart prefix), before the game gathers the item's
/// renderers: so the game makes the first-person, thermal-camo and see-through versions of the new materials, the
/// first-person shadow copies, the inventory copy and the icon from the new model by itself, as it does for its own.
///
/// The new meshes go on a "ModelReplacer" object under the item (the model's root, moved by settings.txt's offset)
/// and on "MR_&lt;part&gt;" objects under the item's parts that model parts follow. The item's own meshes are swapped
/// for an empty mesh (so the shadow copies the game makes from them are empty too); skinned ones are switched off.
/// Laser beams, reticles and sight points are left alone, and so are parts listed in settings.txt's "keep".
/// </summary>
internal static class Replacer
{
    public const string HolderName = "ModelReplacer";
    public const string PartPrefix = "MR_";

    private static readonly Dictionary<IntPtr, Instance> Live = new();
    private static readonly Dictionary<string, int> Reported = new(StringComparer.OrdinalIgnoreCase);
    private static Mesh _empty;
    private static float _nextPrune;

    private static Mesh Empty
    {
        get
        {
            if (!Util.Alive(_empty)) _empty = new Mesh { name = "MR empty", hideFlags = HideFlags.HideAndDontSave };
            return _empty;
        }
    }

    /// <summary>An item's prefab name from its object's name ("AK74(Clone)", "Makarov (3)" -> "AK74", "Makarov").</summary>
    public static string PrefabName(string goName)
    {
        string s = goName ?? "";
        while (s.EndsWith("(Clone)", StringComparison.Ordinal)) s = s.Substring(0, s.Length - 7).TrimEnd();
        s = Regex.Replace(s, @"\s*\(\d+\)$", "");
        return s.Trim();
    }

    /// <summary>
    /// The item's parts (every object under it, depth first), each with a unique name: its own, or "name~2", "name~3"
    /// for later ones with the same name. Attached items (magazines, sights) and the mod's own objects aren't parts.
    /// The reference export names its empties the same way.
    /// </summary>
    public static List<(string name, Transform t)> Parts(Transform root)
    {
        var list = new List<(string, Transform)>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        void Walk(Transform t, int depth)
        {
            if (depth > 64) return;
            int n = t.childCount;
            for (int i = 0; i < n; i++)
            {
                var c = t.GetChild(i);
                if (!Util.Alive(c)) continue;
                string name = c.name;
                if (name == HolderName || name.StartsWith(PartPrefix, StringComparison.Ordinal) || name == "ShadowCopy") continue;
                if (c.GetComponent<ItemInfo>() is { } ii && Util.Alive(ii)) continue;
                int k = counts.TryGetValue(name, out int x) ? x + 1 : 1;
                counts[name] = k;
                list.Add((k == 1 ? name : $"{name}~{k}", c));
                Walk(c, depth + 1);
            }
        }
        Walk(root, 0);
        return list;
    }

    private static bool InOtherItem(Transform t, Transform root)
    {
        for (var p = t; p is not null && Util.Alive(p) && p.Pointer != root.Pointer; p = p.parent)
            if (p.GetComponent<ItemInfo>() is { } ii && Util.Alive(ii)) return true;
        return false;
    }

    private static bool Functional(string name) =>
        name == "ShadowCopy" || name.IndexOf("Reticle", StringComparison.OrdinalIgnoreCase) >= 0
        || name.IndexOf("SightPoint", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Laser", StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// What "fit = auto" fits a model onto: the corners of the item's own meshes' boxes and its Muzzle and Back
    /// points, in the item's space as glTF sees it (X mirrored). Taken before the item's meshes are hidden.
    /// </summary>
    private static Gltf.Fitter.Target FitTargetOf(Transform root, List<(string name, Transform t)> parts)
    {
        var t = new Gltf.Fitter.Target();
        double[] G(Vector3 v) => new double[] { -v.x, v.y, v.z };
        try
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                if (!Util.Alive(r) || Functional(r.transform.name) || InOtherItem(r.transform, root)) continue;
                Mesh mesh = null;
                if (r.TryCast<MeshRenderer>() is not null) { var mf = r.GetComponent<MeshFilter>(); if (Util.Alive(mf)) mesh = mf.sharedMesh; }
                else if (r.TryCast<SkinnedMeshRenderer>() is { } smr) mesh = smr.sharedMesh;
                if (!Util.Alive(mesh) || mesh.Pointer == Empty.Pointer) continue;
                var b = mesh.bounds;
                for (int i = 0; i < 8; i++)
                {
                    var c = b.center + Vector3.Scale(b.extents, new Vector3((i & 1) == 0 ? -1 : 1, (i & 2) == 0 ? -1 : 1, (i & 4) == 0 ? -1 : 1));
                    t.Points.Add(G(root.InverseTransformPoint(r.transform.TransformPoint(c))));
                }
            }
            var muzzle = Util.FindDeep(root, "Muzzle");
            var back = Util.FindDeep(root, "Back");
            if (muzzle is not null && back is not null)
            {
                t.Muzzle = G(root.InverseTransformPoint(muzzle.position));
                t.Back = G(root.InverseTransformPoint(back.position));
            }
            // The part the right hand holds (the game puts the hand on GrabPoint): reload animations move it, and a
            // fitted model follows it so it stays in the hand.
            var grip = Util.FindDeep(root, "GrabPoint");
            var body = grip?.parent;
            if (body is not null && Util.Alive(body) && body.Pointer != root.Pointer)
                foreach (var (name, pt) in parts)
                    if (pt.Pointer == body.Pointer)
                    {
                        var m = (root.worldToLocalMatrix * body.localToWorldMatrix).inverse; // item space -> body space
                        // To glTF's axes (X mirrored on both sides), column-major.
                        var g = new double[16];
                        for (int c = 0; c < 4; c++)
                            for (int r = 0; r < 4; r++)
                                g[c * 4 + r] = m[r, c] * (r == 0 ? -1 : 1) * (c == 0 ? -1 : 1);
                        t.Body = name;
                        t.BodyFromItem = g;
                        break;
                    }
        }
        catch (Exception e) { Util.Warn("fit-target", e); }
        return t;
    }

    private static Material TemplateOf(Transform root)
    {
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!Util.Alive(r) || InOtherItem(r.transform, root)) continue;
            if (r.TryCast<MeshRenderer>() is null && r.TryCast<SkinnedMeshRenderer>() is null) continue;
            var m = r.sharedMaterial;
            if (Util.Alive(m)) return m;
        }
        return null;
    }

    // ------------------------------------------------------------------ items starting

    public static void BeforeStart(ItemInfo item)
    {
        if (!Plugin.Enabled.Value || !Util.Alive(item)) return;
        var root = item.transform;
        var existing = root.Find(HolderName);
        if (existing is not null && Util.Alive(existing)) return; // a copy of an item that already shows its model
        string key = PrefabName(item.gameObject.name);
        var entry = Library.Find(key, item.ItemName);
        if (entry == null || entry.GetScene() == null) return;

        var parts = Parts(root);
        if (!entry.Built.TryGetValue(key, out var built) || built == null)
        {
            var anchors = new HashSet<string>(parts.Select(p => p.name), StringComparer.Ordinal);
            built = Builder.Build(entry, key, anchors, TemplateOf(root), null, FitTargetOf(root, parts));
            if (built == null) return;
            entry.Built[key] = built;
        }
        var inst = new Instance { Item = item, Entry = entry, Model = built };
        Attach(inst, parts);
        Live[item.Pointer] = inst;
    }

    private static void Attach(Instance inst, List<(string name, Transform t)> parts)
    {
        var item = inst.Item;
        var root = item.transform;
        var byName = new Dictionary<string, Transform>(StringComparer.Ordinal);
        foreach (var (n, t) in parts) byName[n] = t;

        var holder = new GameObject(HolderName) { layer = item.gameObject.layer };
        holder.transform.SetParent(root, false);
        Place(holder.transform, inst.Entry.Settings);
        inst.Holder = holder.transform;
        inst.Objects.Add(holder);

        int missing = 0;
        foreach (var g in inst.Model.Groups)
        {
            GameObject go;
            if (g.Anchor == null) go = holder;
            else if (byName.TryGetValue(g.Anchor, out var part))
            {
                go = new GameObject(PartPrefix + Util.GameSafe(g.Anchor)) { layer = part.gameObject.layer };
                go.transform.SetParent(part, false);
                inst.Objects.Add(go);
            }
            else
            {
                // This item has no part of that name (another item variant sharing the model): keep it with the model.
                go = new GameObject(PartPrefix + Util.GameSafe(g.Anchor)) { layer = holder.layer };
                go.transform.SetParent(holder.transform, false);
                inst.Objects.Add(go);
                missing++;
            }
            go.AddComponent<MeshFilter>().sharedMesh = g.Mesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.sharedMaterials = inst.Model.Materials;
            inst.Renderers.Add(mr);
        }
        HideOriginals(inst, parts);

        string key = inst.Model.Key;
        int seen = Reported.TryGetValue(key, out int s) ? s : 0;
        Reported[key] = seen + 1;
        if (seen == 0)
            Plugin.L.LogInfo($"'{key}' shows model '{inst.Entry.Name}': {inst.Renderers.Count} renderer(s), {inst.Emptied.Count + inst.Hidden.Count} original part(s) hidden"
                             + (missing > 0 ? $", {missing} part group(s) follow the item because it has no part of that name" : "") + ".");
    }

    private static void Place(Transform holder, ModelSettings s)
    {
        holder.localPosition = s.Offset;
        holder.localRotation = Quaternion.Euler(s.Rotation);
        holder.localScale = s.Scale;
    }

    private static void HideOriginals(Instance inst, List<(string name, Transform t)> parts)
    {
        var root = inst.Item.transform;
        var nameOf = new Dictionary<IntPtr, string>();
        foreach (var (n, t) in parts) nameOf[t.Pointer] = n;
        var keep = inst.Entry.Settings.Keep;
        foreach (var r in root.GetComponentsInChildren<Renderer>(true))
        {
            if (!Util.Alive(r)) continue;
            var t = r.transform;
            if (Util.IsUnder(t, inst.Holder) || t.name.StartsWith(PartPrefix, StringComparison.Ordinal)) continue;
            if (Functional(t.name) || InOtherItem(t, root)) continue;
            string part = nameOf.TryGetValue(t.Pointer, out var pn) ? pn : t.name;
            if (keep.Contains(part) || keep.Contains(t.name)) continue;
            if (r.TryCast<MeshRenderer>() is not null)
            {
                var mf = r.GetComponent<MeshFilter>();
                if (!Util.Alive(mf)) continue;
                var mesh = mf.sharedMesh;
                if (!Util.Alive(mesh) || mesh.Pointer == Empty.Pointer) continue;
                inst.Emptied.Add((mf, mesh));
                mf.sharedMesh = Empty;
            }
            else if (r.TryCast<SkinnedMeshRenderer>() is { } smr && !smr.forceRenderingOff)
            {
                smr.forceRenderingOff = true;
                inst.Hidden.Add(smr);
            }
        }
    }

    private static void RestoreOriginals(Instance inst)
    {
        foreach (var (mf, mesh) in inst.Emptied)
            if (Util.Alive(mf) && Util.Alive(mesh)) mf.sharedMesh = mesh;
        foreach (var smr in inst.Hidden)
            if (Util.Alive(smr)) smr.forceRenderingOff = false;
        inst.Emptied.Clear();
        inst.Hidden.Clear();
    }

    /// <summary>After the item's start (postfix): what the game made of the new renderers ([Modding] LogDetails).</summary>
    public static void AfterStart(ItemInfo item)
    {
        if (!Plugin.LogDetails.Value || !Util.Alive(item) || !Live.TryGetValue(item.Pointer, out var inst)) return;
        string key = inst.Model.Key;
        if (Reported.TryGetValue(key, out int n) && n > 1) return;
        try
        {
            var ours = new HashSet<IntPtr>(inst.Renderers.Where(Util.Alive).Select(r => r.Pointer));
            int Count(Il2CppSystem.Collections.Generic.List<ItemInfo.rendererMaterials> list, out string shader)
            {
                shader = "-";
                if (list is null) return -1;
                int c = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var rm = list[i];
                    if (rm is null || !Util.Alive(rm.assignedRenderer) || !ours.Contains(rm.assignedRenderer.Pointer)) continue;
                    c++;
                    var mats = rm.materials;
                    if (shader == "-" && mats is not null && mats.Length > 0 && Util.Alive(mats[0])) shader = $"{mats[0].name} [{mats[0].shader?.name}]";
                }
                return c;
            }
            int o = Count(item.originalMaterials, out var oShader);
            int h = Count(item.inHandMaterials, out var hShader);
            int shadows = 0;
            foreach (var go in inst.Objects)
                if (Util.Alive(go))
                    for (int i = 0; i < go.transform.childCount; i++)
                        if (go.transform.GetChild(i).name == "ShadowCopy") shadows++;
            Plugin.L.LogInfo($"'{key}' after start: in the game's world materials {o}/{inst.Renderers.Count} ({oShader}), first-person {h} ({hShader}), shadow copies {shadows}, fpsSwitchable {item.fpsSwitchable}, layer {inst.Holder.gameObject.layer}.");
        }
        catch (Exception e) { Util.Warn("details", e); }
    }

    // ------------------------------------------------------------------ live updates

    /// <summary>
    /// Magazines are items of their own that the game puts in the gun (and takes out to reload), with their own
    /// model where the original gun's magazine sits. A downloaded model usually has its magazine built in and its
    /// grip elsewhere, so the game's magazine would show next to it: with "magazine = hide" it isn't drawn while it's
    /// in the gun, and is drawn again as soon as it leaves (dropped, in the inventory, in the other hand).
    /// </summary>
    private static void Magazines(Instance inst)
    {
        var root = Util.Alive(inst.Item) ? inst.Item.transform : null;
        bool hide = root is not null && Plugin.Enabled.Value && inst.Entry.Settings.HideMagazine;
        // Show again what left the gun (or everything, when the setting is off).
        for (int i = inst.HiddenMags.Count - 1; i >= 0; i--)
        {
            var r = inst.HiddenMags[i];
            if (!Util.Alive(r)) { inst.HiddenMags.RemoveAt(i); continue; }
            if (hide && Util.IsUnder(r.transform, root)) continue;
            r.forceRenderingOff = false;
            inst.HiddenMags.RemoveAt(i);
        }
        if (!hide)
        {
            foreach (var r in inst.HiddenCopyMags)
                if (Util.Alive(r)) r.forceRenderingOff = false;
            inst.HiddenCopyMags.Clear();
            return;
        }
        var copies = new List<Transform>();
        foreach (var c in new[] { inst.Item.InventoryCopy, inst.Item.previewCopy })
            if (c is not null && Util.Alive(c) && c.Pointer != root.Pointer) copies.Add(c);
        foreach (var box in root.GetComponentsInChildren<ammobox>(true))
        {
            if (!Util.Alive(box) || box.transform.Pointer == root.Pointer) continue;
            // The inventory and preview copies are instances of the whole gun, magazine included: the same object
            // there (same path under the gun, else the same name) is hidden too.
            if (copies.Count > 0)
            {
                string path = PathUnder(root, box.transform);
                foreach (var copy in copies)
                {
                    var twin = (path != null ? copy.Find(path) : null) ?? Util.FindDeep(copy, box.gameObject.name);
                    if (twin is null || !Util.Alive(twin)) continue;
                    foreach (var r in twin.GetComponentsInChildren<Renderer>(true))
                    {
                        if (!Util.Alive(r) || r.forceRenderingOff) continue;
                        r.forceRenderingOff = true;
                        inst.HiddenCopyMags.Add(r);
                    }
                }
            }
            int hidden = 0;
            foreach (var r in box.GetComponentsInChildren<Renderer>(true))
            {
                if (!Util.Alive(r) || r.forceRenderingOff) continue;
                r.forceRenderingOff = true;
                inst.HiddenMags.Add(r);
                hidden++;
            }
            if (hidden > 0 && Plugin.LogDetails.Value)
                Plugin.L.LogInfo($"'{inst.Model.Key}': hid magazine '{box.gameObject.name}' ({hidden} part(s), under '{box.transform.parent?.name}').");
        }
    }

    /// <summary>The path of <paramref name="t"/> under <paramref name="root"/> ("Receiver/MagPoint/Makarov Mag"), or null.</summary>
    private static string PathUnder(Transform root, Transform t)
    {
        var names = new List<string>();
        for (var p = t; p is not null && Util.Alive(p); p = p.parent)
        {
            if (p.Pointer == root.Pointer)
            {
                names.Reverse();
                return string.Join("/", names);
            }
            names.Add(p.name);
            if (names.Count > 64) break;
        }
        return null;
    }

    /// <summary>A model's files changed: rebuild it, in place where the items' renderers can stay as they are.</summary>
    public static void ModelChanged(ModelEntry entry)
    {
        foreach (var kv in entry.Built.ToList())
        {
            var old = kv.Value;
            BuiltModel nb;
            try { nb = Builder.Build(entry, kv.Key, old.AnchorSet, old.Template, old, old.FitTarget); }
            catch (Exception e) { Plugin.L.LogError($"Model '{entry.Name}' couldn't be rebuilt: {e.Message}"); continue; }
            if (nb == old)
            {
                int n = 0;
                foreach (var inst in Live.Values.ToList())
                {
                    if (inst.Model != old || !Util.Alive(inst.Item) || !Util.Alive(inst.Holder)) continue;
                    inst.Entry = entry;
                    try { Refresh(inst); n++; }
                    catch (Exception e) { Util.Warn("refresh", e); }
                }
                Plugin.L.LogInfo($"Model '{entry.Name}' updated on {n} item(s) in the level.");
            }
            else
            {
                entry.Built[kv.Key] = nb;
                Plugin.L.LogInfo($"Model '{entry.Name}': parts that follow the item's parts, or the number of materials, changed. Items already in the level keep the previous version; newly spawned ones (or a reloaded save) show the new one.");
            }
        }
    }

    private static void Refresh(Instance inst)
    {
        Place(inst.Holder, inst.Entry.Settings);
        RestoreOriginals(inst);
        HideOriginals(inst, Parts(inst.Item.transform));
        // The game's first-person, camo and see-through copies of the materials took the textures when they were made.
        var ours = new HashSet<IntPtr>(inst.Renderers.Where(Util.Alive).Select(r => r.Pointer));
        var world = inst.Model.Materials;
        void Update(Il2CppSystem.Collections.Generic.List<ItemInfo.rendererMaterials> list)
        {
            if (list is null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var rm = list[i];
                if (rm is null || !Util.Alive(rm.assignedRenderer) || !ours.Contains(rm.assignedRenderer.Pointer)) continue;
                foreach (var arr in new[] { rm.materials, rm.camoMaterials, rm.transparentMaterials })
                {
                    if (arr is null) continue;
                    for (int j = 0; j < arr.Length && j < world.Length; j++)
                    {
                        var d = arr[j];
                        if (!Util.Alive(d) || d.Pointer == world[j].Pointer) continue;
                        CopyInto(world[j], d);
                    }
                }
            }
        }
        Update(inst.Item.originalMaterials);
        Update(inst.Item.inHandMaterials);
    }

    /// <summary>The textures and values the game copies into its own versions of a material (MaterialController).</summary>
    private static void CopyInto(Material src, Material d)
    {
        void T(string from, string to)
        {
            if (src.HasProperty(from) && d.HasProperty(to)) d.SetTexture(to, src.GetTexture(from));
        }
        void F(string name)
        {
            if (src.HasProperty(name) && d.HasProperty(name)) d.SetFloat(name, src.GetFloat(name));
        }
        T("_BaseColorMap", "_BaseColorMap"); T("_BaseColorMap", "_MainTex"); T("_BaseColorMap", "_UnlitColorMap");
        T("_NormalMap", "_NormalMap"); T("_NormalMap", "_BumpMap");
        T("_MaskMap", "_MaskMap"); T("_MaskMap", "_SpecGlossMap");
        T("_EmissiveColorMap", "_EmissiveColorMap");
        foreach (var f in new[] { "_NormalScale", "_AlphaCutoffEnable", "_AlphaCutoff", "_MetallicRemapMin", "_MetallicRemapMax", "_SmoothnessRemapMin", "_SmoothnessRemapMax" }) F(f);
        if (src.HasProperty("_EmissiveColor") && d.HasProperty("_EmissiveColor")) d.SetColor("_EmissiveColor", src.GetColor("_EmissiveColor"));
    }

    /// <summary>Every frame, after the game's own updates (a magazine just put in never shows): magazine hiding.</summary>
    public static void LateTick()
    {
        foreach (var inst in Live.Values)
        {
            if (inst.HiddenMags.Count == 0 && !inst.Entry.Settings.HideMagazine) continue;
            try { Magazines(inst); }
            catch (Exception e) { Util.Warn("magazine", e); }
        }
    }

    /// <summary>Every frame: forgets items that are gone.</summary>
    public static void Tick()
    {
        float now = Time.unscaledTime;
        if (now < _nextPrune) return;
        _nextPrune = now + 5f;
        foreach (var k in Live.Where(kv => !Util.Alive(kv.Value.Item) || !Util.Alive(kv.Value.Holder)).Select(kv => kv.Key).ToList())
            Live.Remove(k);
    }
}
