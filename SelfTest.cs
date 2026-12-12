using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Godot;
using HarmonyLib;

namespace LoadOrderManager;

/// <summary>
/// Automated, environment-guarded self-test.
///
/// It is completely inert unless <c>LOADORDER_SELFTEST</c> is set, which makes it safe to
/// ship: the released mod does nothing here on a normal launch. It exists so the mod can be
/// verified end-to-end inside a *headless* game process (no window, no audio, no user input):
///
///   LOADORDER_SELFTEST=rules   only check in-memory sorting, snapshot and preset rules
///   LOADORDER_SELFTEST=panel   build the panel, log the layout verdict, quit
///   LOADORDER_SELFTEST=full    panel + presets migration + per-preset new-mod policy,
///                              optionally applying a preset
///   LOADORDER_SELFTEST_WRITE=1                allow writing settings.save (Apply)
///   LOADORDER_SELFTEST_APPLY=&lt;preset name&gt;  preset to Apply in
///   LOADORDER_SELFTEST_PROBE=&lt;mod id&gt;       mod treated as "the newly subscribed one"
///   LOADORDER_UI_COMPACT / LOADORDER_UI_SIMULATE_H   see LoadOrderPanel
///
/// Invoke with: SlayTheSpire2.exe --headless --quit-after 60000
///
/// Driving note: the heartbeat is a chain of SceneTreeTimers rather than a node _Process or
/// the SceneTree.ProcessFrame signal. Both of those were observed to stop firing partway
/// through the game's startup (the tree gets paused and node processing is suspended), which
/// silently stalled the test. Timers are serviced by the SceneTree itself.
/// </summary>
internal static partial class SelfTest
{
    private const string ModeEnv = "LOADORDER_SELFTEST";
    private const string WriteEnv = "LOADORDER_SELFTEST_WRITE";
    private const string ApplyEnv = "LOADORDER_SELFTEST_APPLY";
    private const string ProbeEnv = "LOADORDER_SELFTEST_PROBE";
    private const string AutoPresetName = "SelfTest";
    private const double TickSeconds = 0.25;

    private static string _mode = string.Empty;
    private static bool _write;
    private static string _applyPreset = string.Empty;
    private static string _probeId = "LomProbe";

    private static bool _scheduled;
    private static bool _ticking;
    private static bool _finished;
    private static LoadOrderPanel? _panel;

    private static int _step;
    private static int _waitTicks;
    private static int _readyTicks;
    private static int _ticks;

    public static void Schedule()
    {
        if (_scheduled) return;

        var mode = ReadEnv(ModeEnv);
        if (string.IsNullOrWhiteSpace(mode)) return; // inert by default

        _mode = mode.Trim().ToLowerInvariant();
        _write = ReadEnv(WriteEnv) == "1";
        _applyPreset = ReadEnv(ApplyEnv)?.Trim() ?? string.Empty;
        var probe = ReadEnv(ProbeEnv);
        if (!string.IsNullOrWhiteSpace(probe)) _probeId = probe.Trim();

        _scheduled = true;

        if (Engine.GetMainLoop() is not SceneTree tree)
        {
            Log("no SceneTree; aborted");
            return;
        }

        Log($"scheduled: mode={_mode}, write={_write}, apply='{_applyPreset}', probe={_probeId}");
        StartTicking(tree);
    }

    private static void StartTicking(SceneTree tree)
    {
        if (_ticking || _finished) return;
        _ticking = true;
        ChainNextTick(tree);
    }

    private static void ChainNextTick(SceneTree tree)
    {
        if (_finished) return;

        var timer = tree.CreateTimer(TickSeconds, processAlways: true);
        timer.Timeout += () =>
        {
            _ticking = false;
            Tick(tree);
        };
    }

    private static void Tick(SceneTree tree)
    {
        try
        {
            _ticks++;

            if (!SaveManagerReady())
            {
                if (++_readyTicks % 40 == 0)
                {
                    Log($"waiting for SaveManager.SettingsSave.ModSettings... ({_readyTicks} ticks)");
                }

                if (_readyTicks > 400)
                {
                    Log("timed out waiting for the save system; aborted");
                    Finish(tree);
                    return;
                }

                StartTicking(tree);
                return;
            }

            if (_waitTicks > 0)
            {
                _waitTicks--;
                StartTicking(tree);
                return;
            }

            Step(tree);
        }
        catch (Exception ex)
        {
            Log($"FAILED: {ex}");
            Finish(tree, 1);
        }
    }

