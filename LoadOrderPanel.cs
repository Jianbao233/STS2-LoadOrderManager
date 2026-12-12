using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Godot;

namespace LoadOrderManager;

public partial class LoadOrderPanel : Control
{
    private const string ClipboardFormatV1 = "load_order_manager_v1";
    private const string ClipboardFormatV2 = "load_order_manager_v2";
    private static readonly Regex TokenSplitRegex = new(
        @"[\r\n,;|\t]+",
        RegexOptions.Compiled);

    // ── Layout ────────────────────────────────────────────
    private const float DesignMaxWidth = 940f;
    private const float DesignMaxListHeight = 410f;
    private const float MinListHeight = 120f;
    private const float RootSeparation = 8f;

    /// <summary>Forces the compact layout (used to reproduce small/mobile canvases on desktop).</summary>
    private static readonly bool ForceCompact = ReadBoolEnv("LOADORDER_UI_COMPACT");

    /// <summary>Optional simulated logical canvas, e.g. LOADORDER_UI_SIMULATE_H=654.</summary>
    private static readonly Vector2? SimulatedViewport = ReadSimulatedViewport();

    private sealed class ClipboardPayload
    {
        public string format { get; set; } = ClipboardFormatV2;
        public string exported_at_utc { get; set; } = string.Empty;
        public List<ClipboardEntry> entries { get; set; } = new();
        public PresetExportData? presets { get; set; }
    }

    private sealed class PresetExportData
    {
        public string current_preset { get; set; } = string.Empty;
        public List<PresetExportEntry> profiles { get; set; } = new();
    }

    private sealed class PresetExportEntry
    {
        public string name { get; set; } = string.Empty;
        public List<string> disabled_mods { get; set; } = new();
        public bool auto_enable_new_mods { get; set; }
        public List<string> known_mods { get; set; } = new();
    }

    private sealed class ClipboardEntry
    {
        public string key { get; set; } = string.Empty;
        public string id { get; set; } = string.Empty;
        public int? source { get; set; }
        public bool? is_enabled { get; set; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? enabled { get; set; }

        public bool? ResolveEnabled()
        {
            if (is_enabled.HasValue) return is_enabled.Value;
            if (enabled.HasValue) return enabled.Value;
            return null;
        }
    }

    private readonly List<LoadOrderEntry> _entries = new();
    private bool _uiBuilt;

    private ItemList _list = null!;
    private PanelContainer _dialog = null!;
    private MarginContainer _margin = null!;
    private VBoxContainer _root = null!;
    private Label _title = null!;
    private Label _subtitle = null!;
    private Label _statusLabel = null!;
    private Label _warningLabel = null!;
    private HFlowContainer _presetBar = null!;
    private HBoxContainer _footer = null!;
    private ScrollContainer _sideScroll = null!;
    private VBoxContainer _side = null!;
    private OptionButton _presetDropdown = null!;
    private CheckBox _newModPolicyCheck = null!;
    private bool _suppressPresetEvent;
    private ModPreset? _preview;
    internal ModPreset SelectedProfile => _preview ?? ModPresetStore.CurrentProfile;

    private Vector2 _layoutViewport = new(1920f, 1080f);
    private bool _layoutCheckHooked;
    private int _layoutCheckFramesPending;
    private int _layoutStepsRemaining;

    public override void _Ready()
    {
        BuildUiIfNeeded();
        Visible = false;

        var viewport = GetViewport();
        if (viewport != null)
        {
            viewport.SizeChanged += LayoutForViewport;
        }
    }

    public override void _Input(InputEvent @event)
    {
        if (!Visible) return;
        if (@event is not InputEventKey keyEvent) return;
        if (!keyEvent.Pressed || keyEvent.Echo) return;
        if (keyEvent.Keycode != Key.Escape) return;

        Visible = false;
        GetViewport().SetInputAsHandled();
    }

    public void OpenPanel()
    {
        BuildUiIfNeeded();
        Visible = true;
        DebugLog.Info("OpenPanel called.");
        LoadOrderRuntime.LogDiagnosticsOnce();
        LayoutForViewport();
        RefreshFromRuntime();
    }

