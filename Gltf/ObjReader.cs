using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace ModelReplacer.Gltf;

/// <summary>
/// Reads a Wavefront OBJ file (with its .mtl materials and their textures) into a <see cref="GltfScene"/>, so OBJ
/// models load like glTF ones. OBJ is right-handed with +Y up like glTF; its texture V runs up, glTF's down. Each
/// "o"/"g" object becomes a node, each material in it a part. MTL: Kd (+ map_Kd), d/Tr (alpha), map_Bump/bump/norm
/// (normal map), Ns (shininess, turned into roughness), the PBR extension's Pr/Pm/Ke (+ map_Pr/map_Pm/map_Ke).
/// </summary>
internal static class ObjReader
{
    private static readonly CultureInfo Ci = CultureInfo.InvariantCulture;

    private sealed class Part
    {
        public readonly List<float> P = new(), N = new(), UV = new();
        public readonly List<int> Idx = new();
        public readonly Dictionary<(int, int, int), int> Map = new();
        public bool MissingNormals;
    }

    public static GltfScene Load(string path)
    {
        var s = new GltfScene();
        string dir = Path.GetDirectoryName(path) ?? ".";
        var v = new List<float[]>();
        var vt = new List<float[]>();
        var vn = new List<float[]>();
        var objects = new List<(string name, Dictionary<string, Part> parts)>();
        Dictionary<string, Part> current = null;
        string material = "";
        var materialIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var mtlFiles = new List<string>();

        Dictionary<string, Part> Object(string name)
        {
            var parts = new Dictionary<string, Part>(StringComparer.Ordinal);
            objects.Add((name, parts));
            return parts;
        }

        foreach (var raw in File.ReadLines(path))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int sp = line.IndexOf(' ');
            string key = sp < 0 ? line : line.Substring(0, sp);
            string rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
            switch (key)
            {
                case "v": v.Add(Floats(rest, 3)); break;
                case "vt": vt.Add(Floats(rest, 2)); break;
                case "vn": vn.Add(Floats(rest, 3)); break;
                case "o":
                case "g":
                    current = Object(rest.Length > 0 ? rest : $"object {objects.Count}");
                    break;
                case "usemtl": material = rest; break;
                case "mtllib": mtlFiles.Add(rest); break;
                case "f":
                {
                    current ??= Object(Path.GetFileNameWithoutExtension(path));
                    if (!current.TryGetValue(material, out var part)) current[material] = part = new Part();
                    var corners = new List<int>();
                    foreach (var tok in rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var q = tok.Split('/');
                        int pi = Index(q[0], v.Count);
                        int ti = q.Length > 1 && q[1].Length > 0 ? Index(q[1], vt.Count) : -1;
                        int ni = q.Length > 2 && q[2].Length > 0 ? Index(q[2], vn.Count) : -1;
                        if (pi < 0 || pi >= v.Count) { corners.Clear(); break; }
                        if (!part.Map.TryGetValue((pi, ti, ni), out int vi))
                        {
                            vi = part.P.Count / 3;
                            part.Map[(pi, ti, ni)] = vi;
                            part.P.AddRange(v[pi]);
                            if (ti >= 0 && ti < vt.Count) { part.UV.Add(vt[ti][0]); part.UV.Add(1f - vt[ti][1]); }
                            else { part.UV.Add(0f); part.UV.Add(0f); }
                            if (ni >= 0 && ni < vn.Count) part.N.AddRange(vn[ni]);
                            else { part.N.AddRange(new[] { 0f, 0f, 0f }); part.MissingNormals = true; }
                        }
                        corners.Add(vi);
                    }
                    for (int k = 1; k + 1 < corners.Count; k++) { part.Idx.Add(corners[0]); part.Idx.Add(corners[k]); part.Idx.Add(corners[k + 1]); }
                    break;
                }
            }
        }

        foreach (var mtl in mtlFiles) ReadMtl(Path.Combine(dir, mtl), dir, s, materialIndex);
        if (mtlFiles.Count == 0)
        {
            string guess = Path.ChangeExtension(path, ".mtl");
            if (File.Exists(guess)) ReadMtl(guess, dir, s, materialIndex);
        }

