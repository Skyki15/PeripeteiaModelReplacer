using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Il2CppInterop.Runtime;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using ModelReplacer.Gltf;
using UnityEngine;
using UnityEngine.Rendering;

namespace ModelReplacer;

/// <summary>One renderer's worth of a model: everything that moves with one of the item's parts (or with the item).</summary>
internal sealed class Group
{
    public string Anchor; // null: the item itself (the model's root); else the name of the item's part it follows
    public Mesh Mesh;
}

/// <summary>A model turned into Unity meshes, textures and materials for one item.</summary>
internal sealed class BuiltModel
{
    public string Key;                // the item (prefab) name it was built for
    public HashSet<string> AnchorSet; // that item's part names
    public Material Template;         // the item's own material: copied only if there's no HDRP/Lit shader at all
    public Fitter.Target FitTarget;   // the item's own size and muzzle, for settings.txt "fit"
    public string Signature;          // what can't change while items show the model: its groups and material count
    public readonly List<Group> Groups = new();
    public Material[] Materials;      // one per sub-mesh, the same order in every group
    public bool[] Fresh;              // per material: a new HDRP/Lit material (its features set by the mod), not a game copy
    public List<Texture2D> Textures = new();
    public int Version;
}

/// <summary>
/// Builds the Unity side of a model. Every mesh under the same item part ("anchor": an empty in the model named like
/// one of the item's own parts, as in the reference export) is merged into one mesh that follows that part, so
/// animated parts (slides, bolts, magazines) move as they do on the game's own model; everything else is merged into
/// one mesh that follows the item. Each glTF material becomes a sub-mesh. Coordinates go from glTF (right-handed,
/// +Y up) to Unity (left-handed) by mirroring X; texture V is flipped.
///
/// Materials are HDRP/Lit, copies of one of the game's own (see <see cref="NewMaterial"/>). The game puts a white
/// _BaseColor override on every item renderer (a property block) and builds its first-person materials from
/// _MainTex/_BaseColorMap, _NormalMap and _MaskMap only, so colour factors are baked into the textures and every
/// material always has a base colour map and a mask map (metallic, occlusion, smoothness).
/// </summary>
internal static class Builder
{
    private static Shader _lit;
    private static bool _litLooked, _warnedNoLit;

    private static Shader Lit
    {
        get
        {
            if (!_litLooked || (_lit is not null && !Util.Alive(_lit)))
            {
                _litLooked = true;
                try { _lit = Shader.Find("HDRP/Lit"); } catch { _lit = null; }
            }
            return _lit;
        }
    }

    // ------------------------------------------------------------------ the whole model

    public static BuiltModel Build(ModelEntry e, string key, HashSet<string> anchors, Material template, BuiltModel reuse, Fitter.Target target)
    {
        var s = e.Scene;
        if (s == null) return reuse;
        var t0 = DateTime.UtcNow;
        int matCount = s.Materials.Count;
        bool needDefault = matCount == 0 || s.Meshes.Any(m => m.Primitives.Any(p => p.Material < 0 || p.Material >= matCount));
        int subCount = matCount + (needDefault ? 1 : 0);

        var groups = Collect(s, anchors, subCount, matCount);
        target ??= reuse?.FitTarget;
        if (e.Settings.Fit != FitMode.None && groups.TryGetValue("", out var rootAcc))
        {
            var fit = Fitter.Compute(target, rootAcc.P, e.Settings.Fit == FitMode.Reversed, out string how);
            if (fit != null)
            {
                Apply(rootAcc, fit);
                string follows = "";
                if (target?.Body != null && target.BodyFromItem != null && !groups.ContainsKey(target.Body))
                {
                    // Into the space of the part the hand holds, so the model moves with it (reloads): the settings'
                    // offset, rotation and scale (normally on the model's holder) are applied here first.
                    var st = e.Settings;
                    var q = Quaternion.Euler(st.Rotation);
                    Apply(rootAcc, M.Trs(new[] { -st.Offset.x, st.Offset.y, st.Offset.z }, new[] { q.x, -q.y, -q.z, q.w }, new[] { st.Scale.x, st.Scale.y, st.Scale.z }));
                    Apply(rootAcc, target.BodyFromItem);
                    groups.Remove("");
                    groups[target.Body] = rootAcc;
                    follows = $"; it follows '{target.Body}', the part the hand holds";
                }
                Plugin.L.LogInfo($"Model '{e.Name}' fitted onto '{key}': {how}{follows}.");
            }
            else Plugin.L.LogWarning($"Model '{e.Name}': fit is on, but '{key}' gives nothing to fit it to; it's placed as modelled.");
        }
        string signature = string.Join("|", groups.Keys.OrderBy(k => k, StringComparer.Ordinal)) + "#" + subCount;

        var textures = new List<Texture2D>();
        var cache = new Dictionary<string, Texture2D>();
        BuiltModel b;
        if (reuse != null && reuse.Signature == signature)
        {
            // Same parts, same materials: update the meshes and materials the items already use, in place.
            b = reuse;
            foreach (var g in b.Groups)
                if (groups.TryGetValue(g.Anchor ?? "", out var acc)) Fill(g.Mesh, acc, subCount);
            for (int i = 0; i < subCount; i++)
                Setup(b.Materials[i], i < matCount ? s.Materials[i] : Default, s, e, cache, textures, b.Fresh[i]);
            foreach (var old in b.Textures)
                if (Util.Alive(old))
                {
                    MaskMeans.Remove(old.Pointer);
                    UnityEngine.Object.Destroy(old);
                }
            b.Textures = textures;
            b.Version++;
        }
        else
        {
            b = new BuiltModel { Key = key, AnchorSet = anchors, Template = template, FitTarget = target, Signature = signature, Version = (reuse?.Version ?? 0) + 1 };
            foreach (var kv in groups.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                var mesh = new Mesh { name = Util.GameSafe($"MR {e.Name} {(kv.Key.Length == 0 ? "body" : kv.Key)}"), hideFlags = HideFlags.HideAndDontSave };
                Fill(mesh, kv.Value, subCount);
                b.Groups.Add(new Group { Anchor = kv.Key.Length == 0 ? null : kv.Key, Mesh = mesh });
            }
            b.Materials = new Material[subCount];
            b.Fresh = new bool[subCount];
            for (int i = 0; i < subCount; i++)
            {
                var g = i < matCount ? s.Materials[i] : Default;
                var m = NewMaterial(template, g, s, e, out bool fresh);
                if (m is null) return reuse;
                m.name = Util.GameSafe($"MR {e.Name} {g.Name}");
                m.hideFlags = HideFlags.HideAndDontSave;
                Setup(m, g, s, e, cache, textures, fresh);
                b.Materials[i] = m;
                b.Fresh[i] = fresh;
            }
            b.Textures = textures;
        }
        int verts = groups.Values.Sum(a => a.Count);
        Plugin.L.LogInfo($"Model '{e.Name}' built for '{key}': {verts} vertices in {groups.Count} part(s) [{string.Join(", ", groups.Keys.Select(k => k.Length == 0 ? "(item)" : k))}], {subCount} material(s), {textures.Count} texture(s) ({(DateTime.UtcNow - t0).TotalMilliseconds:0} ms).");
        return b;
    }

