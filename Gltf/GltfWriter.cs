using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace ModelReplacer.Gltf;

/// <summary>
/// Writes a small glTF 2.0 file: a node tree, triangle meshes (positions, normals, one UV map), simple materials with a
/// base colour texture. Used for the reference models (.gltf + .bin, textures as separate PNG files shared between
/// them) and for test models (.glb). Everything is given in glTF's own coordinates.
/// </summary>
internal sealed class GltfWriter
{
    private sealed class Node
    {
        public string Name;
        public readonly List<int> Children = new();
        public int Mesh = -1;
        public float[] T, R, S;
    }

    private sealed class Prim { public int Pos, Nrm = -1, Uv = -1, Idx, Mat = -1; }
    private sealed class MeshRec { public string Name; public readonly List<Prim> Prims = new(); }
    private sealed class Acc { public int View, ComponentType, Count; public string Type; public float[] Min, Max; }
    private sealed class ViewRec { public int Offset, Length, Target; }
    private sealed class Mat { public string Name; public float[] Color; public int Tex = -1; public float Metal, Rough; public bool DoubleSided; }
    private sealed class Img { public string Uri, Mime; public byte[] Data; public int View = -1; }

    private readonly List<Node> _nodes = new();
    private readonly List<int> _roots = new();
    private readonly List<MeshRec> _meshes = new();
    private readonly List<Acc> _accessors = new();
    private readonly List<ViewRec> _views = new();
    private readonly List<Mat> _materials = new();
    private readonly List<Img> _images = new();
    private readonly Dictionary<string, int> _texByUri = new(StringComparer.OrdinalIgnoreCase);
    private readonly MemoryStream _bin = new();

    public string Generator = "Peripeteia Model Replacer";

    public int NodeCount => _nodes.Count;

    /// <summary>A node under <paramref name="parent"/> (-1: a root node).</summary>
    public int AddNode(string name, int parent, float[] t = null, float[] r = null, float[] s = null)
    {
        _nodes.Add(new Node { Name = name, T = t, R = r, S = s });
        int i = _nodes.Count - 1;
        if (parent < 0) _roots.Add(i);
        else _nodes[parent].Children.Add(i);
        return i;
    }

    public void SetMesh(int node, int mesh) => _nodes[node].Mesh = mesh;

    public int AddMesh(string name)
    {
        _meshes.Add(new MeshRec { Name = name });
        return _meshes.Count - 1;
    }

    /// <summary>One part of a mesh: positions (xyz), optional normals (xyz) and UVs (uv), triangles, a material.</summary>
    public void AddPrimitive(int mesh, float[] pos, float[] nrm, float[] uv, int[] idx, int material)
    {
        int n = pos.Length / 3;
        var p = new Prim { Mat = material };
        var min = new[] { float.MaxValue, float.MaxValue, float.MaxValue };
        var max = new[] { float.MinValue, float.MinValue, float.MinValue };
        for (int i = 0; i < n; i++)
            for (int k = 0; k < 3; k++)
            {
                min[k] = Math.Min(min[k], pos[i * 3 + k]);
                max[k] = Math.Max(max[k], pos[i * 3 + k]);
            }
        if (n == 0) { min = new float[3]; max = new float[3]; }
        p.Pos = FloatAccessor(pos, n, "VEC3", min, max);
        if (nrm != null && nrm.Length == n * 3) p.Nrm = FloatAccessor(nrm, n, "VEC3");
        if (uv != null && uv.Length == n * 2) p.Uv = FloatAccessor(uv, n, "VEC2");
        p.Idx = IndexAccessor(idx);
        _meshes[mesh].Prims.Add(p);
    }

    public int AddMaterial(string name, float[] color, int texture, float metallic, float roughness, bool doubleSided = false)
    {
        _materials.Add(new Mat { Name = name, Color = color ?? new[] { 1f, 1f, 1f, 1f }, Tex = texture, Metal = metallic, Rough = roughness, DoubleSided = doubleSided });
        return _materials.Count - 1;
    }

    /// <summary>A texture whose image is a file next to the .gltf (relative URI, forward slashes).</summary>
    public int AddTextureUri(string uri)
    {
        if (_texByUri.TryGetValue(uri, out int t)) return t;
        _images.Add(new Img { Uri = uri });
        _texByUri[uri] = _images.Count - 1;
        return _images.Count - 1;
    }