        foreach (var (name, parts) in objects)
        {
            var mesh = new GMesh { Name = name };
            foreach (var kv in parts)
            {
                var part = kv.Value;
                if (part.Idx.Count < 3) continue;
                int mat = -1;
                if (kv.Key.Length > 0 && !materialIndex.TryGetValue(kv.Key, out mat))
                {
                    s.Warn($"material '{kv.Key}' isn't in the .mtl file: shown plain");
                    mat = -1;
                }
                mesh.Primitives.Add(new GPrimitive
                {
                    Positions = part.P.ToArray(),
                    Normals = part.MissingNormals ? null : part.N.ToArray(),
                    Uv0 = part.UV.ToArray(),
                    Indices = part.Idx.ToArray(),
                    Material = mat
                });
            }
            if (mesh.Primitives.Count == 0) continue;
            s.Meshes.Add(mesh);
            s.Nodes.Add(new GNode { Name = name, Mesh = s.Meshes.Count - 1 });
            s.Roots.Add(s.Nodes.Count - 1);
        }
        return s;
    }

    private static int Index(string t, int count)
    {
        if (!int.TryParse(t, NumberStyles.Integer, Ci, out int i)) return -1;
        return i < 0 ? count + i : i - 1;
    }

    private static float[] Floats(string rest, int n)
    {
        var r = new float[n];
        var p = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < n && i < p.Length; i++) float.TryParse(p[i], NumberStyles.Float, Ci, out r[i]);
        return r;
    }

    private static void ReadMtl(string file, string dir, GltfScene s, Dictionary<string, int> index)
    {
        if (!File.Exists(file)) { s.Warn($"{Path.GetFileName(file)} not found: materials are plain"); return; }
        GMaterial m = null;
        bool hasPbr = false;
        float ns = -1f;
        void Done()
        {
            if (m == null) return;
            if (!hasPbr)
            {
                // Plain OBJ materials: shininess (0..1000) to roughness, metal by name.
                m.Roughness = ns >= 0 ? Math.Clamp(1f - (float)Math.Sqrt(ns / 1000.0), 0.2f, 0.95f) : 0.7f;
                m.Metallic = m.Name.IndexOf("metal", StringComparison.OrdinalIgnoreCase) >= 0 || m.Name.IndexOf("steel", StringComparison.OrdinalIgnoreCase) >= 0 ? 0.8f : 0f;
            }
        }
        foreach (var raw in File.ReadLines(file))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int sp = line.IndexOf(' ');
            string key = (sp < 0 ? line : line.Substring(0, sp)).ToLowerInvariant();
            string rest = sp < 0 ? "" : line.Substring(sp + 1).Trim();
            if (key == "newmtl")
            {
                Done();
                m = new GMaterial { Name = rest, Metallic = 0f, Roughness = 0.7f };
                hasPbr = false;
                ns = -1f;
                index[rest] = s.Materials.Count;
                s.Materials.Add(m);
                continue;
            }
            if (m == null) continue;
            switch (key)
            {
                case "kd": { var c = Floats(rest, 3); m.BaseColor = new[] { c[0], c[1], c[2], m.BaseColor[3] }; break; }
                case "d": { var a = Floats(rest, 1)[0]; m.BaseColor[3] = a; if (a < 0.99f) m.AlphaMode = "BLEND"; break; }
                case "tr": { var a = 1f - Floats(rest, 1)[0]; m.BaseColor[3] = a; if (a < 0.99f) m.AlphaMode = "BLEND"; break; }
                case "ns": ns = Floats(rest, 1)[0]; break;
                case "pr": m.Roughness = Floats(rest, 1)[0]; hasPbr = true; break;
                case "pm": m.Metallic = Floats(rest, 1)[0]; hasPbr = true; break;
                case "ke": m.Emissive = Floats(rest, 3); break;
                case "map_kd": m.BaseColorTex = Texture(rest, dir, s); break;
                case "map_bump":
                case "bump":
                case "norm": m.NormalTex = Texture(rest, dir, s); break;
                case "map_ke": m.EmissiveTex = Texture(rest, dir, s); if (m.Emissive[0] + m.Emissive[1] + m.Emissive[2] == 0f) m.Emissive = new[] { 1f, 1f, 1f }; break;
                case "map_d": if (m.AlphaMode == "OPAQUE") m.AlphaMode = "MASK"; break;
            }
        }
        Done();
    }

    /// <summary>A texture from an MTL map line (options like "-bm 1" before the file name are skipped).</summary>
    private static int Texture(string rest, string dir, GltfScene s)
    {
        var parts = rest.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        string name = null;
        for (int i = 0; i < parts.Length; i++)
        {
            if (parts[i].StartsWith("-"))
            {
                // Options take one to three numbers; skip them.
                while (i + 1 < parts.Length && float.TryParse(parts[i + 1], NumberStyles.Float, Ci, out _)) i++;
                continue;
            }
            name = string.Join(" ", parts, i, parts.Length - i);
            break;
        }
        if (string.IsNullOrEmpty(name)) return -1;
        string full = Path.Combine(dir, name.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar));
        if (!File.Exists(full))
        {
            s.Warn($"texture '{name}' not found next to the model");
            return -1;
        }
        string ext = Path.GetExtension(full).ToLowerInvariant();
        s.Images.Add(new GImage { Name = Path.GetFileNameWithoutExtension(full), MimeType = ext is ".jpg" or ".jpeg" ? "image/jpeg" : "image/png", Data = File.ReadAllBytes(full) });
        s.Textures.Add(new GTexture { Image = s.Images.Count - 1 });
        return s.Textures.Count - 1;
    }
}
