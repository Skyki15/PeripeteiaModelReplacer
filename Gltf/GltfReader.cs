using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace ModelReplacer.Gltf;

/// <summary>
/// Reads a glTF 2.0 file (.glb, or .gltf with its .bin and images next to it or embedded as data URIs) into a
/// <see cref="GltfScene"/>: nodes, triangle meshes, materials and the image files' bytes. Skins, animations, morph
/// targets, cameras and lights are left out (with a warning where they'd change what you see).
/// </summary>
internal static class GltfReader
{
    private const uint GlbMagic = 0x46546C67, ChunkJson = 0x4E4F534A, ChunkBin = 0x004E4942;

    public static GltfScene Load(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string dir = Path.GetDirectoryName(path) ?? ".";
        byte[] glbBin = null;
        JsonDocument doc;
        if (bytes.Length >= 12 && BitConverter.ToUInt32(bytes, 0) == GlbMagic)
        {
            uint version = BitConverter.ToUInt32(bytes, 4);
            if (version != 2) throw new InvalidDataException($"glb version {version}: only glTF 2.0 is supported");
            int length = (int)Math.Min(BitConverter.ToUInt32(bytes, 8), (uint)bytes.Length);
            int off = 12;
            ReadOnlyMemory<byte> json = default;
            bool haveJson = false;
            while (off + 8 <= length)
            {
                int chunkLength = (int)BitConverter.ToUInt32(bytes, off);
                uint chunkType = BitConverter.ToUInt32(bytes, off + 4);
                off += 8;
                if (chunkLength < 0 || off + chunkLength > length) throw new InvalidDataException("glb chunk runs past the end of the file");
                if (chunkType == ChunkJson && !haveJson)
                {
                    json = new ReadOnlyMemory<byte>(bytes, off, chunkLength);
                    haveJson = true;
                }
                else if (chunkType == ChunkBin && glbBin == null)
                {
                    glbBin = new byte[chunkLength];
                    Buffer.BlockCopy(bytes, off, glbBin, 0, chunkLength);
                }
                off += (chunkLength + 3) & ~3;
            }
            if (!haveJson) throw new InvalidDataException("glb without a JSON chunk");
            doc = JsonDocument.Parse(json, Options);
        }
        else
        {
            int start = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
            doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(bytes, start, bytes.Length - start), Options);
        }
        using (doc) return Parse(doc.RootElement, dir, glbBin);
    }

    private static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };

    // ------------------------------------------------------------------ the document

    private struct View { public int Buffer, Offset, Length, Stride; }

    private sealed class Ctx
    {
        public GltfScene Scene;
        public List<byte[]> Buffers = new();
        public List<View> Views = new();
        public JsonElement Accessors;
    }

    private static GltfScene Parse(JsonElement root, string dir, byte[] glbBin)
    {
        var s = new GltfScene();
        var c = new Ctx { Scene = s };

        if (Obj(root, "asset", out var asset))
        {
            string v = Str(asset, "version", "2.0");
            if (!v.StartsWith("2")) throw new InvalidDataException($"glTF version {v}: only 2.0 is supported");
        }
        foreach (var e in Arr(root, "extensionsRequired"))
        {
            string ext = e.GetString() ?? "";
            if (ext is not ("KHR_materials_emissive_strength" or "KHR_texture_transform" or "KHR_materials_unlit"))
                s.Warn($"needs extension {ext}, which isn't supported (the model may look wrong)");
        }

        // Buffers and views
        int bi = 0;
        foreach (var b in Arr(root, "buffers"))
        {
            string uri = Str(b, "uri", null);
            byte[] data;
            if (uri == null)
            {
                data = bi == 0 ? glbBin : null;
                if (data == null) throw new InvalidDataException($"buffer {bi} has no data");
            }
            else data = ReadUri(uri, dir);
            c.Buffers.Add(data);
            bi++;
        }
        foreach (var v in Arr(root, "bufferViews"))
            c.Views.Add(new View { Buffer = Int(v, "buffer", 0), Offset = Int(v, "byteOffset", 0), Length = Int(v, "byteLength", 0), Stride = Int(v, "byteStride", 0) });
        c.Accessors = root.TryGetProperty("accessors", out var acc) ? acc : default;

        // Images, samplers, textures
        foreach (var im in Arr(root, "images"))
        {
            var img = new GImage { Name = Str(im, "name", ""), MimeType = Str(im, "mimeType", "") };
            try
            {
                int view = Int(im, "bufferView", -1);
                if (view >= 0) img.Data = Slice(c, view);
                else
                {
                    string uri = Str(im, "uri", null);
                    if (uri != null)
                    {
                        img.Data = ReadUri(uri, dir);
                        if (img.Name.Length == 0 && !uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) img.Name = Path.GetFileNameWithoutExtension(Uri.UnescapeDataString(uri));
                    }
                }
            }
            catch (Exception ex) { s.Warn($"image {s.Images.Count} couldn't be read: {ex.Message}"); }
            s.Images.Add(img);
        }
        var samplers = new List<JsonElement>();
        foreach (var sm in Arr(root, "samplers")) samplers.Add(sm);
        foreach (var t in Arr(root, "textures"))
        {
            var tex = new GTexture { Image = Int(t, "source", -1) };
            if (tex.Image < 0 && Obj(t, "extensions", out var tx))
            {
                foreach (var p in tx.EnumerateObject()) s.Warn($"texture format {p.Name} isn't supported (only PNG and JPG are)");
            }
            int sampler = Int(t, "sampler", -1);
            if (sampler >= 0 && sampler < samplers.Count)
            {
                var sm = samplers[sampler];
                tex.WrapS = Int(sm, "wrapS", 10497);
                tex.WrapT = Int(sm, "wrapT", 10497);
                tex.MinFilter = Int(sm, "minFilter", -1);
                tex.MagFilter = Int(sm, "magFilter", -1);
            }
            s.Textures.Add(tex);
        }

        // Materials
        foreach (var m in Arr(root, "materials"))
        {
            var g = new GMaterial { Name = Str(m, "name", $"material {s.Materials.Count}") };
            if (Obj(m, "pbrMetallicRoughness", out var pbr))
            {
                g.BaseColor = Floats(pbr, "baseColorFactor", g.BaseColor, 4);
                g.BaseColorTex = TexRef(pbr, "baseColorTexture", s, g.Name);
                g.Metallic = Float(pbr, "metallicFactor", 1f);
                g.Roughness = Float(pbr, "roughnessFactor", 1f);
                g.MetalRoughTex = TexRef(pbr, "metallicRoughnessTexture", s, g.Name);
            }
            g.NormalTex = TexRef(m, "normalTexture", s, g.Name);
            if (Obj(m, "normalTexture", out var nt)) g.NormalScale = Float(nt, "scale", 1f);
            g.OcclusionTex = TexRef(m, "occlusionTexture", s, g.Name);
            if (Obj(m, "occlusionTexture", out var ot)) g.OcclusionStrength = Float(ot, "strength", 1f);
            g.EmissiveTex = TexRef(m, "emissiveTexture", s, g.Name);
            g.Emissive = Floats(m, "emissiveFactor", g.Emissive, 3);
            g.AlphaMode = Str(m, "alphaMode", "OPAQUE").ToUpperInvariant();
            g.AlphaCutoff = Float(m, "alphaCutoff", 0.5f);
            g.DoubleSided = Bool(m, "doubleSided", false);
            if (Obj(m, "extensions", out var mx))
            {
                if (Obj(mx, "KHR_materials_emissive_strength", out var es)) g.EmissiveStrength = Float(es, "emissiveStrength", 1f);
                if (Obj(mx, "KHR_materials_unlit", out _)) s.Warn($"material '{g.Name}' is unlit: shown as an ordinary lit material");
            }
            s.Materials.Add(g);
        }

        // Meshes
        foreach (var me in Arr(root, "meshes"))
        {
            var gm = new GMesh { Name = Str(me, "name", $"mesh {s.Meshes.Count}") };
            foreach (var p in Arr(me, "primitives"))
            {
                try
                {
                    var prim = Primitive(c, p, gm.Name);
                    if (prim != null) gm.Primitives.Add(prim);
                }
                catch (Exception ex) { s.Warn($"mesh '{gm.Name}': a part couldn't be read ({ex.Message})"); }
            }
            s.Meshes.Add(gm);
        }

        // Nodes
        foreach (var n in Arr(root, "nodes"))
        {
            var node = new GNode { Name = Str(n, "name", $"node {s.Nodes.Count}"), Mesh = Int(n, "mesh", -1) };
            foreach (var ch in Arr(n, "children")) node.Children.Add(ch.GetInt32());
            if (n.TryGetProperty("matrix", out _))
            {
                var m = Floats(n, "matrix", null, 16);
                if (m != null) Decompose(m, node);
            }
            else
            {
                node.T = Floats(n, "translation", node.T, 3);
                node.R = Floats(n, "rotation", node.R, 4);
                node.S = Floats(n, "scale", node.S, 3);
            }
            if (n.TryGetProperty("skin", out _)) s.Warn($"'{node.Name}' is rigged (skinned): it's shown in its rest pose, without its bones");
            if (n.TryGetProperty("weights", out _)) s.Warn($"'{node.Name}' has shape keys: they're left out");
            s.Nodes.Add(node);
        }
        if (root.TryGetProperty("animations", out var anims) && anims.ValueKind == JsonValueKind.Array && anims.GetArrayLength() > 0)
            s.Warn("animations are left out (parts follow the game's own animated parts instead, see the readme)");

        // The scene's root nodes
        int sceneIndex = Int(root, "scene", 0);
        int si = 0;
        bool found = false;
        foreach (var sc in Arr(root, "scenes"))
        {
            if (si++ != sceneIndex) continue;
            foreach (var r in Arr(sc, "nodes")) s.Roots.Add(r.GetInt32());
            found = true;
        }
        if (!found)
        {
            var isChild = new bool[s.Nodes.Count];
            foreach (var n in s.Nodes)
                foreach (int ch in n.Children)
                    if (ch >= 0 && ch < isChild.Length) isChild[ch] = true;
            for (int i = 0; i < s.Nodes.Count; i++)
                if (!isChild[i]) s.Roots.Add(i);
        }
        // Drop references that point nowhere (a broken file shouldn't crash the loader).
        s.Roots.RemoveAll(i => i < 0 || i >= s.Nodes.Count);
        foreach (var n in s.Nodes)
        {
            n.Children.RemoveAll(i => i < 0 || i >= s.Nodes.Count);
            if (n.Mesh >= s.Meshes.Count) n.Mesh = -1;
        }
        return s;
    }

    private static int TexRef(JsonElement parent, string name, GltfScene s, string material)
    {
        if (!Obj(parent, name, out var info)) return -1;
        int index = Int(info, "index", -1);
        if (Int(info, "texCoord", 0) != 0) s.Warn($"material '{material}': {name} uses a second UV map; the first one is used");
        if (Obj(info, "extensions", out var ex) && ex.TryGetProperty("KHR_texture_transform", out _))
            s.Warn($"material '{material}': texture tiling/offset (KHR_texture_transform) is ignored");
        return index;
    }

    // ------------------------------------------------------------------ meshes

    private static GPrimitive Primitive(Ctx c, JsonElement p, string mesh)
    {
        var s = c.Scene;
        int mode = Int(p, "mode", 4);
        if (mode is 0 or 1 or 2 or 3)
        {
            s.Warn($"mesh '{mesh}': points and lines are left out");
            return null;
        }
        if (!Obj(p, "attributes", out var attr) || !attr.TryGetProperty("POSITION", out var posEl))
        {
            s.Warn($"mesh '{mesh}': a part without positions is left out");
            return null;
        }
        var prim = new GPrimitive { Positions = ReadFloats(c, posEl.GetInt32(), 3), Material = Int(p, "material", -1) };
        int count = prim.VertexCount;
        if (attr.TryGetProperty("NORMAL", out var nEl)) prim.Normals = Check(ReadFloats(c, nEl.GetInt32(), 3), count * 3);
        if (attr.TryGetProperty("TANGENT", out var tEl)) prim.Tangents = Check(ReadFloats(c, tEl.GetInt32(), 4), count * 4);
        if (attr.TryGetProperty("TEXCOORD_0", out var uvEl)) prim.Uv0 = Check(ReadFloats(c, uvEl.GetInt32(), 2), count * 2);

        int[] idx;
        int ii = Int(p, "indices", -1);
        if (ii >= 0) idx = ReadInts(c, ii);
        else
        {
            idx = new int[count];
            for (int i = 0; i < count; i++) idx[i] = i;
        }
        if (mode == 5) idx = Strip(idx);
        else if (mode == 6) idx = Fan(idx);
        // Whole triangles only, every index on a vertex.
        int tris = idx.Length / 3;
        var clean = new List<int>(tris * 3);
        for (int t = 0; t < tris; t++)
        {
            int a = idx[3 * t], b = idx[3 * t + 1], d = idx[3 * t + 2];
            if ((uint)a < (uint)count && (uint)b < (uint)count && (uint)d < (uint)count) { clean.Add(a); clean.Add(b); clean.Add(d); }
        }
        if (clean.Count != tris * 3) s.Warn($"mesh '{mesh}': some triangles point at missing vertices and are left out");
        prim.Indices = clean.ToArray();
        return prim;
    }

    private static float[] Check(float[] a, int expected) => a != null && a.Length == expected ? a : null;

    private static int[] Strip(int[] s)
    {
        var r = new List<int>();
        for (int i = 0; i + 2 < s.Length; i++)
        {
            if ((i & 1) == 0) { r.Add(s[i]); r.Add(s[i + 1]); r.Add(s[i + 2]); }
            else { r.Add(s[i + 1]); r.Add(s[i]); r.Add(s[i + 2]); }
        }
        return r.ToArray();
    }

    private static int[] Fan(int[] s)
    {
        var r = new List<int>();
        for (int i = 1; i + 1 < s.Length; i++) { r.Add(s[0]); r.Add(s[i]); r.Add(s[i + 1]); }
        return r.ToArray();
    }

    private static int Components(string type) => type switch
    {
        "SCALAR" => 1, "VEC2" => 2, "VEC3" => 3, "VEC4" => 4, "MAT2" => 4, "MAT3" => 9, "MAT4" => 16,
        _ => throw new InvalidDataException($"unknown accessor type {type}")
    };

    private static int ComponentSize(int ct) => ct switch
    {
        5120 or 5121 => 1, 5122 or 5123 => 2, 5125 or 5126 => 4,
        _ => throw new InvalidDataException($"unknown component type {ct}")
    };

    private static JsonElement Accessor(Ctx c, int index)
    {
        if (c.Accessors.ValueKind != JsonValueKind.Array || index < 0 || index >= c.Accessors.GetArrayLength())
            throw new InvalidDataException($"accessor {index} doesn't exist");
        return c.Accessors[index];
    }

    private static float[] ReadFloats(Ctx c, int index, int wantComps)
    {
        var a = Accessor(c, index);
        int comps = Components(Str(a, "type", "SCALAR"));
        if (comps != wantComps) throw new InvalidDataException($"accessor {index} has {comps} components, {wantComps} expected");
        int ct = Int(a, "componentType", 5126);
        bool normalized = Bool(a, "normalized", false);
        int count = Int(a, "count", 0);
        var result = new float[count * comps];
        int view = Int(a, "bufferView", -1);
        if (view >= 0)
        {
            var v = c.Views[view];
            var buf = c.Buffers[v.Buffer];
            int size = ComponentSize(ct);
            int stride = v.Stride > 0 ? v.Stride : size * comps;
            int start = v.Offset + Int(a, "byteOffset", 0);
            if (count > 0 && start + (count - 1) * stride + size * comps > buf.Length) throw new InvalidDataException($"accessor {index} runs past its buffer");
            for (int i = 0; i < count; i++)
            {
                int o = start + i * stride;
                for (int k = 0; k < comps; k++) result[i * comps + k] = Component(buf, o + k * size, ct, normalized);
            }
        }
        if (Obj(a, "sparse", out var sp)) ApplySparse(c, sp, result, comps, ct, normalized);
        return result;
    }

    private static void ApplySparse(Ctx c, JsonElement sp, float[] result, int comps, int ct, bool normalized)
    {
        int n = Int(sp, "count", 0);
        if (n <= 0 || !Obj(sp, "indices", out var ind) || !Obj(sp, "values", out var val)) return;
        var iv = c.Views[Int(ind, "bufferView", 0)];
        var vv = c.Views[Int(val, "bufferView", 0)];
        var ib = c.Buffers[iv.Buffer];
        var vb = c.Buffers[vv.Buffer];
        int ict = Int(ind, "componentType", 5125);
        int isz = ComponentSize(ict);
        int io = iv.Offset + Int(ind, "byteOffset", 0);
        int vsz = ComponentSize(ct);
        int vo = vv.Offset + Int(val, "byteOffset", 0);
        for (int i = 0; i < n; i++)
        {
            int target = (int)IntComponent(ib, io + i * isz, ict);
            if (target < 0 || (target + 1) * comps > result.Length) continue;
            for (int k = 0; k < comps; k++) result[target * comps + k] = Component(vb, vo + (i * comps + k) * vsz, ct, normalized);
        }
    }

    private static int[] ReadInts(Ctx c, int index)
    {
        var a = Accessor(c, index);
        int ct = Int(a, "componentType", 5125);
        int count = Int(a, "count", 0);
        var result = new int[count];
        int view = Int(a, "bufferView", -1);
        if (view < 0) return result;
        var v = c.Views[view];
        var buf = c.Buffers[v.Buffer];
        int size = ComponentSize(ct);
        int stride = v.Stride > 0 ? v.Stride : size;
        int start = v.Offset + Int(a, "byteOffset", 0);
        if (count > 0 && start + (count - 1) * stride + size > buf.Length) throw new InvalidDataException($"accessor {index} runs past its buffer");
        for (int i = 0; i < count; i++) result[i] = (int)IntComponent(buf, start + i * stride, ct);
        return result;
    }

    private static long IntComponent(byte[] b, int o, int ct) => ct switch
    {
        5121 => b[o],
        5123 => BitConverter.ToUInt16(b, o),
        5125 => BitConverter.ToUInt32(b, o),
        5120 => (sbyte)b[o],
        5122 => BitConverter.ToInt16(b, o),
        _ => (long)BitConverter.ToSingle(b, o)
    };

    private static float Component(byte[] b, int o, int ct, bool normalized)
    {
        switch (ct)
        {
            case 5126: return BitConverter.ToSingle(b, o);
            case 5121: return normalized ? b[o] / 255f : b[o];
            case 5123: { ushort v = BitConverter.ToUInt16(b, o); return normalized ? v / 65535f : v; }
            case 5125: { uint v = BitConverter.ToUInt32(b, o); return normalized ? v / 4294967295f : v; }
            case 5120: { sbyte v = (sbyte)b[o]; return normalized ? Math.Max(v / 127f, -1f) : v; }
            case 5122: { short v = BitConverter.ToInt16(b, o); return normalized ? Math.Max(v / 32767f, -1f) : v; }
            default: throw new InvalidDataException($"unknown component type {ct}");
        }
    }

    private static byte[] Slice(Ctx c, int view)
    {
        var v = c.Views[view];
        var buf = c.Buffers[v.Buffer];
        if (v.Offset + v.Length > buf.Length) throw new InvalidDataException($"buffer view {view} runs past its buffer");
        var r = new byte[v.Length];
        Buffer.BlockCopy(buf, v.Offset, r, 0, v.Length);
        return r;
    }

    private static byte[] ReadUri(string uri, string dir)
    {
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            int comma = uri.IndexOf(',');
            if (comma < 0) throw new InvalidDataException("bad data URI");
            string meta = uri.Substring(5, comma - 5);
            string data = uri.Substring(comma + 1);
            return meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(data)
                : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(data));
        }
        string rel = Uri.UnescapeDataString(uri).Replace('/', Path.DirectorySeparatorChar);
        string full = Path.GetFullPath(Path.Combine(dir, rel));
        return File.ReadAllBytes(full);
    }

    // ------------------------------------------------------------------ node matrices

    /// <summary>A column-major 4x4 matrix as translation, rotation and scale.</summary>
    internal static void Decompose(float[] m, GNode n)
    {
        n.T = new[] { m[12], m[13], m[14] };
        double c0x = m[0], c0y = m[1], c0z = m[2];
        double c1x = m[4], c1y = m[5], c1z = m[6];
        double c2x = m[8], c2y = m[9], c2z = m[10];
        double sx = Math.Sqrt(c0x * c0x + c0y * c0y + c0z * c0z);
        double sy = Math.Sqrt(c1x * c1x + c1y * c1y + c1z * c1z);
        double sz = Math.Sqrt(c2x * c2x + c2y * c2y + c2z * c2z);
        double det = c0x * (c1y * c2z - c1z * c2y) - c1x * (c0y * c2z - c0z * c2y) + c2x * (c0y * c1z - c0z * c1y);
        if (det < 0) sx = -sx;
        n.S = new[] { (float)sx, (float)sy, (float)sz };
        if (Math.Abs(sx) < 1e-12 || sy < 1e-12 || sz < 1e-12) { n.R = new[] { 0f, 0f, 0f, 1f }; return; }
        // Rotation matrix rows/columns (r[col][row])
        double r00 = c0x / sx, r10 = c0y / sx, r20 = c0z / sx;
        double r01 = c1x / sy, r11 = c1y / sy, r21 = c1z / sy;
        double r02 = c2x / sz, r12 = c2y / sz, r22 = c2z / sz;
        double qw, qx, qy, qz;
        double tr = r00 + r11 + r22;
        if (tr > 0)
        {
            double S = Math.Sqrt(tr + 1.0) * 2;
            qw = 0.25 * S; qx = (r21 - r12) / S; qy = (r02 - r20) / S; qz = (r10 - r01) / S;
        }
        else if (r00 > r11 && r00 > r22)
        {
            double S = Math.Sqrt(1.0 + r00 - r11 - r22) * 2;
            qw = (r21 - r12) / S; qx = 0.25 * S; qy = (r01 + r10) / S; qz = (r02 + r20) / S;
        }
        else if (r11 > r22)
        {
            double S = Math.Sqrt(1.0 + r11 - r00 - r22) * 2;
            qw = (r02 - r20) / S; qx = (r01 + r10) / S; qy = 0.25 * S; qz = (r12 + r21) / S;
        }
        else
        {
            double S = Math.Sqrt(1.0 + r22 - r00 - r11) * 2;
            qw = (r10 - r01) / S; qx = (r02 + r20) / S; qy = (r12 + r21) / S; qz = 0.25 * S;
        }
        double len = Math.Sqrt(qx * qx + qy * qy + qz * qz + qw * qw);
        n.R = new[] { (float)(qx / len), (float)(qy / len), (float)(qz / len), (float)(qw / len) };
    }

    // ------------------------------------------------------------------ JSON helpers

    private static bool Obj(JsonElement e, string name, out JsonElement v)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out v) && v.ValueKind == JsonValueKind.Object) return true;
        v = default;
        return false;
    }

    private static IEnumerable<JsonElement> Arr(JsonElement e, string name)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array)
            foreach (var x in v.EnumerateArray()) yield return x;
    }

    private static int Int(JsonElement e, string name, int def)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number)
        {
            if (v.TryGetInt32(out int i)) return i;
            if (v.TryGetDouble(out double d)) return (int)d;
        }
        return def;
    }

    private static float Float(JsonElement e, string name, float def)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out double d)) return (float)d;
        return def;
    }

    private static bool Bool(JsonElement e, string name, bool def)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.True) return true;
            if (v.ValueKind == JsonValueKind.False) return false;
        }
        return def;
    }

    private static string Str(JsonElement e, string name, string def)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) return v.GetString();
        return def;
    }

    private static float[] Floats(JsonElement e, string name, float[] def, int n)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array || v.GetArrayLength() < n) return def;
        var r = new float[n];
        int i = 0;
        foreach (var x in v.EnumerateArray())
        {
            if (i >= n) break;
            r[i++] = x.ValueKind == JsonValueKind.Number && x.TryGetDouble(out double d) ? (float)d : 0f;
        }
        return r;
    }
}