    // Parts without a material: plain white, not metal (glTF's default is a rough metal, which shows dark without
    // reflections; Blender shows such parts as plain grey).
    private static readonly GMaterial Default = new() { Name = "default", Metallic = 0f, Roughness = 0.6f };

    // ------------------------------------------------------------------ geometry

    private sealed class Accum
    {
        public readonly List<float> P = new(), N = new(), T = new(), UV = new();
        public List<int>[] Sub;
        public bool MissingTangents;
        public int Count => P.Count / 3;
    }

    /// <summary>The anchor (item part) a model node stands for, or null. Blender's ".001" suffixes are forgiven.</summary>
    internal static string Anchor(string name, HashSet<string> anchors)
    {
        if (string.IsNullOrEmpty(name)) return null;
        if (anchors.Contains(name)) return name;
        var m = Regex.Match(name, @"^(.*)\.\d{3}$");
        return m.Success && anchors.Contains(m.Groups[1].Value) ? m.Groups[1].Value : null;
    }

    private static Dictionary<string, Accum> Collect(GltfScene s, HashSet<string> anchors, int subCount, int defaultSub)
    {
        var groups = new Dictionary<string, Accum>(StringComparer.Ordinal);
        Accum Get(string g)
        {
            if (!groups.TryGetValue(g, out var a))
            {
                a = new Accum { Sub = new List<int>[subCount] };
                for (int i = 0; i < subCount; i++) a.Sub[i] = new List<int>();
                groups[g] = a;
            }
            return a;
        }

        void Visit(int ni, string group, double[] parent, int depth)
        {
            if (depth > 256) return;
            var n = s.Nodes[ni];
            string name = n.Name ?? "";
            // The reference model's own meshes and marker points are there to model by, not to show.
            if (name.StartsWith("REF ", StringComparison.Ordinal) || name.StartsWith("#", StringComparison.Ordinal)) return;
            if (n.Mesh < 0 && Anchor(name, anchors) is { } anchor)
            {
                // An empty named like one of the item's parts: what's under it follows that part.
                foreach (int c in n.Children) Visit(c, anchor, M.Identity(), depth + 1);
                return;
            }
            var w = M.Mul(parent, M.Trs(n.T, n.R, n.S));
            if (n.Mesh >= 0) Append(Get(group), s.Meshes[n.Mesh], w, subCount, defaultSub);
            foreach (int c in n.Children) Visit(c, group, w, depth + 1);
        }

        foreach (int r in s.Roots) Visit(r, "", M.Identity(), 0);
        if (groups.Count == 0) Get("");
        return groups;
    }

    private static void Append(Accum a, GMesh mesh, double[] w, int subCount, int defaultSub)
    {
        double det = M.Det3(w);
        bool mirrored = det < 0;
        var cof = M.Cofactor3(w, det < 0 ? -1 : 1);
        foreach (var p in mesh.Primitives)
        {
            int n = p.VertexCount;
            if (n == 0 || p.Indices == null) continue;
            int start = a.Count;
            var normals = p.Normals ?? SmoothNormals(p);
            for (int i = 0; i < n; i++)
            {
                var (px, py, pz) = M.Point(w, p.Positions[3 * i], p.Positions[3 * i + 1], p.Positions[3 * i + 2]);
                a.P.Add((float)px); a.P.Add((float)py); a.P.Add((float)pz);
                var (nx, ny, nz) = M.Norm(M.Apply3(cof, normals[3 * i], normals[3 * i + 1], normals[3 * i + 2]));
                a.N.Add((float)nx); a.N.Add((float)ny); a.N.Add((float)nz);
                if (p.Tangents != null)
                {
                    var (tx, ty, tz) = M.Norm(M.Vector(w, p.Tangents[4 * i], p.Tangents[4 * i + 1], p.Tangents[4 * i + 2]));
                    float tw = p.Tangents[4 * i + 3] < 0 ? -1f : 1f;
                    a.T.Add((float)tx); a.T.Add((float)ty); a.T.Add((float)tz); a.T.Add(mirrored ? -tw : tw);
                }
                else
                {
                    a.T.Add(0f); a.T.Add(0f); a.T.Add(0f); a.T.Add(1f);
                    a.MissingTangents = true;
                }
                if (p.Uv0 != null) { a.UV.Add(p.Uv0[2 * i]); a.UV.Add(p.Uv0[2 * i + 1]); }
                else { a.UV.Add(0f); a.UV.Add(0f); }
            }
            int sub = p.Material >= 0 && p.Material < defaultSub ? p.Material : Math.Min(defaultSub, subCount - 1);
            var list = a.Sub[sub];
            for (int t = 0; t + 2 < p.Indices.Length; t += 3)
            {
                int i0 = start + p.Indices[t], i1 = start + p.Indices[t + 1], i2 = start + p.Indices[t + 2];
                list.Add(i0);
                if (mirrored) { list.Add(i2); list.Add(i1); }
                else { list.Add(i1); list.Add(i2); }
            }
        }
    }

