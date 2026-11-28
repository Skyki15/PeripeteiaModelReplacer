using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;
using UnityEngine.Rendering;

namespace ModelReplacer;

/// <summary>A mesh's vertices, normals, first UV map and triangles (per sub-mesh), in its own space.</summary>
internal sealed class MeshData
{
    public Vector3[] V, N;
    public Vector2[] UV;
    public int[][] Sub;
    public Vector3 Min, Max;
}

/// <summary>
/// Reads a mesh, also one the game keeps "unreadable" (its data only on the graphics card, as for most of the game's
/// models): then its vertex and index buffers, copied back from the graphics card (D3D11Reader), are decoded by the
/// mesh's vertex layout.
/// </summary>
internal static class MeshReader
{
    /// <summary>The graphics card buffers an unreadable mesh is drawn from (its vertex streams and its indices).</summary>
    public static IEnumerable<IntPtr> Buffers(Mesh mesh)
    {
        int streams = 0;
        try { streams = mesh.vertexBufferCount; } catch { }
        for (int s = 0; s < streams; s++)
        {
            IntPtr p = IntPtr.Zero;
            try { p = mesh.GetNativeVertexBufferPtr(s); } catch { }
            if (p != IntPtr.Zero) yield return p;
        }
        IntPtr ib = IntPtr.Zero;
        try { ib = mesh.GetNativeIndexBufferPtr(); } catch { }
        if (ib != IntPtr.Zero) yield return ib;
    }

    /// <summary>The mesh's data: read directly, or decoded from its graphics card buffers (<paramref name="gpu"/>).</summary>
    public static MeshData Read(Mesh mesh, Func<IntPtr, byte[]> gpu)
    {
        try
        {
            var d = mesh.isReadable ? Cpu(mesh) : Gpu(mesh, gpu);
            if (d == null || d.V == null || d.V.Length == 0) return null;
            d.Min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            d.Max = new Vector3(float.MinValue, float.MinValue, float.MinValue);
            foreach (var v in d.V) { d.Min = Vector3.Min(d.Min, v); d.Max = Vector3.Max(d.Max, v); }
            return d;
        }
        catch (Exception e)
        {
            Util.Warn("mesh-read", e);
            return null;
        }
    }

    private static MeshData Cpu(Mesh mesh)
    {
        var d = new MeshData();
        var v = mesh.vertices;
        int n = v.Length;
        d.V = new Vector3[n];
        for (int i = 0; i < n; i++) d.V[i] = v[i];
        var nrm = mesh.normals;
        if (nrm != null && nrm.Length == n)
        {
            d.N = new Vector3[n];
            for (int i = 0; i < n; i++) d.N[i] = nrm[i];
        }
        var uv = mesh.uv;
        if (uv != null && uv.Length == n)
        {
            d.UV = new Vector2[n];
            for (int i = 0; i < n; i++) d.UV[i] = uv[i];
        }
        d.Sub = new int[mesh.subMeshCount][];
        for (int s = 0; s < d.Sub.Length; s++)
        {
            if (mesh.GetTopology(s) != MeshTopology.Triangles) { d.Sub[s] = Array.Empty<int>(); continue; }
            var t = mesh.GetTriangles(s);
            var r = new int[t.Length];
            for (int i = 0; i < r.Length; i++) r[i] = t[i];
            d.Sub[s] = r;
        }
        return d;
    }

    // ------------------------------------------------------------------ from the graphics card

