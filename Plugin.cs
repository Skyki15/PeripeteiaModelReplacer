using System;
using System.IO;
using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using Il2CppInterop.Runtime.Injection;
using UnityEngine;

namespace ModelReplacer;

/// <summary>
/// Model Replacer: weapons (guns, magazines, attachments, melee weapons) show models made in Blender instead of the
/// game's own. A model is a glTF file (.glb) in BepInEx\plugins\ModelReplacer\Models\&lt;item&gt;\, loaded at runtime:
/// no Unity needed. The game's own logic (damage, muzzle, hands, animations) stays as it is; parts of the new model
/// can follow the item's animated parts. A reference export writes the game's models with their parts and marker
/// points to model by.
/// </summary>
[BepInPlugin(Guid, Name, Version)]
public class Plugin : BasePlugin
{
    public const string Guid = "community.peripeteia.modelreplacer";
    public const string Name = "Model Replacer";
    public const string Version = "0.3.3";

    internal static ManualLogSource L;
    internal static string Dir;
    internal static ConfigEntry<bool> Enabled, AutoReload, ExportReferences, LogDetails;
    internal static GameObject Root;

    public override void Load()
    {
        L = Log;
        try { Dir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location); } catch { Dir = null; }
        if (string.IsNullOrEmpty(Dir)) Dir = Path.Combine(Paths.PluginPath, "ModelReplacer");

        Enabled = Config.Bind("General", "Enabled", true,
            "Show the models in BepInEx\\plugins\\ModelReplacer\\Models instead of the game's own (for items spawned from now on).");
        AutoReload = Config.Bind("Modding", "AutoReload", true,
            "Watch the Models folder: a model saved again (for example exported from Blender) updates in the game within a second.");
        ExportReferences = Config.Bind("Modding", "ExportReferences", false,
            "Switch on to write a reference model of every weapon, magazine and attachment to BepInEx\\plugins\\ModelReplacer\\Reference " +
            "(in the next level you're in; it switches itself off afterwards). Import them into Blender to model replacements that line up.");
        LogDetails = Config.Bind("Modding", "LogDetails", false,
            "Write details about each replaced item to the log (for finding problems).");

        try { Directory.CreateDirectory(Library.ModelsDir); }
        catch (Exception e) { Log.LogWarning($"Couldn't create {Library.ModelsDir}: {e.Message}"); }
        Library.Scan();
        Patches.Apply(new Harmony(Guid));

        ClassInjector.RegisterTypeInIl2Cpp<ReplacerBehaviour>();
        Root = new GameObject("ModelReplacer.Root");
        UnityEngine.Object.DontDestroyOnLoad(Root);
        Root.hideFlags = HideFlags.HideAndDontSave;
        Root.AddComponent<ReplacerBehaviour>();

        Log.LogInfo($"{Name} {Version} loaded - {Library.Count} model(s) in {Library.ModelsDir}.");
    }
}

public class ReplacerBehaviour : MonoBehaviour
{
    public ReplacerBehaviour(IntPtr ptr) : base(ptr) { }

    public void Update()
    {
        try { Library.Tick(); } catch (Exception e) { Util.Warn("models", e); }
        try { Exporter.Tick(); } catch (Exception e) { Util.Warn("export", e); }
        try { Replacer.Tick(); } catch (Exception e) { Util.Warn("items", e); }
    }

    public void LateUpdate()
    {
        try { Replacer.LateTick(); } catch (Exception e) { Util.Warn("items-late", e); }
    }
}
