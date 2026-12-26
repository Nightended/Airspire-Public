using System;
using System.Collections.Generic;
using System.IO;
using Godot;

public partial class ManagedProbe
{
    private enum LauncherSettings { Display, Controls, Saves, System }

    private static readonly Color LauncherBackground = new("#10171b");
    private static readonly Color PanelColor = new("#182328");
    private static readonly Color BorderColor = new("#303e42");
    private static readonly Color TextColor = new("#f2f5f3");
    private static readonly Color MutedColor = new("#aababa");
    private static readonly Color AccentColor = new("#b7f0d9");

    private readonly List<(Label Label, string English)> _launcherHeadings = new();
    private readonly GridContainer[] _toolGrids = new GridContainer[3];
    private readonly Button[] _settingsTabs = new Button[4];
    private readonly PanelContainer[] _settingsGroups = new PanelContainer[4];
    private VBoxContainer _dashboard, _settingsPage;
    private HBoxContainer _navigation, _heroRow, _compactSummary;
    private BoxContainer _maintenanceRow;
    private Control _banner, _modCard, _saveCard;
    private Button _startGame, _unlock, _homeTab, _settingsTab, _restoreSave;
    private Label _gameVersion, _homeMod, _homeSave, _homePreset, _settingsTitle, _saveSelection, _saveNotice;
    private bool _canStartGame, _localDiagnostic;
    private bool _unlockExecuting, _unlockBackedUp;
    private string _unlockNotice = "";
    private static string UnlockRequestPath => ProjectSettings.GlobalizePath("user://Airspire-unlock-all.request");

    private bool LauncherBusy => _scan != null || _pickerPath != null || _localOperation != null ||
        _gpuProbe != null || _bootLog != null || _packAttempted;

    private void BuildLauncher()
    {
        var background = new ColorRect { Color = LauncherBackground, MouseFilter = MouseFilterEnum.Ignore };
        AddChild(background);
        background.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _homeScroll = LauncherScroll(followFocus: true);
        _homeScroll.Name = "LauncherScroll";
        AddChild(_homeScroll);
        _homeScroll.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        var pages = LauncherColumn();
        _homeScroll.AddChild(pages);
        _dashboard = LauncherColumn();
        _dashboard.Name = "LauncherHome";
        pages.AddChild(_dashboard);
        BuildHome();
        BuildSettings();
        pages.AddChild(_settingsPage);

        _navigation = new HBoxContainer { Name = "LauncherNavigation", Alignment = BoxContainer.AlignmentMode.Center };
        _navigation.AddThemeConstantOverride("separation", 4);
        AddChild(_navigation);
        _navigation.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _homeTab = HomeAction(_navigation, "Home", ShowDashboard);
        HomeAction(_navigation, "Mods", ShowMods).Disabled = !ModLab;
        HomeAction(_navigation, "Versions", ShowLocalFiles);
        _settingsTab = HomeAction(_navigation, "Settings", () => ShowSettings(LauncherSettings.Display));
        HomeAction(_navigation, "About", ShowAbout);
        PaintButton(_homeTab, selected: true);
        _navigation.MinimumSizeChanged += LayoutLauncher;
        LayoutLauncher();
    }