    /// <summary>Moves the model's own part (glTF space) by a fitting transform: rotation, uniform scale, translation.</summary>
    private static void Apply(Accum a, double[] m)
    {
        for (int i = 0; i < a.Count; i++)
        {
            var (x, y, z) = M.Point(m, a.P[3 * i], a.P[3 * i + 1], a.P[3 * i + 2]);
            a.P[3 * i] = (float)x; a.P[3 * i + 1] = (float)y; a.P[3 * i + 2] = (float)z;
            var (nx, ny, nz) = M.Norm(M.Vector(m, a.N[3 * i], a.N[3 * i + 1], a.N[3 * i + 2]));
            a.N[3 * i] = (float)nx; a.N[3 * i + 1] = (float)ny; a.N[3 * i + 2] = (float)nz;
            var (tx, ty, tz) = M.Norm(M.Vector(m, a.T[4 * i], a.T[4 * i + 1], a.T[4 * i + 2]));
            if (!a.MissingTangents) { a.T[4 * i] = (float)tx; a.T[4 * i + 1] = (float)ty; a.T[4 * i + 2] = (float)tz; }
        }
    }

    /// <summary>Normals for a part exported without them: each vertex gets the average of its triangles' normals.</summary>
    private static float[] SmoothNormals(GPrimitive p)
    {
        int n = p.VertexCount;
        var r = new double[n * 3];
        var P = p.Positions;
        for (int t = 0; t + 2 < p.Indices.Length; t += 3)
        {
            int a = p.Indices[t], b = p.Indices[t + 1], c = p.Indices[t + 2];
            double ux = P[3 * b] - P[3 * a], uy = P[3 * b + 1] - P[3 * a + 1], uz = P[3 * b + 2] - P[3 * a + 2];
            double vx = P[3 * c] - P[3 * a], vy = P[3 * c + 1] - P[3 * a + 1], vz = P[3 * c + 2] - P[3 * a + 2];
            double fx = uy * vz - uz * vy, fy = uz * vx - ux * vz, fz = ux * vy - uy * vx;
            foreach (int v in new[] { a, b, c }) { r[3 * v] += fx; r[3 * v + 1] += fy; r[3 * v + 2] += fz; }
        }
        var f = new float[n * 3];
        for (int i = 0; i < n; i++)
        {
            var (x, y, z) = M.Norm((r[3 * i], r[3 * i + 1], r[3 * i + 2]));
            f[3 * i] = (float)x; f[3 * i + 1] = (float)y; f[3 * i + 2] = (float)z;
        }
        return f;
    }

    /// <summary>Puts a group's geometry into a Unity mesh (glTF to Unity: X mirrored, V flipped, triangles reversed).</summary>
    private static void Fill(Mesh mesh, Accum a, int subCount)
    {
        int n = a.Count;
        var verts = new Vector3[n];
        var normals = new Vector3[n];
        var uvs = new Vector2[n];
        var tangents = new Vector4[n];
        var min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
        var max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
        for (int i = 0; i < n; i++)
        {
            verts[i] = new Vector3(-a.P[3 * i], a.P[3 * i + 1], a.P[3 * i + 2]);
            normals[i] = new Vector3(-a.N[3 * i], a.N[3 * i + 1], a.N[3 * i + 2]);
            uvs[i] = new Vector2(a.UV[2 * i], 1f - a.UV[2 * i + 1]);
            tangents[i] = new Vector4(-a.T[4 * i], a.T[4 * i + 1], a.T[4 * i + 2], -a.T[4 * i + 3]);
            min = Vector3.Min(min, verts[i]);
            max = Vector3.Max(max, verts[i]);
        }
        var tris = new int[subCount][];
        for (int s = 0; s < subCount; s++)
        {
            var src = a.Sub[s];
            var t = new int[src.Count];
            for (int k = 0; k + 2 < src.Count; k += 3) { t[k] = src[k]; t[k + 1] = src[k + 2]; t[k + 2] = src[k + 1]; }
            tris[s] = t;
        }
        if (a.MissingTangents) Tangents(verts, normals, uvs, tris, tangents);

        mesh.Clear();
        mesh.indexFormat = n > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
        mesh.vertices = verts;
        mesh.normals = normals;
        mesh.tangents = tangents;
        mesh.uv = uvs;
        mesh.subMeshCount = subCount;
        for (int s = 0; s < subCount; s++) mesh.SetTriangles(tris[s], s, false, 0);
        mesh.bounds = n > 0 ? new Bounds((min + max) * 0.5f, max - min) : new Bounds(Vector3.zero, Vector3.zero);
    }