    private static void Finish(SceneTree tree, int exitCode = 0)
    {
        if (_finished) return;
        _finished = true;
        Log("=== self-test end ===");
        Log("quitting");
        tree.Quit(exitCode);
    }

    private static void Step(SceneTree tree)
    {
        switch (_step)
        {
            case 0:
                Log($"=== self-test begin === (sceneTreePaused={tree.Paused})");
                if (_mode == "rules")
                {
                    VerifyRules();
                    Log("PASS: sorting, snapshots and preset policy");
                    Finish(tree);
                    return;
                }
                _panel = new LoadOrderPanel { Name = "LoadOrderManager_SelfTestPanel" };
                tree.Root.AddChild(_panel);
                _panel.OpenPanel();
                Log("panel opened");
                _waitTicks = 2;
                _step = 1;
                StartTicking(tree);
                return;

            case 1:
                _panel!.DebugLogLayoutCheck();
                ReportEntries("initial");
                if (_mode == "panel")
                {
                    ProbeModdingScreenInjection();
                    Finish(tree);
                    return;
                }
                EnsureAutoPreset();
                ReportProfiles("after-ensure");
                SelectPresetByName("Default");
                ReportEntries("Default");
                SelectPresetByName(AutoPresetName);
                ReportEntries(AutoPresetName);
                ProbeModdingScreenInjection();
                _waitTicks = 2;
                _step = 2;
                StartTicking(tree);
                return;

            case 2:
                if (_write && !string.IsNullOrEmpty(_applyPreset))
                {
                    SelectPresetByName(_applyPreset);
                    ReportEntries($"before-apply({_applyPreset})");
                    _panel!.DebugApplyOrder();
                    Log($"applied preset '{_applyPreset}'");
                    _waitTicks = 4;
                    _step = 3;
                    StartTicking(tree);
                    return;
                }

                Log("no Apply requested (set LOADORDER_SELFTEST_WRITE=1 and LOADORDER_SELFTEST_APPLY=<preset>)");
                Finish(tree);
                return;

            case 3:
                _panel!.DebugLogLayoutCheck();
                ReportSavedState();
                ReportEntries($"after-apply({_applyPreset})");
                Finish(tree);
                return;

            default:
                Finish(tree);
                return;
        }
    }

