using System;
using HarmonyLib;
using MegaCrit.Sts2.Core.Modding;

namespace LoadOrderManager;

[ModInitializer(nameof(Initialize))]
public static class LoadOrderManagerMod
{
    public const string ModId = "LoadOrderManager";

    private static bool _initialized;
    private static bool _harmonyPatched;

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        DebugLog.Info("Initialize called.");
        DebugLog.Info($"Mod version: {typeof(LoadOrderManagerMod).Assembly.GetName().Version}");
        DebugLog.Info($"Log file: {DebugLog.LogPath}");
        ApplyHarmonyPatches();
        DebugLog.Info("Loaded.");

        // Inert unless LOADORDER_SELFTEST is set (see SelfTest.cs).
        SelfTest.Schedule();
    }

    internal static void ApplyHarmonyPatches()
    {
        if (_harmonyPatched) return;
        _harmonyPatched = true;

        try
        {
            var harmony = new Harmony(ModId);
            harmony.PatchAll();
            DebugLog.Info("Harmony patches applied.");
        }
        catch (Exception ex)
        {
            DebugLog.Error("Harmony patch failed.", ex);
        }
    }
}