    private void BuildUiIfNeeded()
    {
        if (_uiBuilt) return;
        _uiBuilt = true;

        AnchorLeft = 0f;
        AnchorTop = 0f;
        AnchorRight = 1f;
        AnchorBottom = 1f;
        OffsetLeft = 0f;
        OffsetTop = 0f;
        OffsetRight = 0f;
        OffsetBottom = 0f;
        MouseFilter = MouseFilterEnum.Stop;
        ZIndex = 100;

        var backdrop = new ColorRect
        {
            Color = new Color(0f, 0f, 0f, 0.62f),
            MouseFilter = MouseFilterEnum.Stop
        };
        backdrop.AnchorLeft = 0f;
        backdrop.AnchorTop = 0f;
        backdrop.AnchorRight = 1f;
        backdrop.AnchorBottom = 1f;
        AddChild(backdrop);

        // Anchored to the top edge (not centred) and sized by LayoutForViewport(), so the
        // footer can never be pushed off-screen when the logical canvas shrinks (mobile UI
        // scaling) or the warning label appears.
        _dialog = new PanelContainer
        {
            MouseFilter = MouseFilterEnum.Stop
        };
        backdrop.AddChild(_dialog);

        _margin = new MarginContainer();
        _margin.AddThemeConstantOverride("margin_left", 14);
        _margin.AddThemeConstantOverride("margin_top", 12);
        _margin.AddThemeConstantOverride("margin_right", 14);
        _margin.AddThemeConstantOverride("margin_bottom", 12);
        _dialog.AddChild(_margin);

        _root = new VBoxContainer();
        _root.AddThemeConstantOverride("separation", (int)RootSeparation);
        _margin.AddChild(_root);

        _title = new Label
        {
            Text = I18n.T("title"),
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _title.AddThemeFontSizeOverride("font_size", 22);
        _root.AddChild(_title);

        _subtitle = new Label
        {
            Text = I18n.T("subtitle"),
            HorizontalAlignment = HorizontalAlignment.Center,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _root.AddChild(_subtitle);

        _warningLabel = new Label
        {
            Visible = false,
            Text = string.Empty,
            Modulate = new Color(1f, 0.77f, 0.3f),
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            HorizontalAlignment = HorizontalAlignment.Center,
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            // Cap the height so the layout budget stays predictable; full text in the tooltip.
            MaxLinesVisible = 2,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        _root.AddChild(_warningLabel);

        // ── Preset bar ────────────────────────────────────
        _presetBar = new HFlowContainer();
        _presetBar.AddThemeConstantOverride("h_separation", 6);
        _presetBar.AddThemeConstantOverride("v_separation", 4);
        _root.AddChild(_presetBar);

        var presetLabel = new Label
        {
            Text = I18n.T("preset_label"),
            VerticalAlignment = VerticalAlignment.Center
        };
        _presetBar.AddChild(presetLabel);

        _presetDropdown = new OptionButton();
        _presetDropdown.ItemSelected += OnPresetSelected;
        _presetDropdown.CustomMinimumSize = new Vector2(200, 0);
        _presetBar.AddChild(_presetDropdown);

        _presetBar.AddChild(MakeButton(I18n.T("btn_preset_new"), CreatePresetFromCurrent));
        _presetBar.AddChild(MakeButton(I18n.T("btn_preset_rename"), RenameCurrentPreset));
        _presetBar.AddChild(MakeButton(I18n.T("btn_preset_delete"), DeleteCurrentPreset));

        _newModPolicyCheck = new CheckBox
        {
            Text = I18n.T("policy_auto_enable"),
            TooltipText = I18n.T("policy_auto_enable_tooltip"),
            ButtonPressed = true
        };
        _newModPolicyCheck.Toggled += OnNewModPolicyToggled;
        _presetBar.AddChild(_newModPolicyCheck);

        var body = new HBoxContainer();
        body.SizeFlagsVertical = SizeFlags.ExpandFill;
        body.AddThemeConstantOverride("separation", 10);
        _root.AddChild(body);

        _list = new ItemList
        {
            SelectMode = ItemList.SelectModeEnum.Single,
            AllowReselect = true
        };
        _list.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _list.SizeFlagsVertical = SizeFlags.ExpandFill;
        body.AddChild(_list);

        // The action column scrolls on its own: on a short canvas it would otherwise
        // force the whole dialog taller than the viewport.
        _sideScroll = new ScrollContainer
        {
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
            VerticalScrollMode = ScrollContainer.ScrollMode.Auto,
            SizeFlagsVertical = SizeFlags.ExpandFill
        };
        body.AddChild(_sideScroll);

        _side = new VBoxContainer();
        _side.AddThemeConstantOverride("separation", 6);
        _side.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        _sideScroll.AddChild(_side);

        _side.AddChild(MakeButton(I18n.T("btn_move_up"), () => MoveSelected(-1)));
        _side.AddChild(MakeButton(I18n.T("btn_move_down"), () => MoveSelected(1)));
        _side.AddChild(MakeButton(I18n.T("btn_move_top"), MoveToTop));
        _side.AddChild(MakeButton(I18n.T("btn_move_bottom"), MoveToBottom));
        _side.AddChild(MakeButton(I18n.T("btn_sort_alpha"), SortByAlphabet));
        _side.AddChild(MakeButton(I18n.T("btn_sort_smart"), SmartSort));
        _side.AddChild(MakeButton(I18n.T("btn_toggle_enable"), ToggleSelectedEnabled));
        _side.AddChild(MakeButton(I18n.T("btn_reload"), RefreshFromRuntime));
        _side.AddChild(MakeButton(I18n.T("btn_export_clipboard"), ExportToClipboard));
        _side.AddChild(MakeButton(I18n.T("btn_import_clipboard"), ImportFromClipboard));

        _footer = new HBoxContainer();
        _footer.AddThemeConstantOverride("separation", 8);
        _root.AddChild(_footer);

        _footer.AddChild(MakeButton(I18n.T("btn_apply"), ApplyOrder));
        _footer.AddChild(MakeButton(I18n.T("btn_close"), () => Visible = false));

        _statusLabel = new Label
        {
            Text = I18n.T("status_ready"),
            SizeFlagsHorizontal = SizeFlags.ExpandFill,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        };
        _statusLabel.HorizontalAlignment = HorizontalAlignment.Right;
        _footer.AddChild(_statusLabel);

        LayoutForViewport();
    }

    private Button MakeButton(string text, Action onPressed)
    {
        var button = new Button
        {
            Text = text,
            FocusMode = FocusModeEnum.All
        };
        button.Pressed += onPressed;
        return button;
    }

    // ── Viewport adaptive layout ──────────────────────────

    /// <summary>
    /// Sizes the dialog against the *current* logical canvas and pins the footer inside it.
    ///
    /// Godot grows a Control to at least its combined minimum size while keeping the
    /// position derived from anchors + offsets, so a fixed-size, centre-anchored dialog only
    /// ever grows downwards - which is exactly how the Apply/Close buttons ended up below
    /// the screen edge on mobile ("mobile UI + 110% zoom"). Now the dialog is anchored to
    /// the top, its height is clamped to the viewport, and the list's minimum height is
    /// reduced to whatever is actually left over.
    /// </summary>
    private void LayoutForViewport()
    {
        if (!_uiBuilt || _dialog == null) return;

        var viewport = SimulatedViewport ?? GetViewportRect().Size;
        _layoutViewport = viewport;

        var compact = ForceCompact || viewport.Y < 720f || viewport.X < 1100f;

        var marginX = compact ? 12f : 24f;
        var marginTop = compact ? 12f : 48f;
        var marginBottom = compact ? 12f : 48f;

        var width = Mathf.Clamp(viewport.X - marginX * 2f, 640f, DesignMaxWidth);
        var height = Mathf.Max(viewport.Y - marginTop - marginBottom, 260f);

        _dialog.AnchorLeft = 0.5f;
        _dialog.AnchorRight = 0.5f;
        _dialog.AnchorTop = 0f;
        _dialog.AnchorBottom = 0f;
        _dialog.OffsetLeft = -width / 2f;
        _dialog.OffsetRight = width / 2f;
        _dialog.OffsetTop = marginTop;
        _dialog.OffsetBottom = marginTop + height;

        _subtitle.Visible = !compact;

        var sideWidth = compact ? 150f : 180f;
        var listMinHeight = Mathf.Clamp(height - FixedChromeMinHeight(), MinListHeight, DesignMaxListHeight);

        _list.CustomMinimumSize = new Vector2(Mathf.Max(width - sideWidth - 40f, 320f), listMinHeight);
        _sideScroll.CustomMinimumSize = new Vector2(sideWidth, Mathf.Min(300f, listMinHeight));

        DebugLog.Info(
            $"UI layout: viewport={viewport.X:0}x{viewport.Y:0}, compact={compact}, dialog={width:0}x{height:0}, top={marginTop:0}, listMinHeight={listMinHeight:0}");

        ScheduleLayoutVerification();
    }

    private void ScheduleLayoutVerification()
    {
        _layoutStepsRemaining = 2;
        _layoutCheckFramesPending = 2;

        var tree = GetTree();
        if (tree == null || _layoutCheckHooked) return;
        _layoutCheckHooked = true;
        // Verify on a later frame (containers resolve their sizes during idle), via a signal
        // rather than CallDeferred: C# methods are not always reachable by name.
        tree.ProcessFrame += OnProcessFrame;
    }

    private void OnProcessFrame()
    {
        if (_layoutStepsRemaining <= 0) return;
        if (_layoutCheckFramesPending > 0)
        {
            _layoutCheckFramesPending--;
            return;
        }

        if (_layoutStepsRemaining == 2)
        {
            _layoutStepsRemaining = 1;
            CorrectLayoutOverflow();
            _layoutCheckFramesPending = 2;
            return;
        }

        _layoutStepsRemaining = 0;
        LogLayoutCheck();
    }

    /// <summary>
    /// Self-heal: autowrap labels report a wrapped height for their *current* width, which is
    /// meaningless before the dialog has been sized (it can be one line per word). If that
    /// pessimistic first pass left the panel taller than its box, give the difference back to
    /// the list - that keeps the footer inside the canvas no matter how the estimate was off.
    /// </summary>
    private void CorrectLayoutOverflow()
    {
        if (_dialog == null || _list == null) return;

        var boxHeight = _dialog.OffsetBottom - _dialog.OffsetTop;
        var overflow = _dialog.Size.Y - boxHeight;
        if (overflow <= 1f) return;

        var current = _list.CustomMinimumSize.Y;
        var corrected = Mathf.Max(MinListHeight, current - overflow);
        if (Mathf.Abs(corrected - current) < 0.5f) return;

        _list.CustomMinimumSize = new Vector2(_list.CustomMinimumSize.X, corrected);
        DebugLog.Info(
            $"UI layout correction: panel exceeded its box by {overflow:0}px, list minimum {current:0} -> {corrected:0}");
    }

    /// <summary>Height taken by everything except the list, so the list can absorb the rest.</summary>
    private float FixedChromeMinHeight()
    {
        var sum = 0f;
        var visible = 0;

        void Add(Control control, float cap)
        {
            if (!control.Visible) return;
            sum += BoundedMinHeight(control, cap);
            visible++;
        }

        Add(_title, 44f);
        Add(_subtitle, 70f);
        Add(_warningLabel, 56f);
        Add(_presetBar, 220f);
        Add(_footer, 80f);

        visible++; // the body itself always participates in the separation count
        if (visible > 1) sum += RootSeparation * (visible - 1);
        sum += 24f; // MarginContainer top + bottom

        return sum + 8f; // slack for rounding / hover style changes
    }

    /// <summary>
    /// Minimum height of one chrome element, capped. The cap matters because autowrap labels
    /// report the height they would need at their *current* width, which before the first
    /// layout pass is ~0 and yields absurd values (one line per word).
    /// </summary>
    private static float BoundedMinHeight(Control control, float cap)
    {
        var height = control.GetCombinedMinimumSize().Y;
        if (float.IsNaN(height) || height <= 0f) return cap;
        return Mathf.Min(height, cap);
    }

    /// <summary>
    /// Deferred verification: logs the realised geometry and whether the footer is fully
    /// inside the canvas. This is the machine-checkable acceptance evidence for the
    /// mobile-layout fix (run with LOADORDER_UI_SIMULATE_H / LOADORDER_UI_COMPACT).
    /// </summary>
    private void LogLayoutCheck()
    {
        if (!IsInsideTree() || _dialog == null || _footer == null) return;

        var viewport = _layoutViewport;
        var footerEnd = _footer.GlobalPosition.Y + _footer.Size.Y;
        var dialogEnd = _dialog.Position.Y + _dialog.Size.Y;
        var footerInside = footerEnd <= viewport.Y + 0.5f && _footer.GlobalPosition.Y >= -0.5f;
        var dialogInside = dialogEnd <= viewport.Y + 0.5f;

        DebugLog.Info(
            $"UI layout check: dialogPos=({_dialog.Position.X:0},{_dialog.Position.Y:0}) dialogSize={_dialog.Size.X:0}x{_dialog.Size.Y:0}, " +
            $"footerEndY={footerEnd:0}, viewport={viewport.X:0}x{viewport.Y:0}, footerInside={footerInside}, dialogInside={dialogInside}" +
            (footerInside && dialogInside ? string.Empty : "  <-- LAYOUT OVERFLOW"));
    }

    private static bool ReadBoolEnv(string name)
    {
        try
        {
            var value = System.Environment.GetEnvironmentVariable(name);
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static Vector2? ReadSimulatedViewport()
    {
        try
        {
            var rawHeight = System.Environment.GetEnvironmentVariable("LOADORDER_UI_SIMULATE_H");
            if (string.IsNullOrWhiteSpace(rawHeight)) return null;
            if (!float.TryParse(rawHeight, NumberStyles.Float, CultureInfo.InvariantCulture, out var height)) return null;
            if (height <= 0f) return null;

            var width = 1163f;
            var rawWidth = System.Environment.GetEnvironmentVariable("LOADORDER_UI_SIMULATE_W");
            if (!string.IsNullOrWhiteSpace(rawWidth) &&
                float.TryParse(rawWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedWidth) &&
                parsedWidth > 0f)
            {
                width = parsedWidth;
            }

            return new Vector2(width, height);
        }
        catch
        {
            return null;
        }
    }

    // ── Data refresh ──────────────────────────────────────

    private void RefreshFromRuntime()
    {
        if (!LoadOrderRuntime.TryGetOrderedEntries(out var entries, out var error))
        {
            _entries.Clear();
            RefreshListOnly();
            SetStatus(I18n.Tf("status_load_failed", error));
            DebugLog.Error($"Refresh failed: {error}");
            RefreshOverwriteWarning();
            return;
        }

        _entries.Clear();
        _entries.AddRange(entries);

        // Presets written by v0.3.0 and older only know DisabledMods; upgrade them before
        // the new-mod policy runs so nothing the user already has changes state.
        ModPresetStore.MigrateIfNeeded(_entries);
        _preview = null;

        // Only mods this preset has never seen are governed by the policy; everything else
        // keeps the state read from settings.save (so manual toggles in the official screen
        // stay visible). Not persisted here - only Apply does that.
        var newModCount = ModPresetStore.ApplyNewModPolicy(SelectedProfile, _entries);

        RefreshListOnly();
        RefreshPresetDropdown();
        RefreshPolicyCheckbox();

        if (_entries.Count > 0)
        {
            _list.Select(0);
        }

        SetStatus(newModCount > 0
            ? I18n.Tf("status_new_mods_seen", newModCount)
            : I18n.Tf("status_loaded", _entries.Count));

        DebugLog.Info($"Loaded {_entries.Count} mods into panel. newMods={newModCount}");
        RefreshOverwriteWarning();
    }

    private void RefreshOverwriteWarning()
    {
        if (LoadOrderRuntime.TryBuildOverwriteWarning(out var warningText) &&
            !string.IsNullOrWhiteSpace(warningText))
        {
            _warningLabel.Text = warningText;
            _warningLabel.TooltipText = warningText;
            _warningLabel.Visible = true;
        }
        else
        {
            _warningLabel.Text = string.Empty;
            _warningLabel.TooltipText = string.Empty;
            _warningLabel.Visible = false;
        }

        // Visibility changes the height budget, so re-run the layout.
        LayoutForViewport();
    }

    private void RefreshListOnly()
    {
        _list.Clear();

        for (var i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            var mark = e.IsEnabled ? "  ✓" : "  ✗";
            var tag = e.IsNew ? $"  · {I18n.T("tag_new")}" : string.Empty;
            var text = $"{i + 1:00}. [{e.SourceText}] {e.Name} ({e.Id}){mark}{tag}";
            _list.AddItem(text);

            if (!e.IsEnabled)
            {
                _list.SetItemCustomFgColor(i, new Color(0.55f, 0.55f, 0.55f));
            }
        }
    }

    private int GetSelectedIndex()
    {
        var selected = _list.GetSelectedItems();
        return selected.Length == 0 ? -1 : selected[0];
    }

    private void MoveSelected(int delta)
    {
        var selected = GetSelectedIndex();
        if (selected < 0) return;

        var target = selected + delta;
        if (target < 0 || target >= _entries.Count) return;

        (_entries[selected], _entries[target]) = (_entries[target], _entries[selected]);
        RefreshListOnly();
        _list.Select(target);
        SetStatus(I18n.Tf("status_moved_pos", target + 1));
    }

    private void MoveToTop()
    {
        var selected = GetSelectedIndex();
        if (selected <= 0) return;

        var entry = _entries[selected];
        _entries.RemoveAt(selected);
        _entries.Insert(0, entry);
        RefreshListOnly();
        _list.Select(0);
        SetStatus(I18n.T("status_moved_top"));
    }

    private void MoveToBottom()
    {
        var selected = GetSelectedIndex();
        if (selected < 0 || selected >= _entries.Count - 1) return;

        var entry = _entries[selected];
        _entries.RemoveAt(selected);
        _entries.Add(entry);
        RefreshListOnly();
        _list.Select(_entries.Count - 1);
        SetStatus(I18n.T("status_moved_bottom"));
    }

    private void SortByAlphabet()
    {
        if (_entries.Count < 2)
        {
            SetStatus(I18n.T("status_nothing_to_sort"));
            return;
        }

        var selected = GetSelectedIndex();
        var selectedKey = selected >= 0 && selected < _entries.Count
            ? _entries[selected].Key
            : null;

        _entries.Sort(LoadOrderSort.CompareNames);
        RefreshAfterSort(selectedKey);
        SetStatus(I18n.T("status_sorted_alpha"));
        DebugLog.Info($"Manual alphabetical sort completed. entries={_entries.Count}");
    }

    private void RefreshAfterSort(string? selectedKey)
    {
        RefreshListOnly();
        if (selectedKey == null) return;
        var index = _entries.FindIndex(e => string.Equals(e.Key, selectedKey, StringComparison.Ordinal));
        if (index >= 0) _list.Select(index);
    }

    private void SmartSort()
    {
        if (_entries.Count < 2)
        {
            SetStatus(I18n.T("status_nothing_to_sort"));
            return;
        }

        var selected = GetSelectedIndex();
        var selectedKey = selected >= 0 && selected < _entries.Count
            ? _entries[selected].Key
            : null;

        var circularCount = LoadOrderSort.SmartSort(_entries);
        RefreshAfterSort(selectedKey);
        SetStatus(circularCount > 0
            ? I18n.Tf("status_sorted_smart_circular", circularCount)
            : I18n.T("status_sorted_smart"));
        DebugLog.Info(
            $"Smart sort completed. entries={_entries.Count}, circular={circularCount}");
    }

    // ── Enable / Disable toggle ──────────────────────────

    private void ToggleSelectedEnabled()
    {
        var selected = GetSelectedIndex();
        if (selected < 0) return;

        var entry = _entries[selected];
        entry.IsEnabled = !entry.IsEnabled;
        // A manual decision wins over the preset's new-mod policy.
        entry.IsNew = false;
        RefreshListOnly();
        _list.Select(selected);

        var state = entry.IsEnabled ? "ON" : "OFF";
        SetStatus(I18n.Tf("status_toggled", entry.Name, state));
        DebugLog.Info($"Toggled {entry.Id} to {entry.IsEnabled}.");
    }

    // ── Preset management ─────────────────────────────────

    private void RefreshPresetDropdown()
    {
        if (_presetDropdown == null) return;

        _suppressPresetEvent = true;
        var data = ModPresetStore.Load();
        _presetDropdown.Clear();
        for (var i = 0; i < data.Profiles.Count; i++)
        {
            _presetDropdown.AddItem(data.Profiles[i].Name, i);
        }
        _presetDropdown.Select(data.Profiles.IndexOf(SelectedProfile));
        _suppressPresetEvent = false;
    }

    private void RefreshPolicyCheckbox()
    {
        if (_newModPolicyCheck == null) return;

        var preset = SelectedProfile;
        _newModPolicyCheck.SetPressedNoSignal(preset.AutoEnableNewMods);
        _newModPolicyCheck.TooltipText = I18n.T("policy_auto_enable_tooltip");
    }

    private void OnNewModPolicyToggled(bool pressed)
    {
        var preset = SelectedProfile;
        if (!ModPresetStore.SetAutoEnableNewMods(preset, pressed))
        {
            RefreshPolicyCheckbox();
            SetStatus(I18n.Tf("status_save_failed", "presets.json"));
            return;
        }

        var newModCount = ModPresetStore.ApplyNewModPolicy(preset, _entries, onlyMarkedNew: true);
        RefreshListOnly();
        SetStatus(I18n.Tf("status_policy_changed", preset.Name, I18n.T(pressed ? "policy_on" : "policy_off")));
        DebugLog.Info(
            $"Preset '{preset.Name}' AutoEnableNewMods={pressed}; newMods={newModCount}");
    }

    private void OnPresetSelected(long index)
    {
        if (_suppressPresetEvent) return;
        if (index < 0 || index >= ModPresetStore.Load().Profiles.Count) return;

        _preview = ModPresetStore.Load().Profiles[(int)index];
        var preset = SelectedProfile;
        var newModCount = ModPresetStore.ApplyPreset(preset, _entries);
        RefreshListOnly();
        RefreshPolicyCheckbox();
        SetStatus(newModCount > 0
            ? I18n.Tf("status_new_mods_seen", newModCount)
            : I18n.Tf("status_preset_applied", preset.Name));
        DebugLog.Info(
            $"Preset switched to '{preset.Name}'. autoEnableNewMods={preset.AutoEnableNewMods}, newMods={newModCount}");
    }

    private void CreatePresetFromCurrent()
    {
        var data = ModPresetStore.Load();
        var name = "Profile " + (data.Profiles.Count + 1);
        CreatePresetFromCurrent(name);
    }

    private void CreatePresetFromCurrent(string name)
    {
        var created = ModPresetStore.CreatePreset(name, _entries);
        if (created == null)
        {
            SetStatus(I18n.Tf("status_save_failed", "presets.json"));
            return;
        }
        _preview = created;
        ClearNewMarkers();
        RefreshPresetDropdown();
        RefreshPolicyCheckbox();
        SetStatus(I18n.Tf("status_preset_created", name));
        DebugLog.Info($"Created preset '{name}'.");
    }

    private void RenameCurrentPreset()
    {
        var dialog = new ConfirmationDialog
        {
            Title = I18n.T("preset_rename_title"),
            DialogText = I18n.T("preset_rename_prompt")
        };

        var lineEdit = new LineEdit { Text = SelectedProfile.Name };
        dialog.AddChild(lineEdit);
        dialog.RegisterTextEnter(lineEdit);

        dialog.Confirmed += () =>
        {
            var newName = lineEdit.Text;
            if (ModPresetStore.RenamePreset(SelectedProfile, newName))
            {
                RefreshPresetDropdown();
                RefreshPolicyCheckbox();
                SetStatus(I18n.Tf("status_preset_renamed", newName.Trim()));
                DebugLog.Info($"Preset renamed to '{newName.Trim()}'.");
            }
        };

        AddChild(dialog);
        dialog.PopupCentered();
    }

    private void DeleteCurrentPreset()
    {
        var data = ModPresetStore.Load();
        if (data.Profiles.Count <= 1)
        {
            SetStatus(I18n.T("status_preset_cannot_delete_last"));
            return;
        }

        var target = SelectedProfile;
        var presetName = target.Name;
        var dialog = new ConfirmationDialog
        {
            Title = I18n.T("preset_delete_title"),
            DialogText = I18n.Tf("preset_delete_prompt", presetName)
        };

        dialog.Confirmed += () =>
        {
            if (ModPresetStore.DeletePreset(target))
            {
                _preview = null;
                ModPresetStore.ApplyPreset(SelectedProfile, _entries);
                RefreshListOnly();
                RefreshPresetDropdown();
                RefreshPolicyCheckbox();
                SetStatus(I18n.Tf("status_preset_deleted", presetName));
                DebugLog.Info($"Preset '{presetName}' deleted.");
            }
            else
            {
                SetStatus(I18n.Tf("status_save_failed", "presets.json"));
            }
        };

        AddChild(dialog);
        dialog.PopupCentered();
    }

    private void ExportToClipboard()
    {
        if (_entries.Count == 0)
        {
            SetStatus(I18n.T("status_nothing_to_export"));
            return;
        }

        try
        {
            var presetData = ModPresetStore.Load();
            var presetExport = new PresetExportData
            {
                current_preset = SelectedProfile.Name,
                profiles = presetData.Profiles.Select(p => new PresetExportEntry
                {
                    name = p.Name,
                    disabled_mods = p.DisabledMods.ToList(),
                    auto_enable_new_mods = p.AutoEnableNewMods,
                    known_mods = p.KnownMods.ToList()
                }).ToList()
            };

            var payload = new ClipboardPayload
            {
                exported_at_utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                entries = _entries.Select(e => new ClipboardEntry
                {
                    key = e.Key,
                    id = e.Id,
                    source = e.Source,
                    is_enabled = e.IsEnabled
                }).ToList(),
                presets = presetExport
            };

            var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
            DisplayServer.ClipboardSet(json);

            SetStatus(I18n.Tf("status_exported_clipboard", payload.entries.Count));
            DebugLog.Info($"Exported load-order config to clipboard. entries={payload.entries.Count}");
        }
        catch (Exception ex)
        {
            SetStatus(I18n.Tf("status_export_failed", ex.Message));
            DebugLog.Error("ExportToClipboard failed.", ex);
        }
    }

    private void ImportFromClipboard()
    {
        try
        {
            var raw = DisplayServer.ClipboardGet();
            if (string.IsNullOrWhiteSpace(raw))
            {
                SetStatus(I18n.T("status_clipboard_empty"));
                return;
            }

            if (!TryParseClipboard(raw, out var importedEntries, out var parseError))
            {
                SetStatus(I18n.Tf("status_import_parse_failed", parseError));
                return;
            }

            if (importedEntries.Count == 0)
            {
                SetStatus(I18n.T("status_import_no_valid"));
                return;
            }

            var matchedOrder = new List<LoadOrderEntry>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var missingCount = 0;
            var duplicateCount = 0;

            foreach (var imported in importedEntries)
            {
                if (!TryResolveImportedEntry(imported, out var target))
                {
                    missingCount++;
                    continue;
                }

                if (!seen.Add(target.Key))
                {
                    duplicateCount++;
                    continue;
                }

                var importedEnabled = imported.ResolveEnabled();
                if (importedEnabled.HasValue)
                {
                    target.IsEnabled = importedEnabled.Value;
                    target.IsNew = false;
                }

                matchedOrder.Add(target);
            }

            if (matchedOrder.Count == 0)
            {
                SetStatus(I18n.Tf("status_import_no_match", missingCount));
                DebugLog.Warn($"Clipboard import found no matching mods. parsed={importedEntries.Count}, missing={missingCount}");
                return;
            }

            var remaining = _entries.Where(e => !seen.Contains(e.Key)).ToList();
            _entries.Clear();
            _entries.AddRange(matchedOrder);
            _entries.AddRange(remaining);

            RefreshListOnly();
            if (_entries.Count > 0)
            {
                _list.Select(0);
            }

            SetStatus(I18n.Tf("status_imported_clipboard", matchedOrder.Count, missingCount, duplicateCount));
            DebugLog.Info(
                $"Imported load-order config from clipboard. parsed={importedEntries.Count}, matched={matchedOrder.Count}, missing={missingCount}, duplicates={duplicateCount}");
        }
        catch (Exception ex)
        {
            SetStatus(I18n.Tf("status_import_failed", ex.Message));
            DebugLog.Error("ImportFromClipboard failed.", ex);
        }
    }

    private bool TryParseClipboard(string raw, out List<ClipboardEntry> entries, out string error)
    {
        entries = new List<ClipboardEntry>();
        error = string.Empty;

        if (TryParseClipboardJson(raw, out entries, out error))
        {
            return true;
        }

        entries = ParsePlainTextClipboard(raw);
        if (entries.Count > 0)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(error))
        {
            error = I18n.T("status_import_invalid_format");
        }

        return false;
    }

    private bool TryParseClipboardJson(string raw, out List<ClipboardEntry> entries, out string error)
    {
        entries = new List<ClipboardEntry>();
        error = string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("entries", out var entriesElement))
                {
                    entries = ParseClipboardJsonArray(entriesElement);
                    return true;
                }

                if (root.TryGetProperty("mod_list", out var modListElement))
                {
                    entries = ParseClipboardJsonArray(modListElement);
                    return true;
                }

                return false;
            }

            if (root.ValueKind == JsonValueKind.Array)
            {
                entries = ParseClipboardJsonArray(root);
                return true;
            }

            return false;
        }
        catch (JsonException ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private List<ClipboardEntry> ParseClipboardJsonArray(JsonElement element)
    {
        var list = new List<ClipboardEntry>();
        if (element.ValueKind != JsonValueKind.Array)
        {
            return list;
        }

        foreach (var item in element.EnumerateArray())
        {
            switch (item.ValueKind)
            {
                case JsonValueKind.String:
                    {
                        var token = item.GetString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(token))
                        {
                            list.Add(new ClipboardEntry { key = token.Trim(), id = token.Trim() });
                        }
                        break;
                    }
                case JsonValueKind.Object:
                    {
                        var entry = new ClipboardEntry
                        {
                            key = GetJsonString(item, "key"),
                            id = GetJsonString(item, "id"),
                            source = GetJsonInt(item, "source"),
                            is_enabled = GetJsonBool(item, "is_enabled") ?? GetJsonBool(item, "isEnabled"),
                            enabled = GetJsonBool(item, "enabled")
                        };

                        if (!string.IsNullOrWhiteSpace(entry.key) ||
                            !string.IsNullOrWhiteSpace(entry.id) ||
                            entry.source.HasValue)
                        {
                            list.Add(entry);
                        }
                        break;
                    }
            }
        }

        return list;
    }

    private static string GetJsonString(JsonElement obj, string key)
    {
        if (obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String)
        {
            return value.GetString() ?? string.Empty;
        }

        return string.Empty;
    }

    private static int? GetJsonInt(JsonElement obj, string key)
    {
        if (obj.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var i))
        {
            return i;
        }

        return null;
    }

    private static bool? GetJsonBool(JsonElement obj, string key)
    {
        if (obj.TryGetProperty(key, out var value))
        {
            if (value.ValueKind == JsonValueKind.True) return true;
            if (value.ValueKind == JsonValueKind.False) return false;
        }

        return null;
    }

    private List<ClipboardEntry> ParsePlainTextClipboard(string raw)
    {
        var list = new List<ClipboardEntry>();
        foreach (var token in TokenSplitRegex.Split(raw))
        {
            var trimmed = token.Trim().Trim('"', '\'');
            if (string.IsNullOrWhiteSpace(trimmed))
            {
                continue;
            }

            list.Add(new ClipboardEntry { key = trimmed, id = trimmed });
        }

        return list;
    }

    private bool TryResolveImportedEntry(ClipboardEntry imported, out LoadOrderEntry entry)
    {
        entry = null!;

        var importedKey = imported.key?.Trim() ?? string.Empty;
        var importedId = imported.id?.Trim() ?? string.Empty;
        var importedSource = imported.source;

        if (!string.IsNullOrWhiteSpace(importedKey) &&
            TryFindByKey(importedKey, out entry))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(importedKey) &&
            TryParseEntryKey(importedKey, out var keyId, out var keySource))
        {
            importedId = keyId;
            importedSource ??= keySource;
        }

        if (string.IsNullOrWhiteSpace(importedId) && !string.IsNullOrWhiteSpace(importedKey))
        {
            importedId = importedKey;
        }

        if (string.IsNullOrWhiteSpace(importedId))
        {
            return false;
        }

        if (importedSource.HasValue)
        {
            var exactKey = LoadOrderEntry.BuildKey(importedId, importedSource.Value);
            if (TryFindByKey(exactKey, out entry))
            {
                return true;
            }
        }

        var sameId = _entries
            .Where(e => string.Equals(e.Id, importedId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (sameId.Count == 0)
        {
            return false;
        }

        if (sameId.Count == 1)
        {
            entry = sameId[0];
            return true;
        }

        if (importedSource.HasValue)
        {
            var sameSource = sameId.FirstOrDefault(e => e.Source == importedSource.Value);
            if (sameSource != null)
            {
                entry = sameSource;
                return true;
            }
        }

        entry = sameId.FirstOrDefault(e => e.Source == 1) ?? sameId[0];
        return true;
    }

    private bool TryFindByKey(string key, out LoadOrderEntry entry)
    {
        entry = _entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase))!;
        return entry != null;
    }