    private void BuildHome()
    {
        var heading = new HBoxContainer();
        heading.AddThemeConstantOverride("separation", 8);
        _dashboard.AddChild(heading);
        var title = DashboardLabel("Airspire", 26);
        title.AutowrapMode = TextServer.AutowrapMode.Off;
        title.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        heading.AddChild(title);
        if (ModLab)
        {
            var badge = DashboardLabel("Mod Lab", 14, new Color("#e4c589"));
            badge.AutowrapMode = TextServer.AutowrapMode.Off;
            badge.VerticalAlignment = VerticalAlignment.Center;
            heading.AddChild(badge);
        }
        _localFiles = HomeAction(heading, "Manage saves", () => ShowSettings(LauncherSettings.Saves));
        _localFiles.Name = "OpenSaveManagement";
        _localFiles.TextOverrunBehavior = TextServer.OverrunBehavior.NoTrimming;
        _localFiles.SizeFlagsHorizontal = SizeFlags.ShrinkEnd;


        _heroRow = new HBoxContainer { Name = "LauncherHeroRow" };
        _heroRow.AddThemeConstantOverride("separation", 10);
        _dashboard.AddChild(_heroRow);
        _banner = CreateBanner();
        _heroRow.AddChild(_banner);
        _compactSummary = new HBoxContainer { Name = "CompactSummary" };
        _compactSummary.AddThemeConstantOverride("separation", 10);
        _dashboard.AddChild(_compactSummary);
        _modCard = SummaryCard(_compactSummary, "Local Mods", ShowMods, out _homeMod, enabled: ModLab);
        _saveCard = SummaryCard(_compactSummary, "Local saves", () => ShowSettings(LauncherSettings.Saves), out _homeSave);

        _maintenanceRow = new BoxContainer { Name = "LauncherMaintenance", Vertical = true };
        _maintenanceRow.AddThemeConstantOverride("separation", 10);
        _dashboard.AddChild(_maintenanceRow);

        var game = HomeGroup("GameMaintenance", "Game maintenance", 0);
        HomeAction(game, "Import game files", ImportGameFiles);
        HomeAction(game, "Import save", ImportSaveZip);
        HomeAction(game, "Export save", () => ExportSaveZip(null));
        _unlock = HomeAction(game, "Unlock all", ConfirmUnlockAll, bind: false);
        _unlock.Name = "UnlockAll";

        var advanced = HomeGroup("AdvancedTools", "Advanced tools", 1);
        _check = HomeAction(advanced, "Check files", ToggleScan, bind: false);
        HomeAction(advanced, "Game files", ShowLocalFiles);
        HomeAction(advanced, "Display", () => ShowSettings(LauncherSettings.Display));
        HomeAction(advanced, "Controls", () => ShowSettings(LauncherSettings.Controls));

        var startup = HomeGroup("LaunchAndDiagnostics", "Launch & diagnostics", 2);
        _presets = HomeAction(startup, "Presets", () => ShowLaunchConfigs());
        HomeAction(startup, "Export logs", ExportDiagnosticZip);
        HomeAction(startup, "System", () => ShowSettings(LauncherSettings.System));
        var diagnostics = HomeAction(startup, "Diagnostic tools");
        diagnostics.ToggleMode = true;
        _homePreset = DashboardLabel("", 14, MutedColor);
        var startupContent = startup.GetParent<VBoxContainer>();
        startupContent.AddChild(_homePreset);


        _diagnostics = LauncherColumn();
        _diagnostics.Visible = false;
        diagnostics.Toggled += visible => _diagnostics.Visible = visible;
        HomeAction(_diagnostics, "Log viewer", ShowLogs);
        _dashboard.AddChild(_diagnostics);
    }

    private void ShowAbout()
    {
        if (LauncherBusy) return;
        var dialog = new AcceptDialog { Title = L("About"), OkButtonText = L("Close") };
        var content = LauncherColumn();
        content.AddChild(DashboardLabel(ModLab ? "Airspire · Mod Lab" : "Airspire", 24, AccentColor));
        content.AddChild(DashboardLabel(Lab.Label, 16));
        content.AddChild(DashboardLabel(L("Current game") + "   " + _gameVersion.Text, 16));
        content.AddChild(DashboardLabel(L("For troubleshooting, export logs from Launch & diagnostics."), 15, MutedColor));
        dialog.Confirmed += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        OpenLauncherPage(dialog, content, 440, 270);
    }