    /// <summary>Tangents from the UVs (per-triangle directions, averaged and made perpendicular to the normal).</summary>
    private static void Tangents(Vector3[] v, Vector3[] nrm, Vector2[] uv, int[][] tris, Vector4[] result)
    {
        int n = v.Length;
        var t1 = new Vector3[n];
        var t2 = new Vector3[n];
        foreach (var t in tris)
            for (int k = 0; k + 2 < t.Length; k += 3)
            {
                int a = t[k], b = t[k + 1], c = t[k + 2];
                Vector3 e1 = v[b] - v[a], e2 = v[c] - v[a];
                Vector2 d1 = uv[b] - uv[a], d2 = uv[c] - uv[a];
                float r = d1.x * d2.y - d2.x * d1.y;
                if (Math.Abs(r) < 1e-12f) continue;
                r = 1f / r;
                var sdir = (e1 * d2.y - e2 * d1.y) * r;
                var tdir = (e2 * d1.x - e1 * d2.x) * r;
                t1[a] += sdir; t1[b] += sdir; t1[c] += sdir;
                t2[a] += tdir; t2[b] += tdir; t2[c] += tdir;
            }
        for (int i = 0; i < n; i++)
        {
            var nn = nrm[i];
            var t = t1[i] - nn * Vector3.Dot(nn, t1[i]);
            if (t.sqrMagnitude < 1e-12f)
            {
                t = Vector3.Cross(nn, Math.Abs(nn.y) < 0.9f ? Vector3.up : Vector3.right);
                if (t.sqrMagnitude < 1e-12f) t = Vector3.right;
            }
            t.Normalize();
            float w = Vector3.Dot(Vector3.Cross(nn, t), t2[i]) < 0f ? -1f : 1f;
            result[i] = new Vector4(t.x, t.y, t.z, w);
        }
    }

    // ------------------------------------------------------------------ materials

    /// <summary>
    /// A material for a glTF material, set up by <see cref="Setup"/>. The game build only has the HDRP/Lit shader
    /// variants its own materials use (feature combinations nothing uses are stripped), so a new material asking for
    /// another combination gets a variant without some of its features: without the mask map it showed its plain
    /// metallic and smoothness, which were 1 - a black mirror where nothing is reflected, shiny metal elsewhere. So
    /// the material is a copy of the game's HDRP/Lit material with the closest features (<see cref="Closest"/>),
    /// features kept. Only if there's none it's a new HDRP/Lit material (<paramref name="fresh"/>: the features are
    /// set here), and without that shader a copy of the item's own material.
    /// </summary>
    private static Material NewMaterial(Material itemMaterial, GMaterial g, GltfScene s, ModelEntry e, out bool fresh)
    {
        fresh = false;
        try
        {
            Material game = null;
            try { game = Closest(Cutout(g), g.DoubleSided, Glows(Emission(g, e)) && Tex(s, g.EmissiveTex) != null); }
            catch (Exception ex) { Util.Warn("material-copy", ex); }
            if (game is not null) return new Material(game);
            fresh = true;
            var lit = Lit;
            if (lit is not null) return new Material(lit);
            if (!_warnedNoLit)
            {
                _warnedNoLit = true;
                Plugin.L.LogWarning("The HDRP/Lit shader wasn't found: models use a copy of the item's own material.");
            }
            if (Util.Alive(itemMaterial)) return new Material(itemMaterial);
        }
        catch (Exception ex) { Plugin.L.LogError($"Couldn't make a material: {ex.Message}"); }
        return null;
    }

    private static bool Cutout(GMaterial g) => g.AlphaMode is "MASK" or "BLEND";

    /// <summary>HDRP's emission is in physical units: glTF's 0..1 emissive colour is scaled up to show as a glow.</summary>
    private const float EmissionScale = 300f;

    /// <summary>The emissive colour in HDRP's units, settings.txt's "emission" included (black: no glow).</summary>
    private static Color Emission(GMaterial g, ModelEntry e)
    {
        float strength = Math.Max(0f, g.EmissiveStrength) * Math.Max(0f, e.Settings.Emission) * EmissionScale;
        return new Color(g.Emissive[0] * strength, g.Emissive[1] * strength, g.Emissive[2] * strength, 1f);
    }

    private static bool Glows(Color c) => c.r > 0f || c.g > 0f || c.b > 0f;

    private static readonly Dictionary<string, Material> ClosestFound = new();
    private static readonly Dictionary<string, string> ClosestLogged = new();

    // Features that change how a material looks or how it's mapped: a game material with any of them isn't copied.
    private static readonly string[] Unwanted =
    {
        "_SURFACE_TYPE_TRANSPARENT", "_DETAIL_MAP", "_HEIGHTMAP", "_PIXEL_DISPLACEMENT", "_VERTEX_DISPLACEMENT",
        "_TESSELLATION_DISPLACEMENT", "_DEPTHOFFSET_ON", "_MAPPING_PLANAR", "_MAPPING_TRIPLANAR",
        "_EMISSIVE_MAPPING_PLANAR", "_EMISSIVE_MAPPING_TRIPLANAR", "_MATERIAL_FEATURE_SUBSURFACE_SCATTERING",
        "_MATERIAL_FEATURE_TRANSMISSION", "_MATERIAL_FEATURE_ANISOTROPY", "_MATERIAL_FEATURE_IRIDESCENCE",
        "_MATERIAL_FEATURE_SPECULAR_COLOR", "_MATERIAL_FEATURE_CLEAR_COAT", "_BENTNORMALMAP", "_TANGENTMAP",
        "_ANISOTROPYMAP", "_SUBSURFACE_MASK_MAP", "_THICKNESSMAP", "_IRIDESCENCE_THICKNESSMAP", "_SPECULARCOLORMAP",
        "_TRANSMITTANCECOLORMAP", "_REQUIRE_UV2", "_REQUIRE_UV3", "_ADD_PRECOMPUTED_VELOCITY",
        "_NORMALMAP_TANGENT_SPACE1", "_LAYER_MASK_VERTEX_COLOR_MUL", "_LAYER_MASK_VERTEX_COLOR_ADD"
    };