    /// <summary>A texture whose image is stored in the file itself (PNG or JPEG bytes).</summary>
    public int AddTextureData(byte[] data, string mime)
    {
        _images.Add(new Img { Data = data, Mime = mime });
        return _images.Count - 1;
    }

    // ------------------------------------------------------------------ binary data

    private int AddView(byte[] data, int target)
    {
        while (_bin.Length % 4 != 0) _bin.WriteByte(0);
        var v = new ViewRec { Offset = (int)_bin.Length, Length = data.Length, Target = target };
        _bin.Write(data, 0, data.Length);
        _views.Add(v);
        return _views.Count - 1;
    }

    private int FloatAccessor(float[] data, int count, string type, float[] min = null, float[] max = null)
    {
        var bytes = new byte[data.Length * 4];
        Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
        int view = AddView(bytes, 34962);
        _accessors.Add(new Acc { View = view, ComponentType = 5126, Count = count, Type = type, Min = min, Max = max });
        return _accessors.Count - 1;
    }

    private int IndexAccessor(int[] idx)
    {
        var bytes = new byte[idx.Length * 4];
        Buffer.BlockCopy(idx, 0, bytes, 0, bytes.Length);
        int view = AddView(bytes, 34963);
        _accessors.Add(new Acc { View = view, ComponentType = 5125, Count = idx.Length, Type = "SCALAR" });
        return _accessors.Count - 1;
    }

    // ------------------------------------------------------------------ saving

    /// <summary>A .gltf (JSON) with its binary data in a .bin of the same name next to it.</summary>
    public void SaveGltf(string path)
    {
        string binName = Path.GetFileNameWithoutExtension(path) + ".bin";
        foreach (var img in _images)
            if (img.Data != null && img.View < 0) img.View = AddView(img.Data, 0);
        File.WriteAllBytes(Path.Combine(Path.GetDirectoryName(path) ?? ".", binName), _bin.ToArray());
        File.WriteAllText(path, Json(binName, true), new UTF8Encoding(false));
    }

    /// <summary>A single .glb file with everything inside.</summary>
    public void SaveGlb(string path)
    {
        foreach (var img in _images)
            if (img.Data != null && img.View < 0) img.View = AddView(img.Data, 0);
        while (_bin.Length % 4 != 0) _bin.WriteByte(0);
        var json = Encoding.UTF8.GetBytes(Json(null, false));
        int jsonLen = (json.Length + 3) & ~3;
        var bin = _bin.ToArray();
        int total = 12 + 8 + jsonLen + (bin.Length > 0 ? 8 + bin.Length : 0);
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write(0x46546C67u); w.Write(2u); w.Write((uint)total);
        w.Write((uint)jsonLen); w.Write(0x4E4F534Au);
        w.Write(json);
        for (int i = json.Length; i < jsonLen; i++) w.Write((byte)0x20);
        if (bin.Length > 0)
        {
            w.Write((uint)bin.Length); w.Write(0x004E4942u);
            w.Write(bin);
        }
    }