    private static bool TryParseEntryKey(string key, out string id, out int source)
    {
        id = string.Empty;
        source = 0;

        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var pos = key.LastIndexOf("::", StringComparison.Ordinal);
        if (pos <= 0 || pos >= key.Length - 2)
        {
            return false;
        }

        var idPart = key[..pos].Trim();
        var sourcePart = key[(pos + 2)..].Trim();
        if (string.IsNullOrWhiteSpace(idPart))
        {
            return false;
        }

        if (!int.TryParse(sourcePart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSource))
        {
            return false;
        }

        id = idPart;
        source = parsedSource;
        return true;
    }

    private void ApplyOrder()
    {
        if (_entries.Count == 0)
        {
            SetStatus(I18n.T("status_nothing_to_save"));
            return;
        }

        if (!LoadOrderRuntime.TrySaveOrderedEntries(_entries, out var error))
        {
            SetStatus(I18n.Tf("status_save_failed", error));
            DebugLog.Error($"Apply failed: {error}");
            RefreshOverwriteWarning();
            return;
        }

        // What we just wrote becomes this preset's definition: every entry is now "known",
        // so the new-mod policy will not touch it again.
        if (!ModPresetStore.CommitProfile(SelectedProfile, _entries))
        {
            SetStatus(I18n.Tf("status_save_failed", "presets.json"));
            DebugLog.Warn("Game settings saved, but the preset could not be written.");
            RefreshOverwriteWarning();
            return;
        }
        _preview = null;
        ClearNewMarkers();

        SetStatus(I18n.T("status_saved"));
        DebugLog.Info($"Apply succeeded. Preset '{SelectedProfile.Name}' committed. Restart required for effect.");
        RefreshOverwriteWarning();
    }

    private void ClearNewMarkers()
    {
        if (!_entries.Any(e => e.IsNew)) return;
        var selected = GetSelectedIndex();
        foreach (var entry in _entries) entry.IsNew = false;
        RefreshListOnly();
        if (selected >= 0) _list.Select(selected);
    }

    private void SetStatus(string text)
    {
        _statusLabel.Text = text;
        _statusLabel.TooltipText = text;
    }

    // ── Self-test hooks ───────────────────────────────────
    // Used only by SelfTest when LOADORDER_SELFTEST is set; a normal launch never calls these.

    internal IReadOnlyList<LoadOrderEntry> DebugEntries => _entries;

    internal void DebugLogLayoutCheck() => LogLayoutCheck();

    internal void DebugSelectPreset(int index) => OnPresetSelected(index);

    internal void DebugCreatePreset(string name) => CreatePresetFromCurrent(name);

    internal void DebugApplyOrder() => ApplyOrder();
}
