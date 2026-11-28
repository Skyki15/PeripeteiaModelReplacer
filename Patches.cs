using System;
using HarmonyLib;

namespace ModelReplacer;

internal static class Patches
{
    public static void Apply(Harmony h)
    {
        var start = AccessTools.Method(typeof(ItemInfo), nameof(ItemInfo.onStart));
        if (start == null)
        {
            Plugin.L.LogError("ItemInfo.onStart not found: models can't be replaced.");
            return;
        }
        h.Patch(start, prefix: new HarmonyMethod(typeof(Patches), nameof(StartPrefix)), postfix: new HarmonyMethod(typeof(Patches), nameof(StartPostfix)));
    }

    // Before the item gathers its renderers and materials: put the model on.
    private static void StartPrefix(ItemInfo __instance, out bool __state)
    {
        __state = false;
        try
        {
            if (__instance.started) return;
            __state = true;
            Replacer.BeforeStart(__instance);
        }
        catch (Exception e) { Util.Warn("item-start", e); }
    }

    private static void StartPostfix(ItemInfo __instance, bool __state)
    {
        if (!__state) return;
        try { Replacer.AfterStart(__instance); }
        catch (Exception e) { Util.Warn("item-started", e); }
    }
}