    // Pure checks can also be called from an offline SDK probe without a running Godot instance.
    internal static void VerifyRules()
    {
        static void Check(bool passed, string name)
        {
            if (!passed) throw new InvalidOperationException(name);
        }

        var entries = new List<LoadOrderEntry>
        {
            new("Second", "Frost", 1, true),
            new("First", "Frost", 2, true),
            new("First", "Frost", 1, true),
            new("Ice", "冰霜", 1, true),
            new("Shadow", "暗影", 1, true),
            new("Child", "A", 1, true) { Dependencies = { "First", "First", "Missing" } }
        };
        var initialCulture = CultureInfo.CurrentCulture;
        try
        {
            foreach (var culture in new[] { "en-US", "zh-CN", "tr-TR" })
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
                entries.Reverse();
                entries.Sort(LoadOrderSort.CompareNames);
                Check(entries.Select(e => e.Id).SequenceEqual(new[] { "Child", "First", "First", "Second", "Ice", "Shadow" })
                    && entries[1].Source == 1, "alphabetical order " + culture);
                entries.Reverse();
                Check(LoadOrderSort.SmartSort(entries) == 0, "duplicate or missing dependency");
                Check(entries.Select(e => e.Id).SequenceEqual(new[] { "First", "First", "Child", "Second", "Ice", "Shadow" })
                    && entries[0].Source == 1, "smart order " + culture);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = initialCulture;
        }

        var cycle = new List<LoadOrderEntry>
        {
            new("B", "Same", 1, true) { Dependencies = { "A" } },
            new("A", "Same", 1, true) { Dependencies = { "B" } }
        };
        Check(LoadOrderSort.SmartSort(cycle) == 2 && cycle[0].Id == "A", "cycle fallback");

        var saved = new LoadOrderRuntime.SnapshotEntry[]
        {
            new() { Key = "A" }, new() { Key = "X", IsEnabled = false },
            new() { Key = "B" }, new() { Key = "Y", IsEnabled = false }
        };
        var enabled = new Dictionary<string, bool>
        {
            ["A"] = true, ["B"] = true, ["X"] = false, ["Y"] = false, ["New"] = true
        };
        var changes = LoadOrderRuntime.CompareSnapshot(saved, new[] { "A", "New", "B", "Y", "X" }, enabled);
        Check(changes.Count == 0, "new or disabled mods must not change load order");
        enabled["X"] = true;
        changes = LoadOrderRuntime.CompareSnapshot(saved, new[] { "X", "A", "B", "Y" }, enabled);
        Check(changes.Single() == new LoadOrderRuntime.SnapshotChange("warning_enabled_changed", "X"), "toggle only");
        enabled.Remove("Y");
        changes = LoadOrderRuntime.CompareSnapshot(saved, new[] { "X", "B", "A" }, enabled);
        Check(changes.Count == 3 && changes.Contains(new("warning_order_changed", "A", "B"))
            && changes.Contains(new("warning_missing", "Y")), "changed order and missing mod");

        var preset = new ModPreset { AutoEnableNewMods = false, KnownMods = { "A" } };
        Check(ModPresetStore.ApplyPreset(preset, cycle) == 1 && !cycle[1].IsEnabled && cycle[1].IsNew,
            "custom preset defaults");
        cycle[1].IsEnabled = true;
        cycle[1].IsNew = false;
        ModPresetStore.ApplyNewModPolicy(preset, cycle, onlyMarkedNew: true);
        Check(cycle[1].IsEnabled && !preset.KnownMods.Contains("B"), "manual override in preview");
    }

    // ── Reporting ────────────────────────────────────────

    /// <summary>
    /// Exercises the most version-fragile part of the mod: the Harmony postfix on the game's
    /// Modding screen _Ready, which injects the "Load Order" button. Instantiating the real
    /// screen is the only way to prove the patch still binds on this game version.
    /// </summary>
    private static void ProbeModdingScreenInjection()
    {
        try
        {
            var screenType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Nodes.Screens.ModdingScreen.NModdingScreen");
            if (screenType == null)
            {
                Log("injection: NModdingScreen type NOT FOUND (patch cannot bind)");
                return;
            }

            var create = AccessTools.Method(screenType, "Create");
            if (create == null)
            {
                Log("injection: NModdingScreen.Create() NOT FOUND");
                return;
            }

            if (create.Invoke(null, null) is not Node screen)
            {
                Log("injection: Create() returned null (scene load failed - expected in some headless runs)");
                return;
            }

            ((SceneTree)Engine.GetMainLoop()).Root.AddChild(screen);
            var button = screen.FindChild("LoadOrderManager_OpenButton", true, false);
            var panel = screen.FindChild("LoadOrderManager_Panel", true, false);
            Log($"injection: modding screen ready, open button present = {button != null}, panel present = {panel != null}");
            screen.QueueFree();
        }
        catch (Exception ex)
        {
            Log($"injection: FAILED {ex.GetType().Name}: {ex.Message}");
        }
    }

    private static void ReportEntries(string stage)
    {
        var entries = _panel?.DebugEntries;
        if (entries == null)
        {
            Log($"{stage}: no entries");
            return;
        }

        var profile = _panel!.SelectedProfile;
        Log($"{stage}: preset='{profile.Name}' autoEnableNewMods={profile.AutoEnableNewMods} " +
            $"known={profile.KnownMods.Count} disabled={profile.DisabledMods.Count} entries={entries.Count}");

        var probe = entries.FirstOrDefault(e =>
            string.Equals(e.Id, _probeId, StringComparison.OrdinalIgnoreCase));
        if (probe == null)
        {
            Log($"{stage}: {_probeId} NOT in list");
            return;
        }

        Log($"{stage}: {_probeId} known={profile.KnownMods.Contains(probe.Id)} " +
            $"enabled={probe.IsEnabled} isNew={probe.IsNew}");
    }