    /// <summary>
    /// The loaded HDRP/Lit game material with the features closest to these (looked up once per combination): a mask
    /// map and a tangent space normal map above all, then alpha clip, two-sided and an emissive map as the model's
    /// material wants them. Not taken: the mods' own materials (DontSave), see-through ones, ones with features that
    /// change the look or the mapping, and ones of another kind than standard (_MaterialID 1).
    /// </summary>
    private static Material Closest(bool cut, bool twoSided, bool glowMap)
    {
        string key = (cut ? "alpha clip" : "opaque") + (twoSided ? ", two-sided" : "") + (glowMap ? ", glowing" : "");
        if (ClosestFound.TryGetValue(key, out var known) && Util.Alive(known)) return known;
        Material best = null;
        string bestName = null, bestFeatures = null;
        int bestScore = 0;
        var lit = Lit;
        foreach (var obj in Resources.FindObjectsOfTypeAll(Il2CppType.Of<Material>()))
        {
            try
            {
                var m = obj?.TryCast<Material>();
                if (!Util.Alive(m) || (m.hideFlags & HideFlags.DontSave) != 0) continue;
                var sh = m.shader;
                if (!Util.Alive(sh) || (lit is not null ? sh.Pointer != lit.Pointer : sh.name != "HDRP/Lit") || m.renderQueue >= 2500) continue;
                var kw = new HashSet<string>(StringComparer.Ordinal);
                var list = m.shaderKeywords;
                if (list is not null)
                    foreach (var k in list)
                        if (!string.IsNullOrEmpty(k)) kw.Add(k);
                if (Unwanted.Any(kw.Contains)) continue;
                bool normal = kw.Contains("_NORMALMAP"), tangent = kw.Contains("_NORMALMAP_TANGENT_SPACE");
                if (normal && !tangent) continue; // an object space normal map (it reads _NormalMapOS, not the model's)
                if (m.HasProperty("_MaterialID") && Math.Abs(m.GetFloat("_MaterialID") - 1f) > 0.01f) continue;
                int score = (kw.Contains("_MASKMAP") ? 20 : 0) + (normal ? 20 : 0) + (tangent ? 10 : 0)
                            + (kw.Contains("_ALPHATEST_ON") == cut ? 6 : -2)
                            + (kw.Contains("_DOUBLESIDED_ON") == twoSided ? 3 : -1)
                            + (kw.Contains("_EMISSIVE_COLOR_MAP") == glowMap ? 3 : -1);
                if (score <= 0 || score < bestScore) continue;
                string name = m.name ?? "";
                // Equal scores: the first name in order, so the same game material is taken every time.
                if (score == bestScore && best is not null && string.CompareOrdinal(name, bestName) >= 0) continue;
                best = m;
                bestScore = score;
                bestName = name;
                bestFeatures = string.Join(" ", kw.OrderBy(k => k, StringComparer.Ordinal));
            }
            catch { }
        }
        ClosestFound[key] = best;
        string chosen = best is not null ? bestName : "";
        if (!ClosestLogged.TryGetValue(key, out var logged) || logged != chosen)
        {
            ClosestLogged[key] = chosen;
            Plugin.L.LogInfo(best is not null
                ? $"Model materials ({key}) are copies of the game's material '{bestName}' (features: {bestFeatures})."
                : $"Model materials ({key}): no HDRP/Lit material of the game's to copy is loaded; a new one is made (it may look too shiny).");
        }
        return best;
    }

