using System.Collections.Generic;

namespace ModelReplacer.Gltf;

// A glTF 2.0 file as plain data, in glTF's own conventions: right-handed, +Y up, a model's front facing +Z,
// counter-clockwise front faces, texture coordinates with their origin at the top left. (No Unity types here, so this
// part can be tested outside the game.)

internal sealed class GltfScene
{
    public readonly List<GNode> Nodes = new();
    public readonly List<int> Roots = new();
    public readonly List<GMesh> Meshes = new();
    public readonly List<GMaterial> Materials = new();
    public readonly List<GTexture> Textures = new();
    public readonly List<GImage> Images = new();
    public readonly List<string> Warnings = new();

    public void Warn(string w)
    {
        if (!Warnings.Contains(w)) Warnings.Add(w);
    }
}

internal sealed class GNode
{
    public string Name = "";
    public int Mesh = -1;
    public readonly List<int> Children = new();
    public float[] T = { 0f, 0f, 0f };
    public float[] R = { 0f, 0f, 0f, 1f };
    public float[] S = { 1f, 1f, 1f };
}

internal sealed class GMesh
{
    public string Name = "";
    public readonly List<GPrimitive> Primitives = new();
}

internal sealed class GPrimitive
{
    public float[] Positions; // x, y, z per vertex
    public float[] Normals;   // x, y, z per vertex, or null
    public float[] Tangents;  // x, y, z, w per vertex, or null
    public float[] Uv0;       // u, v per vertex, or null
    public int[] Indices;     // three per triangle
    public int Material = -1;

    public int VertexCount => Positions?.Length / 3 ?? 0;
}

internal sealed class GMaterial
{
    public string Name = "";
    public float[] BaseColor = { 1f, 1f, 1f, 1f }; // linear
    public int BaseColorTex = -1;
    public float Metallic = 1f, Roughness = 1f;
    public int MetalRoughTex = -1;                  // G = roughness, B = metallic
    public int NormalTex = -1;
    public float NormalScale = 1f;
    public int OcclusionTex = -1;                   // R = occlusion
    public float OcclusionStrength = 1f;
    public int EmissiveTex = -1;
    public float[] Emissive = { 0f, 0f, 0f };       // linear
    public float EmissiveStrength = 1f;             // KHR_materials_emissive_strength
    public string AlphaMode = "OPAQUE";             // OPAQUE, MASK or BLEND
    public float AlphaCutoff = 0.5f;
    public bool DoubleSided;
}

internal sealed class GTexture
{
    public int Image = -1;
    public int WrapS = 10497, WrapT = 10497; // REPEAT
    public int MinFilter = -1, MagFilter = -1;
}

internal sealed class GImage
{
    public string Name = "";
    public string MimeType = "";
    public byte[] Data;
}