    private static MeshData Gpu(Mesh mesh, Func<IntPtr, byte[]> gpu)
    {
        int n = mesh.vertexCount;
        if (n <= 0 || gpu == null) return null;
        var streams = new Dictionary<int, byte[]>();
        byte[] Stream(int s)
        {
            if (!streams.TryGetValue(s, out var b))
            {
                b = gpu(mesh.GetNativeVertexBufferPtr(s));
                streams[s] = b;
            }
            return b;
        }

        float[] Attr(VertexAttribute a, int want)
        {
            if (!mesh.HasVertexAttribute(a)) return null;
            int stream = mesh.GetVertexAttributeStream(a);
            int offset = mesh.GetVertexAttributeOffset(a);
            int dim = mesh.GetVertexAttributeDimension(a);
            var fmt = mesh.GetVertexAttributeFormat(a);
            int stride = mesh.GetVertexBufferStride(stream);
            var buf = Stream(stream);
            int size = Size(fmt);
            if (buf == null || size == 0 || dim < want || (n - 1) * stride + offset + want * size > buf.Length) return null;
            var r = new float[n * want];
            for (int i = 0; i < n; i++)
            {
                int o = i * stride + offset;
                for (int k = 0; k < want; k++) r[i * want + k] = Comp(buf, o + k * size, fmt);
            }
            return r;
        }

        var d = new MeshData();
        var pos = Attr(VertexAttribute.Position, 3);
        if (pos == null) return null;
        d.V = new Vector3[n];
        for (int i = 0; i < n; i++) d.V[i] = new Vector3(pos[3 * i], pos[3 * i + 1], pos[3 * i + 2]);
        var nrm = Attr(VertexAttribute.Normal, 3);
        if (nrm != null)
        {
            d.N = new Vector3[n];
            for (int i = 0; i < n; i++) d.N[i] = new Vector3(nrm[3 * i], nrm[3 * i + 1], nrm[3 * i + 2]).normalized;
        }
        var uv = Attr(VertexAttribute.TexCoord0, 2);
        if (uv != null)
        {
            d.UV = new Vector2[n];
            for (int i = 0; i < n; i++) d.UV[i] = new Vector2(uv[2 * i], uv[2 * i + 1]);
        }

        var ib = gpu(mesh.GetNativeIndexBufferPtr());
        bool wide = mesh.indexFormat == IndexFormat.UInt32;
        int isz = wide ? 4 : 2;
        d.Sub = new int[mesh.subMeshCount][];
        for (int s = 0; s < d.Sub.Length; s++)
        {
            if (ib == null || mesh.GetTopology(s) != MeshTopology.Triangles) { d.Sub[s] = Array.Empty<int>(); continue; }
            int start = (int)mesh.GetIndexStart(s), count = (int)mesh.GetIndexCount(s), bv = (int)mesh.GetBaseVertex(s);
            if ((start + count) * isz > ib.Length) { d.Sub[s] = Array.Empty<int>(); continue; }
            var r = new int[count];
            for (int k = 0; k < count; k++)
            {
                int o = (start + k) * isz;
                int idx = wide ? (int)BitConverter.ToUInt32(ib, o) : BitConverter.ToUInt16(ib, o);
                r[k] = Math.Clamp(idx + bv, 0, n - 1);
            }
            d.Sub[s] = r;
        }
        return d;
    }

    private static int Size(VertexAttributeFormat f) => f switch
    {
        VertexAttributeFormat.Float32 or VertexAttributeFormat.UInt32 or VertexAttributeFormat.SInt32 => 4,
        VertexAttributeFormat.Float16 or VertexAttributeFormat.UNorm16 or VertexAttributeFormat.SNorm16 or VertexAttributeFormat.UInt16 or VertexAttributeFormat.SInt16 => 2,
        VertexAttributeFormat.UNorm8 or VertexAttributeFormat.SNorm8 or VertexAttributeFormat.UInt8 or VertexAttributeFormat.SInt8 => 1,
        _ => 0
    };

    private static float Comp(byte[] b, int o, VertexAttributeFormat f) => f switch
    {
        VertexAttributeFormat.Float32 => BitConverter.ToSingle(b, o),
        VertexAttributeFormat.Float16 => (float)BitConverter.ToHalf(b, o),
        VertexAttributeFormat.UNorm8 => b[o] / 255f,
        VertexAttributeFormat.SNorm8 => Math.Max((sbyte)b[o] / 127f, -1f),
        VertexAttributeFormat.UNorm16 => BitConverter.ToUInt16(b, o) / 65535f,
        VertexAttributeFormat.SNorm16 => Math.Max(BitConverter.ToInt16(b, o) / 32767f, -1f),
        VertexAttributeFormat.UInt8 => b[o],
        VertexAttributeFormat.SInt8 => (sbyte)b[o],
        VertexAttributeFormat.UInt16 => BitConverter.ToUInt16(b, o),
        VertexAttributeFormat.SInt16 => BitConverter.ToInt16(b, o),
        VertexAttributeFormat.UInt32 => BitConverter.ToUInt32(b, o),
        VertexAttributeFormat.SInt32 => BitConverter.ToInt32(b, o),
        _ => 0f
    };
}