    /// <summary>
    /// Gives a material the model's textures and values. A copy of a game material (not <paramref name="fresh"/>)
    /// keeps its features: only alpha clip and the emissive map are switched on where the model needs them, and what
    /// it has but the model doesn't is made to do nothing (a cutoff of 0, no glow, a flat normal map).
    /// </summary>
    private static void Setup(Material m, GMaterial g, GltfScene s, ModelEntry e, Dictionary<string, Texture2D> cache, List<Texture2D> made, bool fresh)
    {
        var baseTex = BaseColor(g, s, e, cache, made);
        var mask = Mask(g, s, e, cache, made);
        var normal = Normal(g, s, e, cache, made);
        var emissive = g.EmissiveTex >= 0 ? Plain(g.EmissiveTex, false, "emissive", s, e, cache, made) : null;

        // Only slots the shader has, with no tiling or offset left over from the game material it's a copy of.
        void Map(string name, Texture t)
        {
            if (!m.HasProperty(name)) return;
            m.SetTexture(name, t);
            m.SetTextureScale(name, Vector2.one);
            m.SetTextureOffset(name, Vector2.zero);
        }
        void Num(string name, float v)
        {
            if (m.HasProperty(name)) m.SetFloat(name, v);
        }
        void Col(string name, Color c)
        {
            if (m.HasProperty(name)) m.SetColor(name, c);
        }
        void Vec(string name, Vector4 v)
        {
            if (m.HasProperty(name)) m.SetVector(name, v);
        }
        var uv0 = new Vector4(1f, 0f, 0f, 0f); // the model's UVs (a copied material may map another UV set)

        Map("_BaseColorMap", baseTex);
        Col("_BaseColor", Color.white);
        // HDRP/Lit's hidden legacy slots, which Unity's editor keeps equal to the base colour: the game's first-person
        // material takes its colour texture from _MainTex (MaterialController.copyMaterialProperies), so an empty one
        // made the gun white in first person.
        Map("_MainTex", baseTex);
        Col("_Color", Color.white);
        Num("_AlphaRemapMin", 0f);
        Num("_AlphaRemapMax", 1f);
        Num("_UVBase", 0f);
        Vec("_UVMappingMask", uv0);

        // Metallic, occlusion and smoothness come from the mask map (the first-person material always reads it).
        // Where the shader variant doesn't, the plain values apply: the mask's average, not 1 (the black mirror).
        Map("_MaskMap", mask);
        if (fresh) m.EnableKeyword("_MASKMAP");
        var (metal, smooth) = MaskMeans.TryGetValue(mask.Pointer, out var mean)
            ? mean : (Math.Clamp(g.Metallic, 0f, 1f), Math.Clamp(1f - g.Roughness, 0f, 1f));
        Num("_Metallic", metal);
        Num("_Smoothness", smooth);
        Num("_MetallicRemapMin", 0f);
        Num("_MetallicRemapMax", 1f);
        Num("_SmoothnessRemapMin", 0f);
        Num("_SmoothnessRemapMax", 1f);
        Num("_AORemapMin", 0f);
        Num("_AORemapMax", 1f);

        // The model's normal map; a flat one where the material reads one and the model has none.
        bool ownNormal = normal is not null;
        if (fresh)
        {
            m.EnableKeyword("_NORMALMAP_TANGENT_SPACE");
            if (ownNormal) m.EnableKeyword("_NORMALMAP");
            else m.DisableKeyword("_NORMALMAP");
        }
        if (m.IsKeywordEnabled("_NORMALMAP")) normal ??= Flat(cache, made);
        Map("_NormalMap", normal);
        Num("_NormalScale", ownNormal ? g.NormalScale : 1f);

        // Emission. The emissive map is switched on on a copy too: without it the whole part would glow.
        var em = Emission(g, e);
        bool glows = Glows(em);
        bool glowMap = glows && emissive is not null;
        Col("_EmissiveColor", glows ? em : Color.black);
        Num("_EmissiveExposureWeight", 1f);
        Num("_AlbedoAffectEmissive", 0f);
        Map("_EmissiveColorMap", glowMap ? emissive : null);
        Num("_UVEmissive", 0f);
        Vec("_UVMappingMaskEmissive", uv0);
        if (glowMap) m.EnableKeyword("_EMISSIVE_COLOR_MAP");
        else if (fresh) m.DisableKeyword("_EMISSIVE_COLOR_MAP");

        // Alpha clip where the model wants it; on a copy that has it but the model doesn't, a cutoff of 0 clips nothing.
        bool cutout = Cutout(g);
        float cutoff = cutout ? (g.AlphaMode == "MASK" ? g.AlphaCutoff : 0.5f) : 0f;
        Num("_AlphaCutoffEnable", cutout ? 1f : 0f);
        Num("_AlphaCutoff", cutoff);
        Num("_AlphaCutoffShadow", cutoff);
        Num("_UseShadowThreshold", 0f);
        if (cutout) m.EnableKeyword("_ALPHATEST_ON");
        else if (fresh) m.DisableKeyword("_ALPHATEST_ON");

        // Two-sided: the culling as the model wants it (the feature itself only turns the back faces' normals round).
        Num("_DoubleSidedEnable", g.DoubleSided ? 1f : 0f);
        Num("_CullMode", g.DoubleSided ? 0f : 2f);
        Num("_CullModeForward", g.DoubleSided ? 0f : 2f);
        if (fresh)
        {
            Num("_DoubleSidedNormalMode", 1f);
            Vec("_DoubleSidedConstants", new Vector4(1f, 1f, -1f, 0f));
            if (g.DoubleSided) m.EnableKeyword("_DOUBLESIDED_ON");
            else m.DisableKeyword("_DOUBLESIDED_ON");
        }
    }

    /// <summary>A flat normal map, for a copied material that reads one where the model has none.</summary>
    private static Texture2D Flat(Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        if (cache.TryGetValue("flat", out var t) && Util.Alive(t)) return t;
        t = Solid(new Color32(128, 128, 255, 255), true, "MR flat normal", made);
        cache["flat"] = t;
        return t;
    }

    // ------------------------------------------------------------------ textures

    private static GTexture Tex(GltfScene s, int index) =>
        index >= 0 && index < s.Textures.Count && s.Textures[index].Image >= 0 && s.Textures[index].Image < s.Images.Count
        && s.Images[s.Textures[index].Image].Data != null ? s.Textures[index] : null;

