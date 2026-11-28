using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;
using UnityEngine;

namespace ModelReplacer;

internal static class Util
{
    private static readonly Dictionary<string, float> LastWarn = new();

    /// <summary>True if the wrapper is usable and (for Unity objects) not destroyed.</summary>
    public static bool Alive(Il2CppObjectBase o)
    {
        if (o is null) return false;
        try
        {
            if (o.WasCollected) return false;
            if (o is UnityEngine.Object u) return u != null;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True if <paramref name="t"/> is <paramref name="root"/> or one of its descendants.</summary>
    public static bool IsUnder(Transform t, Transform root)
    {
        if (root is null) return false;
        for (int i = 0; i < 128 && t is not null; i++, t = t.parent)
            if (t.Pointer == root.Pointer) return true;
        return false;
    }

    /// <summary>The first object under <paramref name="t"/> with this name (depth first), as the game finds its gun points.</summary>
    public static Transform FindDeep(Transform t, string name, int depth = 0)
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

    /// <summary>Logs a warning at most once every 10 seconds per key.</summary>
    public static void Warn(string key, Exception e)
    {
        float now = Time.realtimeSinceStartup;
        if (LastWarn.TryGetValue(key, out var last) && now - last < 10f) return;
        LastWarn[key] = now;
        Plugin.L.LogWarning($"[{key}] {e.GetType().Name}: {e.Message}");
    }

    /// <summary>A file or folder name without characters Windows doesn't allow.</summary>
    public static string SafeFileName(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "unnamed";
        var bad = System.IO.Path.GetInvalidFileNameChars();
        var chars = s.Trim().ToCharArray();
        for (int i = 0; i < chars.Length; i++)
            if (Array.IndexOf(bad, chars[i]) >= 0) chars[i] = '_';
        return new string(chars);
    }

    /// <summary>
    /// A name the game won't treat specially: it skips renderers whose name contains "Laser", "Point" or "ShadowCopy",
    /// treats "Reticle" as a sight reticle and materials whose name contains "Mask" as cutout masks.
    /// </summary>
    public static string GameSafe(string s)
    {
        s ??= "";
        foreach (var (bad, good) in new[] { ("ShadowCopy", "Shdw"), ("Laser", "Lsr"), ("Point", "Pt"), ("Reticle", "Rtcl"), ("Mask", "Msk") })
        {
            int i;
            while ((i = s.IndexOf(bad, StringComparison.OrdinalIgnoreCase)) >= 0) s = s.Remove(i, bad.Length).Insert(i, good);
        }
        return s;
    }
}