    private Control CreateBanner()
    {
        var banner = new PanelContainer { Name = "GameBanner", SizeFlagsHorizontal = SizeFlags.ExpandFill };
        banner.AddThemeStyleboxOverride("panel", CardStyle(new Color("#152b2a"), 18));
        var layers = new Control { MouseFilter = MouseFilterEnum.Ignore, ClipContents = true };
        banner.AddChild(layers);
        const string asset = "res://airspire-launcher-banner.jpg";
        if (ResourceLoader.Exists(asset))
        {
            var artwork = new TextureRect {
                Texture = GD.Load<Texture2D>(asset), ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCovered, MouseFilter = MouseFilterEnum.Ignore
            };
            layers.AddChild(artwork);
            artwork.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        }

        var inset = new MarginContainer();
        foreach (string side in new[] { "top", "left", "bottom", "right" })
            inset.AddThemeConstantOverride("margin_" + side, 18);
        var body = LauncherColumn();
        inset.AddChild(body);
        layers.AddChild(inset);
        inset.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        inset.MinimumSizeChanged += () => layers.CustomMinimumSize = inset.GetCombinedMinimumSize();
        layers.CustomMinimumSize = inset.GetCombinedMinimumSize();
        _gameVersion = DashboardLabel("", 29);
        body.AddChild(_gameVersion);
        _startGame = HomeAction(body, "Start", () => {
            if (_canStartGame) BeginBoot();
            else ImportGameFiles();
        }, bind: false);
        _startGame.Name = "StartGame";
        _startGame.AddThemeFontSizeOverride("font_size", 19);
        PaintButton(_startGame, primary: true);
        body.AddChild(_status);
        return banner;
    }

    private void RefreshUnlockAction()
    {
        bool queued = File.Exists(UnlockRequestPath);
        _unlock.Text = L(queued ? "Cancel unlock" : "Unlock all");
        _unlock.TooltipText = _canStartGame || queued ? "" : L("Import and check the game files first.");
        _unlock.Disabled = !_canStartGame && !queued;
    }

    private void ConfirmUnlockAll()
    {
        if (LauncherBusy) return;
        if (File.Exists(UnlockRequestPath))
        {
            ChangeUnlockRequest(queue: false);
            return;
        }
        if (!_canStartGame) return;
        var prompt = new ConfirmationDialog {
            Title = L("Unlock everything on the next launch?"),
            OkButtonText = L("Queue unlock all"), CancelButtonText = L("Cancel")
        };
        var content = LauncherColumn();
        content.AddChild(DashboardLabel(L("The game will unlock the collection, timeline and ascensions for the profile it opens. Airspire will back up that save first. Runs in progress are kept."), 16));
        prompt.Confirmed += () => { prompt.QueueFree(); ChangeUnlockRequest(queue: true); };
        prompt.Canceled += prompt.QueueFree;
        OpenLauncherPage(prompt, content, 450, 205);
    }

    private void ChangeUnlockRequest(bool queue)
    {
        if (LauncherBusy) return;
        try
        {
            if (queue)
            {
                using var request = new FileStream(UnlockRequestPath, FileMode.CreateNew, System.IO.FileAccess.Write);
            }
            else File.Delete(UnlockRequestPath);
            ShowHomeStatus(L(queue ? "Unlock all is queued for the next launch." : "Unlock all cancelled."));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowHomeStatus(L("Could not update the unlock request."));
            LogInput("UNLOCK ALL request " + Diagnose(ex));
        }
    }

    // Called by the verified startup observer after the game has opened its profile.
    public bool TakeUnlockAllRequest()
    {
        if (_bootLog == null || !File.Exists(UnlockRequestPath)) return false;
        _unlockExecuting = true;
        File.Delete(UnlockRequestPath);
        string root = ProjectSettings.GlobalizePath("user://");
        _unlockBackedUp = LabProfile.HasDefault(root);
        if (_unlockBackedUp) LabProfile.BackupDefault(root);
        _bootLog.Write(_unlockBackedUp ? "UNLOCK ALL backup created" : "UNLOCK ALL no prior save to back up");
        return true;
    }

    public void CompleteUnlockAll()
    {
        _unlockExecuting = false;
        _unlockNotice = "\n" + L(_unlockBackedUp
            ? "Unlock all completed. The save backup is in Settings → Saves." : "Unlock all completed.");
    }

    private Control SummaryCard(Container parent, string title, Action action, out Label detail, bool enabled = true)
    {
        var body = DashboardCard(parent, "");
        HomeAction(body, title, action).Disabled = !enabled;
        detail = DashboardLabel("", 15, MutedColor);
        detail.VerticalAlignment = VerticalAlignment.Center;
        detail.HorizontalAlignment = HorizontalAlignment.Center;
        detail.SizeFlagsVertical = SizeFlags.ExpandFill;
        body.AddChild(detail);
        return body.GetParent<PanelContainer>();
    }