    /// <summary>An image decoded into a readable texture (null if it can't be).</summary>
    private static Texture2D Decode(GltfScene s, GTexture t, bool linear, string what, ModelEntry e)
    {
        var img = s.Images[t.Image];
        var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true, linear) { hideFlags = HideFlags.HideAndDontSave };
        bool ok;
        try { ok = ImageConversion.LoadImage(tex, img.Data, false); }
        catch { ok = false; }
        if (ok) return tex;
        UnityEngine.Object.Destroy(tex);
        Plugin.L.LogWarning($"Model '{e.Name}': the {what} image '{img.Name}' couldn't be loaded (PNG and JPG only).");
        return null;
    }

    private static void Sampling(Texture2D t, GTexture g)
    {
        t.wrapModeU = Wrap(g?.WrapS ?? 10497);
        t.wrapModeV = Wrap(g?.WrapT ?? 10497);
        bool nearest = g != null && g.MagFilter == 9728;
        t.filterMode = nearest ? FilterMode.Point : FilterMode.Trilinear;
        t.anisoLevel = nearest ? 0 : 4;
    }

    private static TextureWrapMode Wrap(int w) => w switch { 33071 => TextureWrapMode.Clamp, 33648 => TextureWrapMode.Mirror, _ => TextureWrapMode.Repeat };

    private static Texture2D Solid(Color32 c, bool linear, string name, List<Texture2D> made)
    {
        var t = new Texture2D(4, 4, TextureFormat.RGBA32, true, linear) { name = name, hideFlags = HideFlags.HideAndDontSave };
        var px = new Il2CppStructArray<Color32>(16);
        for (int i = 0; i < 16; i++) px[i] = c;
        t.SetPixels32(px);
        t.Apply(true, true);
        made.Add(t);
        return t;
    }

    private static readonly float[] ToLinear = Enumerable.Range(0, 256).Select(i =>
    {
        double c = i / 255.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }).ToArray();

    private static byte ToSrgb(float lin)
    {
        double c = Math.Clamp(lin, 0f, 1f);
        double s = c <= 0.0031308 ? c * 12.92 : 1.055 * Math.Pow(c, 1.0 / 2.4) - 0.055;
        return (byte)Math.Clamp((int)Math.Round(s * 255.0), 0, 255);
    }

    private static byte Byte(float v) => (byte)Math.Clamp((int)Math.Round(v * 255f), 0, 255);

    /// <summary>The base colour: the texture times the colour factor (baked in), or a plain colour.</summary>
    private static Texture2D BaseColor(GMaterial g, GltfScene s, ModelEntry e, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var f = g.BaseColor;
        var t = Tex(s, g.BaseColorTex);
        string key = $"base:{(t != null ? t.Image : -1)}:{f[0]}:{f[1]}:{f[2]}:{f[3]}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        Texture2D result = null;
        if (t != null)
        {
            var src = Decode(s, t, false, "base colour", e);
            if (src is not null)
            {
                if (f[0] == 1f && f[1] == 1f && f[2] == 1f && f[3] == 1f) result = src;
                else
                {
                    var px = src.GetPixels32();
                    int n = px.Length;
                    var lut = new byte[3][];
                    for (int k = 0; k < 3; k++)
                    {
                        lut[k] = new byte[256];
                        for (int i = 0; i < 256; i++) lut[k][i] = ToSrgb(ToLinear[i] * f[k]);
                    }
                    for (int i = 0; i < n; i++)
                    {
                        var c = px[i];
                        px[i] = new Color32(lut[0][c.r], lut[1][c.g], lut[2][c.b], Byte(c.a / 255f * f[3]));
                    }
                    src.SetPixels32(px);
                    result = src;
                }
                result.name = Util.GameSafe($"MR {e.Name} {g.Name} base");
                Sampling(result, t);
                result.Apply(true, true);
                made.Add(result);
            }
        }
        result ??= Solid(new Color32(ToSrgb(f[0]), ToSrgb(f[1]), ToSrgb(f[2]), Byte(f[3])), false, Util.GameSafe($"MR {e.Name} {g.Name} base"), made);
        cache[key] = result;
        return result;
    }

    /// <summary>What each mask map made holds on average (metallic, smoothness): the plain values, for a shader variant
    /// that doesn't read the mask map.</summary>
    private static readonly Dictionary<IntPtr, (float metal, float smooth)> MaskMeans = new();

    /// <summary>HDRP's mask map: R metallic, G occlusion, B unused, A smoothness (from glTF's roughness).</summary>
    private static Texture2D Mask(GMaterial g, GltfScene s, ModelEntry e, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var mrT = Tex(s, g.MetalRoughTex);
        var aoT = Tex(s, g.OcclusionTex);
        string key = $"mask:{(mrT != null ? mrT.Image : -1)}:{(aoT != null ? aoT.Image : -1)}:{g.Metallic}:{g.Roughness}:{g.OcclusionStrength}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var mean = (Math.Clamp(g.Metallic, 0f, 1f), Math.Clamp(1f - g.Roughness, 0f, 1f));
        Texture2D result;
        if (mrT == null && aoT == null)
        {
            result = Solid(new Color32(Byte(g.Metallic), 255, 0, Byte(1f - g.Roughness)), true, Util.GameSafe($"MR {e.Name} {g.Name} mask"), made);
        }
        else
        {
            var mr = mrT != null ? Decode(s, mrT, true, "metallic/roughness", e) : null;
            var ao = aoT == null ? null : aoT.Image == mrT?.Image && mr is not null ? mr : Decode(s, aoT, true, "occlusion", e);
            var size = mr ?? ao;
            if (size is null)
            {
                result = Solid(new Color32(Byte(g.Metallic), 255, 0, Byte(1f - g.Roughness)), true, Util.GameSafe($"MR {e.Name} {g.Name} mask"), made);
            }
            else
            {
                int w = size.width, h = size.height;
                var pmr = mr?.GetPixels32();
                var pao = ao is not null ? (ao == mr ? pmr : ao.GetPixels32()) : null;
                int aw = ao?.width ?? 1, ah = ao?.height ?? 1;
                var outPx = new Il2CppStructArray<Color32>(w * h);
                float str = Math.Clamp(g.OcclusionStrength, 0f, 1f);
                double sumMetal = 0, sumSmooth = 0;
                for (int y = 0; y < h; y++)
                {
                    int ay = ao is null ? 0 : Math.Min(ah - 1, (int)((y + 0.5f) * ah / h));
                    for (int x = 0; x < w; x++)
                    {
                        int i = y * w + x;
                        float metal = g.Metallic, rough = g.Roughness, occ = 1f;
                        if (pmr != null)
                        {
                            var c = pmr[i];
                            metal *= c.b / 255f;
                            rough *= c.g / 255f;
                        }
                        if (pao != null)
                        {
                            int ax = Math.Min(aw - 1, (int)((x + 0.5f) * aw / w));
                            occ = 1f + str * (pao[ay * aw + ax].r / 255f - 1f);
                        }
                        outPx[i] = new Color32(Byte(metal), Byte(occ), 0, Byte(1f - rough));
                        sumMetal += Math.Clamp(metal, 0f, 1f);
                        sumSmooth += Math.Clamp(1f - rough, 0f, 1f);
                    }
                }
                double count = Math.Max(1.0, (double)w * h);
                mean = ((float)(sumMetal / count), (float)(sumSmooth / count));
                result = new Texture2D(w, h, TextureFormat.RGBA32, true, true) { name = Util.GameSafe($"MR {e.Name} {g.Name} mask"), hideFlags = HideFlags.HideAndDontSave };
                result.SetPixels32(outPx);
                Sampling(result, mrT ?? aoT);
                result.Apply(true, true);
                made.Add(result);
            }
            if (mr is not null) UnityEngine.Object.Destroy(mr);
            if (ao is not null && ao != mr) UnityEngine.Object.Destroy(ao);
        }
        MaskMeans[result.Pointer] = mean;
        cache[key] = result;
        return result;
    }

    /// <summary>A normal map, stored linear with alpha 1 (HDRP reads X from R or A and Y from G).</summary>
    private static Texture2D Normal(GMaterial g, GltfScene s, ModelEntry e, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var t = Tex(s, g.NormalTex);
        if (t == null) return null;
        string key = $"normal:{t.Image}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var src = Decode(s, t, true, "normal", e);
        if (src is null) return null;
        var px = src.GetPixels32();
        int n = px.Length;
        for (int i = 0; i < n; i++)
        {
            var c = px[i];
            if (c.a != 255) px[i] = new Color32(c.r, c.g, c.b, 255);
        }
        var result = new Texture2D(src.width, src.height, TextureFormat.RGBA32, true, true) { name = Util.GameSafe($"MR {e.Name} {g.Name} normal"), hideFlags = HideFlags.HideAndDontSave };
        result.SetPixels32(px);
        Sampling(result, t);
        result.Apply(true, true);
        UnityEngine.Object.Destroy(src);
        made.Add(result);
        cache[key] = result;
        return result;
    }

    private static Texture2D Plain(int index, bool linear, string what, GltfScene s, ModelEntry e, Dictionary<string, Texture2D> cache, List<Texture2D> made)
    {
        var t = Tex(s, index);
        if (t == null) return null;
        string key = $"{what}:{t.Image}:{linear}";
        if (cache.TryGetValue(key, out var hit)) return hit;
        var tex = Decode(s, t, linear, what, e);
        if (tex is null) return null;
        tex.name = Util.GameSafe($"MR {e.Name} {what}");
        Sampling(tex, t);
        tex.Apply(true, true);
        made.Add(tex);
        cache[key] = tex;
        return tex;
    }
}