    private static void ReportProfiles(string stage)
    {
        var data = ModPresetStore.Load();
        for (var i = 0; i < data.Profiles.Count; i++)
        {
            var p = data.Profiles[i];
            Log($"{stage}: profile[{i}] '{p.Name}' autoEnableNewMods={p.AutoEnableNewMods} " +
                $"known={p.KnownMods.Count} disabled={p.DisabledMods.Count}" +
                (i == data.CurrentProfileIndex ? "  <- current" : string.Empty));
        }
    }

    /// <summary>What settings.save actually holds for us and for the probe.</summary>
    private static void ReportSavedState()
    {
        try
        {
            var (entries, error) = ReadSavedModList();
            if (error != null)
            {
                Log($"saved: unable to read ({error})");
                return;
            }

            foreach (var item in entries.Where(e =>
                         e.Id == LoadOrderManagerMod.ModId ||
                         string.Equals(e.Id, _probeId, StringComparison.OrdinalIgnoreCase)))
            {
                Log($"saved: {item.Id} source={item.Source} is_enabled={item.IsEnabled}");
            }
        }
        catch (Exception ex)
        {
            Log($"saved: read failed: {ex.Message}");
        }
    }

    private static (List<SavedEntry> Entries, string? Error) ReadSavedModList()
    {
        var result = new List<SavedEntry>();

        var saveManagerType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Saves.SaveManager");
        var saveManager = AccessTools.Property(saveManagerType, "Instance")?.GetValue(null);
        var settingsSave = GetMember(saveManager, "SettingsSave");
        var modSettings = GetMember(settingsSave, "ModSettings");
        var modList = GetMember(modSettings, "ModList");
        if (modList is not System.Collections.IEnumerable items) return (result, "ModList unavailable");

        foreach (var item in items)
        {
            var id = GetMember(item, "Id")?.ToString();
            if (string.IsNullOrWhiteSpace(id)) continue;
            result.Add(new SavedEntry(
                id!,
                GetMember(item, "Source")?.ToString() ?? "?",
                GetMember(item, "IsEnabled") is bool enabled && enabled));
        }

        return (result, null);
    }

    private sealed record SavedEntry(string Id, string Source, bool IsEnabled);

    // ── Helpers ──────────────────────────────────────────

    private static void EnsureAutoPreset()
    {
        var data = ModPresetStore.Load();
        if (data.Profiles.Any(p => string.Equals(p.Name, AutoPresetName, StringComparison.Ordinal)))
        {
            Log($"preset '{AutoPresetName}' already exists");
            return;
        }

        _panel!.DebugCreatePreset(AutoPresetName);
        Log($"created preset '{AutoPresetName}' (autoEnableNewMods=false expected)");
    }

    private static void SelectPresetByName(string name)
    {
        var data = ModPresetStore.Load();
        var index = data.Profiles.FindIndex(p => string.Equals(p.Name, name, StringComparison.Ordinal));
        if (index < 0)
        {
            Log($"preset '{name}' not found; skipping switch");
            return;
        }

        _panel!.DebugSelectPreset(index);
    }

    private static bool SaveManagerReady()
    {
        var saveManagerType = AccessTools.TypeByName("MegaCrit.Sts2.Core.Saves.SaveManager");
        var saveManager = AccessTools.Property(saveManagerType, "Instance")?.GetValue(null);
        if (saveManager == null) return false;

        var settingsSave = GetMember(saveManager, "SettingsSave");
        if (settingsSave == null) return false;

        return GetMember(settingsSave, "ModSettings") != null;
    }

    private static object? GetMember(object? obj, string name)
    {
        if (obj == null) return null;
        var type = obj.GetType();
        var prop = AccessTools.Property(type, name);
        if (prop != null) return prop.GetValue(obj);
        return AccessTools.Field(type, name)?.GetValue(obj);
    }

    private static string? ReadEnv(string name)
    {
        try
        {
            return System.Environment.GetEnvironmentVariable(name);
        }
        catch
        {
            return null;
        }
    }

    private static void Log(string message) => DebugLog.Info($"[SelfTest] {message}");
}