    private GridContainer HomeGroup(string name, string title, int index)
    {
        var body = DashboardCard(_maintenanceRow, title);
        body.GetParent<PanelContainer>().Name = name;
        var grid = new GridContainer();
        grid.AddThemeConstantOverride("h_separation", 8);
        grid.AddThemeConstantOverride("v_separation", 8);
        body.AddChild(grid);
        _toolGrids[index] = grid;
        return grid;
    }

    private void BuildSettings()
    {
        _settingsPage = LauncherColumn();
        _settingsPage.Name = "LauncherSettings";
        _settingsPage.Hide();
        _settingsTitle = DashboardLabel("", 28);
        _settingsPage.AddChild(_settingsTitle);
        var tabs = new GridContainer { Columns = 4 };
        tabs.AddThemeConstantOverride("h_separation", 6);
        tabs.AddThemeConstantOverride("v_separation", 6);
        _settingsPage.AddChild(tabs);
        foreach (var (section, title) in new[] {
            (LauncherSettings.Display, "Display"),
            (LauncherSettings.Controls, "Controls"),
            (LauncherSettings.Saves, "Saves"),
            (LauncherSettings.System, "System")
        })
        {
            _settingsTabs[(int)section] = HomeAction(tabs, title, () => ShowSettings(section));
            _settingsTabs[(int)section].Name = section + "Tab";
        }
        var display = SettingsGroup(LauncherSettings.Display, "Display");
        AddChoice(display, "Graphics", new[] { "Balanced", "Native clarity" },
            () => _displayOptions.NativeGraphics ? 1 : 0, i => _displayOptions with { NativeGraphics = i == 1 });
        if (SupportsTabletLayout)
        {
            var layouts = Enum.GetValues<GameLayout>();
            AddChoice(display, "Aspect", Array.ConvertAll(layouts, layout => layout switch {
                GameLayout.Tablet4By3 => "4:3", GameLayout.Wide16By9 => "16:9", _ => "Auto"
            }),
                () => Array.IndexOf(layouts, _displayOptions.Layout), i => _displayOptions with { Layout = layouts[i] });
        }
        AddChoice(display, "Frame limit", new[] { "Keep default", "60 FPS" },
            () => _displayOptions.HighFps ? 1 : 0, i => _displayOptions with { HighFps = i == 1 });
        SettingSwitch(display, "Idle and thermal limits", o => o.PowerSaving, (o,b) => o with { PowerSaving = b });
        AddPresetLink(display);
        var controls = SettingsGroup(LauncherSettings.Controls, "Controls");
        AddChoice(controls, "Input", new[] { "Touch assist", "Original input" },
            () => _displayOptions.TouchAssist ? 0 : 1, i => _displayOptions with { TouchAssist = i == 0 });
        SettingSwitch(controls, "Confirm reward cards", o => o.ConfirmCards, (o,b) => o with { ConfirmCards = b }, true);
        SettingSwitch(controls, "Confirm shop relics", o => o.ConfirmRelics, (o,b) => o with { ConfirmRelics = b }, true);
        SettingSwitch(controls, "Card tap and hold", o => o.CardGestures, (o,b) => o with { CardGestures = b }, true);
        SettingsHint(controls, "Tap a card for a raised preview. Hold for 0.5 s for details.");
        int[] scales = { 100, 120, 140 };
        AddChoice(controls, "Reader", Array.ConvertAll(scales, scale => scale + "%"),
            () => Array.IndexOf(scales, _displayOptions.ReaderScale), i => _displayOptions with { ReaderScale = scales[i] },
            () => _displayOptions.TouchAssist);
        SettingSwitch(controls, "Built-in quick restart", o => o.BuiltinRestart, (o,b) => o with { BuiltinRestart = b });
        SettingsHint(controls, "Single-player pause menu. External QuickRestart takes priority.");
        AddPresetLink(controls);

        var saves = SettingsGroup(LauncherSettings.Saves, "Save management");
        _profiles = new OptionButton {
            Name = "SaveProfiles", FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 44),
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        _profiles.ItemSelected += _ => RefreshSaveSettings();
        saves.AddChild(_profiles);
        _saveSelection = DashboardLabel("", 14, MutedColor);
        saves.AddChild(_saveSelection);
        var saveActions = new HFlowContainer();
        saves.AddChild(saveActions);
        HomeAction(saveActions, "Back up save", () => {
            if (LauncherBusy) return;
            string root = ProjectSettings.GlobalizePath("user://");
            StartLocalOperation(() => { LabProfile.BackupDefault(root); return "Save backup created."; });
        });
        _restoreSave = HomeAction(saveActions, "Restore backup", () => {
            if (LauncherBusy || _profiles.Selected <= 0) return;
            int index = _profiles.Selected;
            ConfirmSaveRestore(_profiles.GetItemMetadata(index).AsString(), _profiles.GetItemText(index), boot: false);
        });
        HomeAction(saveActions, "Import save", ImportSaveZip);
        HomeAction(saveActions, "Export ZIP", () =>
            ExportSaveZip(_profiles.Selected > 0 ? _profiles.GetItemMetadata(_profiles.Selected).AsString() : null));
        _saveNotice = DashboardLabel("", 14, MutedColor);
        saves.AddChild(_saveNotice);
        SettingSwitch(saves, "Snapshots before launch (keep 5)", o => o.Snapshots, (o,b) => o with { Snapshots = b });
        SettingsHint(saves, "Backups use the current app only. Use ZIP export and import to transfer a copy between apps.");
        AddPresetLink(saves);

        var system = SettingsGroup(LauncherSettings.System, "System");
        _languageChoice = new OptionButton { Name = "LauncherLanguage", FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 44) };
        _languageChoice.AddItem("简体中文", 0);
        _languageChoice.AddItem("English", 1);
        _languageChoice.Select(_language.IsChinese ? 0 : 1);
        _languageChoice.ItemSelected += SelectLanguage;
        var language = DashboardLabel("", 16);
        _launcherHeadings.Add((language, "Language"));
        system.AddChild(language);
        system.AddChild(_languageChoice);
        _launchOptions = new GridContainer { Name = "LaunchOptions", Columns = 1 };
        _launchOptions.AddThemeConstantOverride("h_separation", 10);
        _launchOptions.AddThemeConstantOverride("v_separation", 4);
        system.AddChild(_launchOptions);
        if (ModLab)
            SettingSwitch(system, "Fast DLL Mod startup", o => o.FastModStartup, (o,b) => o with { FastModStartup = b });
        SettingSwitch(system, "Room memory management", o => o.RoomMemory, (o,b) => o with { RoomMemory = b });
        if (ModLab) SettingSwitch(system, "Reuse combat hit sparks", o => o.SparkPool, (o,b) => o with { SparkPool = b });
        SettingSwitch(system, "Extended ASTC textures", o => o.ExtraAstc, (o,b) => o with { ExtraAstc = b });
        SettingSwitch(system, "Record frame performance", o => o.RecordFrames, (o,b) => o with { RecordFrames = b });
        SettingsHint(system, "Record FPS, frame times, memory and GC every 5 seconds in the boot log.");
        AddPresetLink(system);
        HomeAction(system, "Log viewer", ShowLogs);
    }

    private void ShowLogs()
    {
        if (LauncherBusy) return;
        var dialog = new AcceptDialog { Title = L("Log viewer"), OkButtonText = L("Close") };
        var body = LauncherColumn();
        var filters = new OptionButton { CustomMinimumSize = new Vector2(0, 44) };
        foreach (var label in new[] { "Recent events", "Resource events", "Mods", "Warnings", "Launch timings", "Frame performance" })
            filters.AddItem(L(label));
        body.AddChild(filters);
        body.AddChild(DashboardLabel(L("Last 60 matching events · local time"), 14, MutedColor));
        var report = DashboardLabel("", 15);
        body.AddChild(report);
        void Refresh(long index)
        {
            try
            {
                string preview = DiagnosticZip.Preview(OS.GetEnvironment("AIRSPIRE_DOCUMENTS"), (int)index);
                report.Text = preview.Length == 0 ? L("No matching events") : preview;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { report.Text = L("Record unavailable"); }
        }
        filters.ItemSelected += Refresh;
        Refresh(0);
        dialog.Canceled += dialog.QueueFree;
        dialog.Confirmed += dialog.QueueFree;
        OpenLauncherPage(dialog, body, 650, 520);
    }

    private readonly List<Action> _refreshChoices = new();

    private void SettingSwitch(Container parent, string label, Func<LaunchOptions,bool> read,
        Func<LaunchOptions,bool,LaunchOptions> set, bool needsTouch = false)
    {
        var toggle = new CheckButton { CustomMinimumSize = new Vector2(0, 48),
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        BindHome(toggle, label);
        parent.AddChild(toggle);
        toggle.Toggled += value => {
            if (!LauncherBusy) _displayOptions = set(_displayOptions, value);
            toggle.SetPressedNoSignal(read(_displayOptions));
            RefreshLaunchSummary();
        };
        _refreshChoices.Add(() => {
            toggle.Disabled = needsTouch && !_displayOptions.TouchAssist;
            toggle.SetPressedNoSignal(read(_displayOptions));
        });
    }

    private void SettingsHint(Container parent, string title)
    {
        var label = DashboardLabel("", 15, MutedColor);
        _launcherHeadings.Add((label, title));
        parent.AddChild(label);
    }

    private void AddPresetLink(Container parent)
    {
        SettingsHint(parent, "Changes apply to the next launch. Save a preset to keep them.");
        HomeAction(parent, "Launch presets", () => ShowLaunchConfigs());
    }

    private void AddChoice(Container parent, string title, string[] names, Func<int> selected,
        Func<int, LaunchOptions> change, Func<bool> enabled = null)
    {
        SettingsHint(parent, title);
        var row = new HBoxContainer { Name = title + "Choices" };
        parent.AddChild(row);
        for (int index = 0; index < names.Length; index++)
        {
            int choice = index;
            var button = HomeAction(row, names[index], () => {
                if (LauncherBusy) return;
                _displayOptions = change(choice);
                RefreshLaunchSummary();
            });
            _refreshChoices.Add(() => {
                button.Disabled = enabled != null && !enabled();
                PaintButton(button, selected: selected() == choice);
            });
        }
    }

    private VBoxContainer SettingsGroup(LauncherSettings section, string title)
    {
        var body = DashboardCard(_settingsPage, title);
        var panel = body.GetParent<PanelContainer>();
        panel.Name = section + "Settings";
        _settingsGroups[(int)section] = panel;
        return body;
    }

    private void RefreshSaveSettings()
    {
        bool selected = _profiles.Selected > 0;
        _restoreSave.Disabled = !selected;
        _saveNotice.Text = _language.Detail(_saveMessage);
        _saveNotice.Visible = _saveNotice.Text.Length != 0;
        _saveSelection.Text = selected
            ? _profiles.GetItemText(_profiles.Selected) + "\n" + L("Starting the game will ask before restoring this backup.")
            : L(ModLab ? "Separate Mod Lab saves" : "Current save");
    }

    private void ShowDashboard()
    {
        _settingsPage.Hide();
        _dashboard.Show();
        PaintButton(_homeTab, selected: true);
        PaintButton(_settingsTab);
        _homeScroll.ScrollVertical = 0;
    }

    private void ShowSettings(LauncherSettings section)
    {
        if (LauncherBusy) return;
        _dashboard.Hide();
        _settingsPage.Show();
        for (int i = 0; i < _settingsGroups.Length; i++)
        {
            bool active = i == (int)section;
            _settingsGroups[i].Visible = active;
            PaintButton(_settingsTabs[i], selected: active);
        }
        RefreshSaveSettings();
        foreach (var refresh in _refreshChoices) refresh();
        PaintButton(_homeTab);
        PaintButton(_settingsTab, selected: true);
        _homeScroll.ScrollVertical = 0;
    }

    private void LayoutLauncher()
    {
        if (!IsInstanceValid(_navigation)) return;
        var safe = TouchAssist.SafeGameplayArea(GetTree().Root);
        bool wide = SupportsTabletLayout && safe.Size.X >= 740 && safe.Size.X > safe.Size.Y;
        float margin = Mathf.Max(wide ? 24 : 12, (safe.Size.X - (wide ? 1140 : 600)) * 0.5f);
        _homeScroll.OffsetLeft = safe.Position.X + margin;
        _homeScroll.OffsetRight = safe.End.X - Size.X - margin;
        _homeScroll.OffsetTop = safe.Position.Y + 10;
        float navHeight = Mathf.Max(62, _navigation.GetCombinedMinimumSize().Y);
        _homeScroll.OffsetBottom = safe.End.Y - Size.Y - navHeight - 18;
        float navMargin = Mathf.Max(10, (safe.Size.X - (wide ? 520 : 440)) * 0.5f);
        _navigation.OffsetLeft = safe.Position.X + navMargin;
        _navigation.OffsetRight = safe.End.X - Size.X - navMargin;
        _navigation.OffsetTop = safe.End.Y - navHeight - 8;
        _navigation.OffsetBottom = safe.End.Y - Size.Y - 8;
        if (_maintenanceRow.Vertical == wide)
        {
            var target = wide ? _heroRow : _compactSummary;
            // Containers recalculate minimum sizes on the next layout pass.
            _modCard.Reparent(target, keepGlobalTransform: false);
            _saveCard.Reparent(target, keepGlobalTransform: false);
            if (wide) _heroRow.MoveChild(_modCard, 0);
            _compactSummary.Visible = !wide;
            _maintenanceRow.Vertical = !wide;
        }
        _banner.SizeFlagsStretchRatio = wide ? 2.3f : 1;
        _banner.CustomMinimumSize = new Vector2(0, wide ? 250 : 184);
        float width = safe.Size.X - 2 * margin;
        foreach (var grid in _toolGrids)
        {
            grid.Columns = wide || width < (_language.IsChinese ? 366 : 560) ? 2 : 4;
            foreach (Button tile in grid.GetChildren())
                tile.CustomMinimumSize = new Vector2(44, wide ? 100 : 72);
        }
        _launchOptions.Columns = safe.Size.X >= 570 ? 2 : 1;
    }

    private Button HomeAction(Container parent, string label, Action action = null, bool bind = true)
    {
        var button = LauncherButton(label);
        button.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        button.CustomMinimumSize = new Vector2(48, 46);
        PaintButton(button);
        if (parent == _navigation || parent is GridContainer grid && Array.IndexOf(_toolGrids, grid) >= 0)
        {
            button.Icon = TileIcon(label);
            button.AddThemeConstantOverride("v_separation", 3);
            button.IconAlignment = HorizontalAlignment.Center;
            button.VerticalIconAlignment = VerticalAlignment.Top;
            button.AddThemeFontSizeOverride("font_size", parent == _navigation ? 12 : 14);
            button.CustomMinimumSize = new Vector2(44, parent == _navigation ? 60 : 72);
        }
        if (bind) BindHome(button, label);
        if (action != null) button.Pressed += action;
        parent.AddChild(button);
        return button;
    }

    private static Texture2D TileIcon(string action)
    {
        string path = action switch {
            "Home" => "M3 11L12 3L21 11V21H15V14H9V21H3Z",
            "Mods" => "M3 6H9C7 0 17 0 15 6H20V11C14 9 14 19 20 17V21H3Z",
            "Versions" => "M2 8L12 3L22 8L12 13Z M2 12L12 17L22 12 M2 16L12 21L22 16",
            "Settings" => "M3 7H8M13 7H21M3 17H13M18 17H21 M8 5H13V9H8Z M13 15H18V19H13Z",
            "About" => "M12 2A10 10 0 1 0 12 22A10 10 0 1 0 12 2 M12 11V17 M12 7V7.5",
            "Import game files" => "M3 9L6 4H18L21 9V21H3Z M3 9H21 M9 15L12 12L15 15 M12 12V18",
            "Import save" => "M12 3V16M7 11L12 16L17 11M3 16V21H21V16",
            "Export save" => "M12 16V3M7 8L12 3L17 8M3 16V21H21V16",
            "Unlock all" => "M5 10H19V21H5Z M8 10V6A4 4 0 0 1 16 6 M12 14V17",
            "Check files" => "M12 2L21 6V11Q21 18 12 22Q3 18 3 11V6Z M8 12L11 15L16 9",
            "Game files" => "M2 5H9L12 8H22V20H2Z M2 11H22",
            "Display" => "M2 4H22V17H2Z M12 17V21M7 21H17",
            "Controls" => "M9 14V5A2 2 0 0 1 13 5V11L20 13V17L17 22H10L4 15Q4 12 9 14 M4 8Q2 3 7 2",
            "Presets" => "M4 3H20V21H4Z M8 8H16 M8 12H16 M8 16H12",
            "Export logs" => "M11 3H4V21H20V14 M10 14L21 3 M14 3H21V10",
            "System" => "M6 6H18V18H6Z M9 2V6M15 2V6M9 18V22M15 18V22M2 9H6M2 15H6M18 9H22M18 15H22",
            _ => "M2 12H7L10 4L14 20L17 12H22"
        };
        using var image = new Image();
        string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='22' height='22' viewBox='0 0 24 24'><path d='{path}' stroke='#94e4c4' stroke-width='1.8' stroke-linejoin='round' stroke-linecap='round' fill='none'/></svg>";
        return image.LoadSvgFromString(svg) == Error.Ok ? ImageTexture.CreateFromImage(image) : null;
    }

    private VBoxContainer DashboardCard(Container parent, string title)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", CardStyle(PanelColor, 12, 12));
        parent.AddChild(panel);
        var body = LauncherColumn();
        panel.AddChild(body);
        if (title.Length > 0)
        {
            var label = DashboardLabel("", 19);
            _launcherHeadings.Add((label, title));
            body.AddChild(label);
        }
        return body;
    }

    private static Label DashboardLabel(string text, int size, Color? color = null)
    {
        var label = new Label { Text = text, AutowrapMode = TextServer.AutowrapMode.WordSmart };
        label.AddThemeFontSizeOverride("font_size", size);
        label.AddThemeColorOverride("font_color", color ?? TextColor);
        return label;
    }

    private static StyleBoxFlat CardStyle(Color color, int radius, int margin = 0)
    {
        var style = new StyleBoxFlat { BgColor = color, BorderColor = BorderColor };
        style.SetCornerRadiusAll(radius);
        style.SetBorderWidthAll(1);
        style.ContentMarginLeft = style.ContentMarginRight = margin;
        style.ContentMarginTop = style.ContentMarginBottom = margin;
        return style;
    }

    private static void PaintButton(Button button, bool selected = false, bool primary = false)
    {
        int padding = button.Icon != null ? 4 : 8;
        var fill = primary ? AccentColor : selected ? new Color("#29423d") : new Color("#1e2c30");
        var font = primary ? new Color("#102622") : selected ? AccentColor : TextColor;
        button.AddThemeColorOverride("font_color", font);
        button.AddThemeColorOverride("font_hover_color", font);
        button.AddThemeColorOverride("font_pressed_color", font);
        button.AddThemeColorOverride("font_focus_color", font);
        button.AddThemeColorOverride("font_disabled_color", MutedColor.Darkened(0.14f));
        button.AddThemeStyleboxOverride("normal", CardStyle(fill, 10, padding));
        button.AddThemeStyleboxOverride("hover", CardStyle(fill.Lightened(0.08f), 10, padding));
        button.AddThemeStyleboxOverride("pressed", CardStyle(fill.Darkened(0.12f), 10, padding));
        button.AddThemeStyleboxOverride("disabled", CardStyle(PanelColor, 10, padding));
        var focus = CardStyle(Colors.Transparent, 10);
        focus.BorderColor = AccentColor;
        focus.SetBorderWidthAll(2);
        button.AddThemeStyleboxOverride("focus", focus);
    }
}
