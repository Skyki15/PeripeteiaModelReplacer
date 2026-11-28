using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.Rendering;

namespace ModelReplacer;

/// <summary>
/// Copies Direct3D 11 buffers (the vertex and index buffers the game draws its meshes from) back to the CPU, for the
/// reference export: most of the game's meshes are "unreadable", their data only on the graphics card, and Unity's own
/// GraphicsBuffer.GetData hands back zeros for them. The copy runs on Unity's render thread (GL.IssuePluginEvent), the
/// only thread allowed to use the device context: each buffer is copied into a staging buffer, mapped and read.
/// </summary>
internal static unsafe class D3D11Reader
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void RenderEventFn(int eventId);

    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDesc { public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Mapped { public IntPtr Data; public uint RowPitch, DepthPitch; }

    private static RenderEventFn _fn;
    private static IntPtr _fnPtr;
    private static IntPtr[] _queue = Array.Empty<IntPtr>();
    private static Dictionary<IntPtr, byte[]> _results = new();
    private static volatile bool _done;
    private static volatile string _error;

    public static bool Supported
    {
        get
        {
            try { return SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11; }
            catch { return false; }
        }
    }

    public static bool Done => _done;
    public static string Error => _error;
    public static int Read => _results.Count(kv => kv.Value != null);

    /// <summary>Asks the render thread to read these buffers (results come with <see cref="Done"/>).</summary>
    public static void Request(IEnumerable<IntPtr> buffers)
    {
        _queue = buffers.Where(b => b != IntPtr.Zero).Distinct().ToArray();
        _results = new Dictionary<IntPtr, byte[]>(_queue.Length);
        _error = null;
        _done = false;
        if (_fn == null)
        {
            _fn = OnRenderThread;
            _fnPtr = Marshal.GetFunctionPointerForDelegate(_fn);
        }
        GL.IssuePluginEvent(_fnPtr, 0x4D52);
    }

    public static byte[] Get(IntPtr buffer) => buffer != IntPtr.Zero && _results.TryGetValue(buffer, out var r) ? r : null;

    public static void Clear()
    {
        _queue = Array.Empty<IntPtr>();
        _results = new Dictionary<IntPtr, byte[]>();
    }

    private static void OnRenderThread(int eventId)
    {
        try
        {
            var results = new Dictionary<IntPtr, byte[]>(_queue.Length);
            foreach (var b in _queue)
            {
                byte[] data = null;
                try { data = ReadBuffer(b); }
                catch (Exception e) { _error ??= e.Message; }
                results[b] = data;
            }
            _results = results;
        }
        catch (Exception e) { _error = e.Message; }
        finally { _done = true; }
    }

    // ------------------------------------------------------------------ COM calls (vtable slots from d3d11.h)

    private static IntPtr Slot(IntPtr obj, int i) => ((IntPtr*)*(IntPtr*)obj)[i];

    private static void Release(IntPtr obj)
    {
        if (obj != IntPtr.Zero) ((delegate* unmanaged[Stdcall]<IntPtr, uint>)Slot(obj, 2))(obj);
    }

    private static byte[] ReadBuffer(IntPtr buffer)
    {
        IntPtr device = IntPtr.Zero, context = IntPtr.Zero, staging = IntPtr.Zero;
        try
        {
            // ID3D11DeviceChild::GetDevice (3), ID3D11Buffer::GetDesc (10)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, void>)Slot(buffer, 3))(buffer, &device);
            if (device == IntPtr.Zero) return null;
            BufferDesc desc;
            ((delegate* unmanaged[Stdcall]<IntPtr, BufferDesc*, void>)Slot(buffer, 10))(buffer, &desc);
            if (desc.ByteWidth == 0 || desc.ByteWidth > 512u * 1024 * 1024) return null;

            // ID3D11Device::CreateBuffer (3): a staging copy the CPU can read
            var sd = new BufferDesc { ByteWidth = desc.ByteWidth, Usage = 3 /* STAGING */, BindFlags = 0, CpuAccessFlags = 0x20000 /* READ */, MiscFlags = 0, StructureByteStride = 0 };
            int hr = ((delegate* unmanaged[Stdcall]<IntPtr, BufferDesc*, IntPtr, IntPtr*, int>)Slot(device, 3))(device, &sd, IntPtr.Zero, &staging);
            if (hr < 0 || staging == IntPtr.Zero) return null;

            // ID3D11Device::GetImmediateContext (40), ID3D11DeviceContext::CopyResource (47), Map (14), Unmap (15)
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr*, void>)Slot(device, 40))(device, &context);
            if (context == IntPtr.Zero) return null;
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, void>)Slot(context, 47))(context, staging, buffer);
            Mapped m;
            hr = ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, uint, uint, Mapped*, int>)Slot(context, 14))(context, staging, 0, 1 /* READ */, 0, &m);
            if (hr < 0 || m.Data == IntPtr.Zero) return null;
            var r = new byte[desc.ByteWidth];
            Marshal.Copy(m.Data, r, 0, r.Length);
            ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, uint, void>)Slot(context, 15))(context, staging, 0);
            return r;
        }
        finally
        {
            Release(staging);
            Release(context);
            Release(device);
        }
    }
}