    private string Json(string binUri, bool indented)
    {
        using var ms = new MemoryStream();
        using (var j = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = indented }))
        {
            j.WriteStartObject();
            j.WriteStartObject("asset");
            j.WriteString("version", "2.0");
            j.WriteString("generator", Generator);
            j.WriteEndObject();

            j.WriteNumber("scene", 0);
            j.WriteStartArray("scenes");
            j.WriteStartObject();
            j.WriteStartArray("nodes");
            foreach (int r in _roots) j.WriteNumberValue(r);
            j.WriteEndArray();
            j.WriteEndObject();
            j.WriteEndArray();

            j.WriteStartArray("nodes");
            foreach (var n in _nodes)
            {
                j.WriteStartObject();
                j.WriteString("name", n.Name);
                if (n.Mesh >= 0) j.WriteNumber("mesh", n.Mesh);
                if (n.Children.Count > 0)
                {
                    j.WriteStartArray("children");
                    foreach (int c in n.Children) j.WriteNumberValue(c);
                    j.WriteEndArray();
                }
                if (n.T != null && (n.T[0] != 0 || n.T[1] != 0 || n.T[2] != 0)) WriteFloats(j, "translation", n.T);
                if (n.R != null && (n.R[0] != 0 || n.R[1] != 0 || n.R[2] != 0 || n.R[3] != 1)) WriteFloats(j, "rotation", n.R);
                if (n.S != null && (n.S[0] != 1 || n.S[1] != 1 || n.S[2] != 1)) WriteFloats(j, "scale", n.S);
                j.WriteEndObject();
            }
            j.WriteEndArray();

            if (_meshes.Count > 0)
            {
                j.WriteStartArray("meshes");
                foreach (var m in _meshes)
                {
                    j.WriteStartObject();
                    j.WriteString("name", m.Name);
                    j.WriteStartArray("primitives");
                    foreach (var p in m.Prims)
                    {
                        j.WriteStartObject();
                        j.WriteStartObject("attributes");
                        j.WriteNumber("POSITION", p.Pos);
                        if (p.Nrm >= 0) j.WriteNumber("NORMAL", p.Nrm);
                        if (p.Uv >= 0) j.WriteNumber("TEXCOORD_0", p.Uv);
                        j.WriteEndObject();
                        j.WriteNumber("indices", p.Idx);
                        if (p.Mat >= 0) j.WriteNumber("material", p.Mat);
                        j.WriteEndObject();
                    }
                    j.WriteEndArray();
                    j.WriteEndObject();
                }
                j.WriteEndArray();
            }

            if (_materials.Count > 0)
            {
                j.WriteStartArray("materials");
                foreach (var m in _materials)
                {
                    j.WriteStartObject();
                    j.WriteString("name", m.Name);
                    j.WriteStartObject("pbrMetallicRoughness");
                    WriteFloats(j, "baseColorFactor", m.Color);
                    if (m.Tex >= 0)
                    {
                        j.WriteStartObject("baseColorTexture");
                        j.WriteNumber("index", m.Tex);
                        j.WriteEndObject();
                    }
                    j.WriteNumber("metallicFactor", m.Metal);
                    j.WriteNumber("roughnessFactor", m.Rough);
                    j.WriteEndObject();
                    if (m.DoubleSided) j.WriteBoolean("doubleSided", true);
                    j.WriteEndObject();
                }
                j.WriteEndArray();
            }

            if (_images.Count > 0)
            {
                j.WriteStartArray("samplers");
                j.WriteStartObject();
                j.WriteNumber("magFilter", 9729);
                j.WriteNumber("minFilter", 9987);
                j.WriteEndObject();
                j.WriteEndArray();

                j.WriteStartArray("textures");
                for (int i = 0; i < _images.Count; i++)
                {
                    j.WriteStartObject();
                    j.WriteNumber("sampler", 0);
                    j.WriteNumber("source", i);
                    j.WriteEndObject();
                }
                j.WriteEndArray();

                j.WriteStartArray("images");
                foreach (var img in _images)
                {
                    j.WriteStartObject();
                    if (img.View >= 0)
                    {
                        j.WriteNumber("bufferView", img.View);
                        j.WriteString("mimeType", img.Mime ?? "image/png");
                    }
                    else j.WriteString("uri", img.Uri);
                    j.WriteEndObject();
                }
                j.WriteEndArray();
            }

            if (_accessors.Count > 0)
            {
                j.WriteStartArray("accessors");
                foreach (var a in _accessors)
                {
                    j.WriteStartObject();
                    j.WriteNumber("bufferView", a.View);
                    j.WriteNumber("componentType", a.ComponentType);
                    j.WriteNumber("count", a.Count);
                    j.WriteString("type", a.Type);
                    if (a.Min != null) WriteFloats(j, "min", a.Min);
                    if (a.Max != null) WriteFloats(j, "max", a.Max);
                    j.WriteEndObject();
                }
                j.WriteEndArray();
            }

            if (_views.Count > 0)
            {
                j.WriteStartArray("bufferViews");
                foreach (var v in _views)
                {
                    j.WriteStartObject();
                    j.WriteNumber("buffer", 0);
                    j.WriteNumber("byteOffset", v.Offset);
                    j.WriteNumber("byteLength", v.Length);
                    if (v.Target != 0) j.WriteNumber("target", v.Target);
                    j.WriteEndObject();
                }
                j.WriteEndArray();

                j.WriteStartArray("buffers");
                j.WriteStartObject();
                j.WriteNumber("byteLength", _bin.Length);
                if (binUri != null) j.WriteString("uri", binUri);
                j.WriteEndObject();
                j.WriteEndArray();
            }
            j.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteFloats(Utf8JsonWriter j, string name, float[] v)
    {
        j.WriteStartArray(name);
        foreach (float f in v) j.WriteNumberValue(float.IsFinite(f) ? f : 0f);
        j.WriteEndArray();
    }
}