/// <summary>4x4 matrices (column-major, as glTF stores them) for placing a model's nodes.</summary>
internal static class M
{
    public static double[] Identity() => new double[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };

    public static double[] Trs(float[] t, float[] q, float[] s)
    {
        double x = q[0], y = q[1], z = q[2], w = q[3];
        double len = Math.Sqrt(x * x + y * y + z * z + w * w);
        if (len < 1e-12) { x = 0; y = 0; z = 0; w = 1; }
        else { x /= len; y /= len; z /= len; w /= len; }
        double r00 = 1 - 2 * (y * y + z * z), r01 = 2 * (x * y - z * w), r02 = 2 * (x * z + y * w);
        double r10 = 2 * (x * y + z * w), r11 = 1 - 2 * (x * x + z * z), r12 = 2 * (y * z - x * w);
        double r20 = 2 * (x * z - y * w), r21 = 2 * (y * z + x * w), r22 = 1 - 2 * (x * x + y * y);
        return new[]
        {
            r00 * s[0], r10 * s[0], r20 * s[0], 0,
            r01 * s[1], r11 * s[1], r21 * s[1], 0,
            r02 * s[2], r12 * s[2], r22 * s[2], 0,
            t[0], t[1], t[2], 1
        };
    }

    public static double[] Mul(double[] a, double[] b)
    {
        var c = new double[16];
        for (int col = 0; col < 4; col++)
            for (int row = 0; row < 4; row++)
            {
                double v = 0;
                for (int k = 0; k < 4; k++) v += a[k * 4 + row] * b[col * 4 + k];
                c[col * 4 + row] = v;
            }
        return c;
    }

    public static (double, double, double) Point(double[] m, double x, double y, double z) =>
        (m[0] * x + m[4] * y + m[8] * z + m[12], m[1] * x + m[5] * y + m[9] * z + m[13], m[2] * x + m[6] * y + m[10] * z + m[14]);

    public static (double, double, double) Vector(double[] m, double x, double y, double z) =>
        (m[0] * x + m[4] * y + m[8] * z, m[1] * x + m[5] * y + m[9] * z, m[2] * x + m[6] * y + m[10] * z);

    public static double Det3(double[] m) =>
        m[0] * (m[5] * m[10] - m[9] * m[6]) - m[4] * (m[1] * m[10] - m[9] * m[2]) + m[8] * (m[1] * m[6] - m[5] * m[2]);

    /// <summary>The cofactor matrix of the 3x3 part (rows r, columns c: [r*3+c]), times <paramref name="sign"/>:
    /// proportional to the inverse transpose, the matrix that carries normals.</summary>
    public static double[] Cofactor3(double[] m, double sign)
    {
        double a00 = m[0], a01 = m[4], a02 = m[8];
        double a10 = m[1], a11 = m[5], a12 = m[9];
        double a20 = m[2], a21 = m[6], a22 = m[10];
        return new[]
        {
            sign * (a11 * a22 - a12 * a21), -sign * (a10 * a22 - a12 * a20), sign * (a10 * a21 - a11 * a20),
            -sign * (a01 * a22 - a02 * a21), sign * (a00 * a22 - a02 * a20), -sign * (a00 * a21 - a01 * a20),
            sign * (a01 * a12 - a02 * a11), -sign * (a00 * a12 - a02 * a10), sign * (a00 * a11 - a01 * a10)
        };
    }

    public static (double, double, double) Apply3(double[] c, double x, double y, double z) =>
        (c[0] * x + c[1] * y + c[2] * z, c[3] * x + c[4] * y + c[5] * z, c[6] * x + c[7] * y + c[8] * z);

    public static (double, double, double) Norm((double x, double y, double z) v)
    {
        double l = Math.Sqrt(v.x * v.x + v.y * v.y + v.z * v.z);
        return l < 1e-20 ? (0, 1, 0) : (v.x / l, v.y / l, v.z / l);
    }
}
