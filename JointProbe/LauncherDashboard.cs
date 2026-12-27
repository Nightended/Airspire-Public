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
    private VBoxContainer _dashboard, _settingsPage, _modsPage, _versionsPage;
    private Label _tabProgress;
    private HBoxContainer _navigation, _heroRow, _compactSummary;
    private BoxContainer _maintenanceRow;
    private Control _banner, _modCard, _saveCard;
    private Button _startGame, _unlock, _homeTab, _modsTab, _versionsTab, _settingsTab, _restoreSave;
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
        _modsPage = LauncherColumn();
        _modsPage.Name = "LauncherMods";
        _versionsPage = LauncherColumn();
        _versionsPage.Name = "LauncherVersions";
        pages.AddChild(_modsPage);
        pages.AddChild(_versionsPage);

        _navigation = new HBoxContainer { Name = "LauncherNavigation", Alignment = BoxContainer.AlignmentMode.Center };
        _navigation.AddThemeConstantOverride("separation", 4);
        AddChild(_navigation);
        _navigation.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
        _homeTab = HomeAction(_navigation, "Home", ShowDashboard);
        _modsTab = HomeAction(_navigation, "Mods", ShowMods);
        _modsTab.Disabled = !ModLab;
        _versionsTab = HomeAction(_navigation, "Versions", ShowLocalFiles);
        _settingsTab = HomeAction(_navigation, "Settings", () => ShowSettings(LauncherSettings.Display));
        HomeAction(_navigation, "About", ShowAbout);
        ShowDashboard();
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
        _presets = HomeAction(startup, "Presets", ShowLaunchConfigs);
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
        _saveUnlock.Text = _unlock.Text;
        _saveUnlock.Disabled = _unlock.Disabled;
        _saveUnlock.TooltipText = _unlock.TooltipText;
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
        tabs.AddThemeConstantOverride("h_separation", 0);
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
        BuildDisplaySettings();
        BuildControlSettings();

        BuildSaveSettings();
        BuildSystemSettings();
    }

    private Button _saveUnlock;
    private Label _snapshotSummary;
    private int _snapshotCount, _snapshotFiles;
    private string _latestSnapshot = "";

    private void BuildSaveSettings()
    {
        var saves = SettingsGroup(LauncherSettings.Saves, "");
        saves.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", CardStyle(Colors.Transparent, 0));
        var columns = new GridContainer { Name = "SaveColumns" };
        columns.AddThemeConstantOverride("h_separation", 12);
        columns.AddThemeConstantOverride("v_separation", 12);
        columns.Resized += () => columns.Columns = columns.Size.X >= 730 ? 2 : 1;
        saves.AddChild(columns);
        var local = SettingsSection(columns, "Saves", "Import, export, unlock and copy local saves.", "SaveDisk");
        var snapshots = SettingsSection(columns, "Local snapshots", "Keep five distinct snapshots. Backups are separate.", "Camera");

        Button ActionPill(Container parent, string label, string icon, Action action, bool primary = false)
        {
            var button = HomeAction(parent, label, action);
            button.Icon = TileIcon(icon);
            button.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            button.AddThemeFontSizeOverride("font_size", 15);
            var fill = CardStyle(primary ? new Color("#1c5035") : new Color("#1f2330"), 22, 6);
            fill.BorderColor = primary ? fill.BgColor : new Color("#a5d4bb");
            button.AddThemeStyleboxOverride("normal", fill);
            button.AddThemeColorOverride("font_color", AccentColor);
            return button;
        }
        var zip = new HBoxContainer();
        local.AddChild(zip);
        ActionPill(zip, "Export save", "Import save", () => ExportSaveZip(null));
        ActionPill(zip, "Import save", "Export save", ImportSaveZip, true);
        _saveUnlock = ActionPill(local, "Unlock all", "Unlock all", ConfirmUnlockAll);
        ActionPill(local, "Normal → Mod saves", "Transfer", () => ConfirmSlotCopy(false));
        ActionPill(local, "Mod → Normal saves", "Transfer", () => ConfirmSlotCopy(true));
        SettingsHint(local, "Copies slots within this app. Use ZIP files to transfer between apps.");
        _saveNotice = DashboardLabel("", 15, AccentColor);
        local.AddChild(_saveNotice);

        var automatic = LauncherSwitch(false);
        SettingsRow(snapshots, "Automatic snapshots", "Before launch and after a clean in-game exit.", "Camera", automatic);
        automatic.Toggled += on => {
            if (!LauncherBusy) _displayOptions = _displayOptions with { Snapshots = on };
            RefreshLaunchSummary();
        };
        _refreshChoices.Add(() => automatic.SetPressedNoSignal(_displayOptions.Snapshots));
        _snapshotSummary = DashboardLabel("", 15, MutedColor);
        snapshots.AddChild(_snapshotSummary);
        _profiles = new OptionButton {
            Name = "SaveProfiles", FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 48),
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        _profiles.ItemSelected += _ => RefreshSaveSettings();
        snapshots.AddChild(_profiles);
        _saveSelection = DashboardLabel("", 14, MutedColor);
        snapshots.AddChild(_saveSelection);
        var actions = new HBoxContainer();
        snapshots.AddChild(actions);
        ActionPill(actions, "Create now", "Camera", () => {
            if (LauncherBusy) return;
            string root = ProjectSettings.GlobalizePath("user://");
            StartLocalOperation(() => LabProfile.Snapshot(root, LabProfile.SnapshotKind.Manual)
                ? "Snapshot created." : "No changes since the last snapshot.");
        });
        _restoreSave = ActionPill(actions, "Restore backup", "Import save", () => {
            if (LauncherBusy || _profiles.Selected <= 0) return;
            int index = _profiles.Selected;
            ConfirmSaveRestore(_profiles.GetItemMetadata(index).AsString(), _profiles.GetItemText(index), boot: false);
        }, true);
        ActionPill(snapshots, "Back up save", "SaveDisk", () => {
            if (LauncherBusy) return;
            string root = ProjectSettings.GlobalizePath("user://");
            StartLocalOperation(() => { LabProfile.BackupDefault(root); return "Save backup created."; });
        });
        var export = ActionPill(snapshots, "Export selected backup", "Import save", () => {
            if (_profiles.Selected > 0) ExportSaveZip(_profiles.GetItemMetadata(_profiles.Selected).AsString());
        });
        _profiles.ItemSelected += index => export.Disabled = index <= 0;
        _refreshChoices.Add(() => export.Disabled = _profiles.Selected <= 0);
        AddPresetLink(saves);
    }

    private void ConfirmSlotCopy(bool fromModded)
    {
        if (LauncherBusy) return;
        string root = ProjectSettings.GlobalizePath("user://");
        var prompt = new ConfirmationDialog {
            Title = L(fromModded ? "Mod → Normal saves" : "Normal → Mod saves"),
            DialogAutowrap = true, OkButtonText = L("Copy slots"), CancelButtonText = L("Cancel"),
            DialogText = L("Replace matching slots in the destination? The source and other slots stay intact. The previous save will be kept as a backup.") +
                (fromModded ? "\n" + L("Mod-specific runs may not load in the original game.") : "")
        };
        prompt.Canceled += prompt.QueueFree;
        prompt.Confirmed += () => {
            prompt.QueueFree();
            if (LauncherBusy) return;
            StartLocalOperation(() => {
                LabProfile.TransferSlots(root, fromModded);
                return "Slots copied. Previous save backed up.";
            });
        };
        AddChild(prompt);
        prompt.PopupCenteredClamped(new Vector2I(440, 280), 0.9f);
    }

    private (bool Staged, bool Warm) _resumePreload = (true, false);

    private void BuildSystemSettings()
    {
        var system = SettingsGroup(LauncherSettings.System, "");
        system.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", CardStyle(Colors.Transparent, 0));
        GridContainer Grid(Container parent, string name)
        {
            var grid = new GridContainer { Name = name };
            grid.AddThemeConstantOverride("h_separation", 10);
            grid.AddThemeConstantOverride("v_separation", 8);
            grid.Resized += () => grid.Columns = grid.Size.X >= 690 ? 2 : 1;
            parent.AddChild(grid);
            return grid;
        }
        CheckButton Flag(Container parent, string label, string icon, string hint = "")
        {
            var flag = LauncherSwitch(false);
            SettingsRow(parent, label, hint, icon, flag);
            return flag;
        }
        void Toggle(Container parent, string label, string icon, Func<LaunchOptions,bool> read,
            Func<LaunchOptions,bool,LaunchOptions> set, string hint = "")
        {
            var toggle = Flag(parent, label, icon, hint);
            toggle.Toggled += on => {
                if (!LauncherBusy) _displayOptions = set(_displayOptions, on);
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => toggle.SetPressedNoSignal(read(_displayOptions)));
        }
        OptionButton Menu(Container parent, string label, string icon, string name)
        {
            var menu = new OptionButton { Name = name, Flat = true, FitToLongestItem = false,
                CustomMinimumSize = new Vector2(0, 44), SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
            menu.AddThemeFontSizeOverride("font_size", 14);
            menu.AddThemeColorOverride("font_color", AccentColor);
            SettingsRow(parent, label, "", icon, menu);
            return menu;
        }
        Button Link(Container parent, string title, string icon, Action open)
        {
            var button = HomeAction(parent, title, open);
            button.Icon = TileIcon(icon);
            button.AddThemeFontSizeOverride("font_size", 15);
            var style = CardStyle(new Color("#1f2330"), 22, 6);
            style.BorderColor = new Color("#92cbb1");
            button.AddThemeStyleboxOverride("normal", style);
            button.AddThemeColorOverride("font_color", AccentColor);
            return button;
        }

        var general = SettingsSection(system, "System", "Startup, performance and game files.", "System");
        var basic = Grid(general, "SystemRows");
        _languageChoice = Menu(basic, "Language", "Text", "LauncherLanguage");
        _languageChoice.AddItem("简体中文", 0);
        _languageChoice.AddItem("English", 1);
        _languageChoice.Select(_language.IsChinese ? 0 : 1);
        _languageChoice.ItemSelected += SelectLanguage;
        var fps = Menu(basic, "Frame limit", "Display", "SystemFps");
        fps.AddItem(L("Keep default"));
        fps.AddItem("60 FPS");
        fps.ItemSelected += i => {
            if (!LauncherBusy) _displayOptions = _displayOptions with { HighFps = i == 1 };
            RefreshLaunchSummary();
        };
        _performanceHudToggle = Flag(basic, "Perf HUD", "Frame performance",
            "Show available process memory and frames per second during play.");
        Toggle(basic, "Built-in quick restart", "Controls", o => o.BuiltinRestart, (o,b) => o with { BuiltinRestart = b },
            "Single-player pause menu. External QuickRestart takes priority.");

        var preload = Flag(general, "Preload and warm up", "Sparkle", "Switch both off or restore your last combination.");
        GridContainer options = null;
        var more = Link(general, "Preload details", "Settings", () => options.Visible = !options.Visible);
        options = Grid(general, "LaunchOptions");
        options.Visible = false;
        _preload = Flag(options, "Staged preload", "Versions");
        _preloadLimit = Menu(options, "Concurrency", "System", "ConcurrencyPicker");
        _preloadLimit.AddItem(L("1 request"), 1);
        _preloadLimit.AddItem(L("2 requests"), 2);
        _warm = Flag(options, "Warm all effects", "Sparkle");
        _delayDraw = Flag(options, "Pause before menu", "Display");
        _noParticles = Flag(options, "Menu particles off", "Sparkle");
        _noBackground = Flag(options, "Animated backdrop off", "Display");
        preload.Toggled += on => {
            if (!LauncherBusy)
            {
                if (!on) _resumePreload = (_preload.ButtonPressed, _warm.ButtonPressed);
                _preload.SetPressedNoSignal(on && _resumePreload.Staged);
                _warm.SetPressedNoSignal(on && _resumePreload.Warm);
            }
            RefreshLaunchSummary();
        };
        _refreshChoices.Add(() => {
            fps.SetItemText(0, L("Keep default"));
            fps.Select(_displayOptions.HighFps ? 1 : 0);
            preload.SetPressedNoSignal(_preload.ButtonPressed || _warm.ButtonPressed);
            more.Text = L(options.Visible ? "Hide preload details" : "Preload details");
        });
        more.Pressed += () => more.Text = L(options.Visible ? "Hide preload details" : "Preload details");

        var memory = Grid(general, "MemoryRows");
        Toggle(memory, "Room memory management", "System", o => o.RoomMemory, (o,b) => o with { RoomMemory = b });
        Toggle(memory, "Extended ASTC textures", "Versions", o => o.ExtraAstc, (o,b) => o with { ExtraAstc = b });
        if (ModLab)
        {
            Toggle(memory, "Fast DLL Mod startup", "Mods", o => o.FastModStartup, (o,b) => o with { FastModStartup = b });
            Toggle(memory, "Reuse combat hit sparks", "Sparkle", o => o.SparkPool, (o,b) => o with { SparkPool = b });
        }
        var cacheStatus = DashboardLabel("", 14, AccentColor);
        cacheStatus.Visible = false;
        Link(general, "Clear texture cache", "Versions", () => ConfirmTextureCacheClear(cacheStatus));
        general.AddChild(cacheStatus);
        Link(general, "Game files", "Game files", ShowLocalFiles);
        AddPresetLink(general);

        if (ModLab)
        {
            var lan = SettingsSection(system, "LAN play", "Compare selected Mods and versions before joining.", "Players");
            Link(lan, "Selected Mod versions", "Mods", ShowSelectedMods);
            Link(lan, "Local Mods", "Game files", ShowMods);
        }
        var logs = SettingsSection(system, "Logs", "Review events and export diagnostics.", "Export logs");
        Toggle(logs, "Record frame performance", "Frame performance", o => o.RecordFrames,
            (o,b) => o with { RecordFrames = b }, "Record FPS, frame times, memory and GC every 5 seconds in the boot log.");
        var actions = Grid(logs, "LogActions");
        Link(actions, "Log viewer", "Presets", ShowLogs);
        Link(actions, "Export logs", "Export logs", ExportDiagnosticZip);
    }

    private void ShowSelectedMods()
    {
        if (LauncherBusy) return;
        var page = new AcceptDialog { Title = L("Selected Mod versions"), OkButtonText = L("Close") };
        var body = LauncherColumn();
        body.AddChild(DashboardLabel(InputCheck.CurrentVersion(OS.GetEnvironment("AIRSPIRE_DOCUMENTS")), 16, AccentColor));
        if (!HasMods) body.AddChild(DashboardLabel(L("Off"), 16));
        if (BaseLibSelected) body.AddChild(DashboardLabel(DllModPairSelected ? DllModAudit.PairTitle : "BaseLib 3.4.10", 16));
        string root = ProjectSettings.GlobalizePath("user://");
        foreach (string file in PortableSelection)
        {
            string version;
            try { version = "v" + DllModAudit.VersionLabel(root, file); }
            catch (Exception) { version = L("Record unavailable"); }
            body.AddChild(DashboardLabel(DllModAudit.PortableId(file) + "  ·  " + version + "  ·  " + file[^68..^60], 16));
        }
        foreach (string file in _textureMods) body.AddChild(DashboardLabel(file[..^4], 16));
        page.Confirmed += page.QueueFree;
        page.Canceled += page.QueueFree;
        OpenLauncherPage(page, body, 560, 440);
    }

    private void ConfirmTextureCacheClear(Label status)
    {
        if (LauncherBusy) return;
        var dialog = new ConfirmationDialog {
            Title = L("Clear texture cache"), DialogAutowrap = true,
            DialogText = L("Only generated textures will be removed. The next launch will rebuild them and may take longer."),
            OkButtonText = L("Clear texture cache"), CancelButtonText = L("Cancel")
        };
        dialog.Canceled += dialog.QueueFree;
        dialog.Confirmed += () => {
            dialog.QueueFree();
            if (LauncherBusy) return;
            try
            {
                OverlayCache.ClearTextures(ProjectSettings.GlobalizePath("user://"));
                status.Text = L("Texture cache cleared.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
            { status.Text = L("Could not clear texture cache."); }
            status.Visible = true;
        };
        AddChild(dialog);
        dialog.PopupCenteredClamped(new Vector2I(410, 220), 0.9f);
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

    private void BuildDisplaySettings()
    {
        var display = SettingsGroup(LauncherSettings.Display, "");
        display.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", CardStyle(Colors.Transparent, 0));
        VBoxContainer Section(string title)
        {
            var body = DashboardCard(display, title);
            var style = CardStyle(new Color("#1f2330"), 18, 12);
            style.BorderColor = new Color("#535a6b");
            body.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", style);
            return body;
        }
        var presets = Section("Render presets");
        var render = new GridContainer { Name = "RenderPresets", Columns = 4 };
        presets.AddChild(render);
        SettingsHint(presets, "Display presets");
        var screen = new GridContainer { Name = "ScreenPresets", Columns = 3 };
        presets.AddChild(screen);
        void FitCards()
        {
            render.Columns = render.Size.X >= (_language.IsChinese ? 300 : 440) ? 4 : 2;
            screen.Columns = screen.Size.X >= (_language.IsChinese ? 220 : 300) ? 3 : 1;
        }
        render.Resized += FitCards;
        _refreshChoices.Add(FitCards);
        var details = Section("Display details");

        void Card(GridContainer grid, string title, string caption, string icon,
            Func<LaunchOptions, bool> matches, Func<LaunchOptions, LaunchOptions> select, Action customize = null)
        {
            var button = LauncherButton("");
            button.CustomMinimumSize = new Vector2(44, 86);
            button.Icon = TileIcon(icon);
            button.IconAlignment = HorizontalAlignment.Center;
            button.VerticalIconAlignment = VerticalAlignment.Top;
            button.AddThemeFontSizeOverride("font_size", 14);
            button.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            grid.AddChild(button);
            button.Pressed += () => {
                if (LauncherBusy) return;
                if (customize != null) { customize(); return; }
                _displayOptions = select(_displayOptions);
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => {
                bool active = matches(_displayOptions);
                button.Text = L(title) + "\n" + L(caption);
                PaintButton(button, selected: active);
                var fill = CardStyle(new Color(active ? "#1e342a" : "#292f3e"), 12, 4);
                fill.BorderColor = active ? new Color("#527963") : fill.BgColor;
                button.AddThemeStyleboxOverride("normal", fill);
                button.AddThemeStyleboxOverride("hover", fill);
            });
        }
        // Only change the settings described by each group. Keep unrelated launch options intact.
        int RenderIndex(LaunchOptions o) => (o.NativeGraphics, o.HighFps, o.PowerSaving) switch {
            (false, false, false) => 0, (true, false, false) => 1, (false, false, true) => 2, _ => 3
        };
        Card(render, "Recommended", "Balanced", "Sparkle", o => RenderIndex(o) == 0,
            o => o with { NativeGraphics = false, HighFps = false, PowerSaving = false });
        Card(render, "Quality", "Native clarity", "Display", o => RenderIndex(o) == 1,
            o => o with { NativeGraphics = true, HighFps = false, PowerSaving = false });
        Card(render, "Economy", "Thermal limits", "System", o => RenderIndex(o) == 2,
            o => o with { NativeGraphics = false, HighFps = false, PowerSaving = true });

        var rows = new GridContainer { Name = "DisplayRows" };
        rows.AddThemeConstantOverride("h_separation", 10);
        rows.AddThemeConstantOverride("v_separation", 8);
        rows.Resized += () => rows.Columns = rows.Size.X >= 690 ? 2 : 1;
        details.AddChild(rows);
        HBoxContainer Row(string title, string icon)
        {
            var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            panel.AddThemeStyleboxOverride("panel", CardStyle(new Color("#292f3e"), 12, 7));
            rows.AddChild(panel);
            var line = new HBoxContainer { CustomMinimumSize = new Vector2(0, 44) };
            panel.AddChild(line);
            line.AddChild(new TextureRect { Texture = TileIcon(icon), StretchMode = TextureRect.StretchModeEnum.KeepCentered });
            var label = DashboardLabel("", 15);
            label.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            _launcherHeadings.Add((label, title));
            line.AddChild(label);
            return line;
        }
        OptionButton Picker(string title, string icon, string[] values, Func<LaunchOptions, int> index,
            Func<LaunchOptions, int, LaunchOptions> edit)
        {
            var menu = new OptionButton { FitToLongestItem = false, Flat = true, Name = title + "Picker",
                CustomMinimumSize = new Vector2(0, 44), SizeFlagsHorizontal = SizeFlags.ExpandFill,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
            menu.AddThemeColorOverride("font_color", AccentColor);
            menu.AddThemeFontSizeOverride("font_size", 14);
            foreach (string value in values) menu.AddItem(L(value));
            Row(title, icon).AddChild(menu);
            menu.ItemSelected += i => {
                if (!LauncherBusy) _displayOptions = edit(_displayOptions, (int)i);
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => {
                for (int i = 0; i < values.Length; i++) menu.SetItemText(i, L(values[i]));
                menu.Select(index(_displayOptions));
            });
            return menu;
        }
        void ReadOnly(string title, string icon, Func<string> read)
        {
            var value = DashboardLabel("", 14, MutedColor);
            value.HorizontalAlignment = HorizontalAlignment.Right;
            value.SizeFlagsHorizontal = SizeFlags.ExpandFill;
            Row(title, icon).AddChild(value);
            _refreshChoices.Add(() => value.Text = read());
        }
        var quality = Picker("Graphics", "Display", new[] { "Balanced", "Native clarity" },
            o => o.NativeGraphics ? 1 : 0, (o,i) => o with { NativeGraphics = i == 1 });
        Picker("Frame limit", "Frame performance", new[] { "Keep default", "60 FPS" },
            o => o.HighFps ? 1 : 0, (o,i) => o with { HighFps = i == 1 });
        var limits = LauncherSwitch(false);
        Row("Idle and thermal limits", "System").AddChild(limits);
        limits.Toggled += on => {
            if (!LauncherBusy) _displayOptions = _displayOptions with { PowerSaving = on };
            RefreshLaunchSummary();
        };
        _refreshChoices.Add(() => limits.SetPressedNoSignal(_displayOptions.PowerSaving));
        Card(render, "Custom", "Adjust", "Settings", o => RenderIndex(o) == 3, null, quality.GrabFocus);

        if (SupportsTabletLayout)
        {
            var layouts = Enum.GetValues<GameLayout>();
            Picker("Aspect", "Display", Array.ConvertAll(layouts, layout => layout switch {
                GameLayout.Tablet4By3 => "4:3", GameLayout.Wide16By9 => "16:9", _ => "Auto"
            }), o => Array.IndexOf(layouts, o.Layout), (o,i) => o with { Layout = layouts[i] });
        }
        var input = Picker("Input", "Controls", new[] { "Original input", "Touch assist" },
            o => o.TouchAssist ? 1 : 0, (o,i) => o with { TouchAssist = i == 1 });
        int[] scales = { 100, 120, 140 };
        var reader = Picker("Reader", "Text", Array.ConvertAll(scales, scale => scale + "%"),
            o => Array.IndexOf(scales, o.ReaderScale), (o,i) => o with { ReaderScale = scales[i] });
        _refreshChoices.Add(() => reader.Disabled = !_displayOptions.TouchAssist);
        Card(screen, "Original", "Original input", "Display", o => !o.TouchAssist,
            o => o with { TouchAssist = false });
        Card(screen, "Mobile", "Reader 120%", "Controls", o => o.TouchAssist && o.ReaderScale == 120,
            o => o with { TouchAssist = true, ReaderScale = 120 });
        Card(screen, "Custom", "Adjust", "Settings", o => o.TouchAssist && o.ReaderScale != 120, null, input.GrabFocus);
        ReadOnly("Base resolution", "Display", () =>
            SupportsTabletLayout && _displayOptions.Layout == GameLayout.Tablet4By3 ? "1680 × 1260" : "1920 × 1080");
        ReadOnly("Orientation", "Controls", () => L(SupportsTabletLayout ? "System" : "Landscape"));
        string driver = RenderingServer.GetCurrentRenderingDriverName();
        ReadOnly("Renderer", "Versions", () => driver == "metal" ? "Metal" : string.IsNullOrEmpty(driver) ? "—" : driver);
        ReadOnly("MSAA", "System", () => L("Off"));
        ReadOnly("VSync", "Frame performance", () => DisplayServer.WindowGetVsyncMode() switch {
            DisplayServer.VSyncMode.Disabled => L("off"), DisplayServer.VSyncMode.Enabled => L("on"),
            _ => DisplayServer.WindowGetVsyncMode().ToString()
        });
        SettingsHint(details, "Reader size applies to touch previews only.");
        AddPresetLink(display);
    }

    private readonly List<Action> _refreshChoices = new();

    private void SettingsHint(Container parent, string title)
    {
        var label = DashboardLabel("", 15, MutedColor);
        _launcherHeadings.Add((label, title));
        parent.AddChild(label);
    }

    private void AddPresetLink(Container parent)
    {
        SettingsHint(parent, "Changes apply to the next launch. Save a preset to keep them.");
        HomeAction(parent, "Launch presets", ShowLaunchConfigs);
    }

    private VBoxContainer SettingsSection(Container parent, string title, string caption, string icon)
    {
        var body = DashboardCard(parent, "");
        var style = CardStyle(new Color("#1f2330"), 18, 12);
        style.BorderColor = new Color("#535a6b");
        body.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", style);
        var header = new HBoxContainer();
        header.AddThemeConstantOverride("separation", 10);
        body.AddChild(header);
        var badge = new PanelContainer { CustomMinimumSize = new Vector2(46, 46), SizeFlagsVertical = SizeFlags.ShrinkCenter };
        badge.AddThemeStyleboxOverride("panel", CardStyle(new Color("#1d5035"), 23));
        badge.AddChild(new TextureRect { Texture = TileIcon(icon), StretchMode = TextureRect.StretchModeEnum.KeepCentered });
        header.AddChild(badge);
        Describe(header, title, caption, 19);
        return body;
    }

    private void Describe(Container parent, string title, string caption, int size)
    {
        var text = LauncherColumn();
        text.AddThemeConstantOverride("separation", 3);
        parent.AddChild(text);
        var label = DashboardLabel("", size);
        text.AddChild(label);
        _launcherHeadings.Add((label, title));
        if (caption.Length > 0) SettingsHint(text, caption);
    }

    private void SettingsRow(Container parent, string title, string caption, string icon, Button widget, Func<LaunchOptions,bool> enabled = null)
    {
        var panel = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        panel.AddThemeStyleboxOverride("panel", CardStyle(new Color("#292f3e"), 14, 10));
        parent.AddChild(panel);
        var line = new HBoxContainer { CustomMinimumSize = new Vector2(0, 46) };
        line.AddThemeConstantOverride("separation", 8);
        panel.AddChild(line);
        line.AddChild(new TextureRect { Texture = TileIcon(icon), StretchMode = TextureRect.StretchModeEnum.KeepCentered });
        Describe(line, title, caption, 16);
        line.AddChild(widget);
        if (enabled == null) return;
        _refreshChoices.Add(() => {
            widget.Disabled = !enabled(_displayOptions);
            panel.Modulate = widget.Disabled ? new Color(1, 1, 1, 0.62f) : Colors.White;
        });
    }

    private void BuildControlSettings()
    {
        var controls = SettingsGroup(LauncherSettings.Controls, "");
        controls.GetParent<PanelContainer>().AddThemeStyleboxOverride("panel", CardStyle(Colors.Transparent, 0));

        var input = SettingsSection(controls, "Input", "Choose how to play.", "Controls");
        var modes = new HBoxContainer { Name = "InputChoices" };
        modes.AddThemeConstantOverride("separation", 8);
        input.AddChild(modes);
        foreach (bool touch in new[] { true, false })
        {
            var button = LauncherButton("");
            button.Icon = TileIcon(touch ? "Controls" : "Gamepad");
            button.IconAlignment = HorizontalAlignment.Center;
            button.VerticalIconAlignment = VerticalAlignment.Top;
            button.CustomMinimumSize = new Vector2(44, 92);
            button.AutowrapMode = TextServer.AutowrapMode.WordSmart;
            button.AddThemeFontSizeOverride("font_size", 15);
            modes.AddChild(button);
            button.Pressed += () => {
                if (LauncherBusy) return;
                _displayOptions = _displayOptions with { TouchAssist = touch };
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => {
                button.Text = touch ? L("Touch optimized") + "\n" + L("Confirm and preview")
                    : L("Original input") + "\n" + L("Gamepad or mouse");
                bool active = _displayOptions.TouchAssist == touch;
                PaintButton(button, selected: active);
                var fill = CardStyle(new Color(active ? "#1e342a" : "#292f3e"), 12, 6);
                fill.BorderColor = active ? new Color("#527963") : fill.BgColor;
                button.AddThemeStyleboxOverride("normal", fill);
                button.AddThemeStyleboxOverride("hover", fill);
            });
        }
        var details = SettingsSection(controls, "Touch details", "Original input keeps these options inactive.", "Settings");
        var rows = new GridContainer { Name = "TouchRows" };
        rows.AddThemeConstantOverride("h_separation", 10);
        rows.AddThemeConstantOverride("v_separation", 8);
        rows.Resized += () => rows.Columns = rows.Size.X >= 690 ? 2 : 1;
        details.AddChild(rows);
        void Toggle(Container parent, string title, string caption, string icon,
            Func<LaunchOptions,bool> read, Func<LaunchOptions,bool,LaunchOptions> set)
        {
            var toggle = LauncherSwitch(false);
            SettingsRow(parent, title, caption, icon, toggle, o => parent != rows || o.TouchAssist);
            toggle.Toggled += on => {
                if (!LauncherBusy) _displayOptions = set(_displayOptions, on);
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => toggle.SetPressedNoSignal(read(_displayOptions)));
        }
        void Picker(string title, string icon, int[] values, string unit, Func<LaunchOptions,int> read,
            Func<LaunchOptions,int,LaunchOptions> set, Func<LaunchOptions,bool> enabled)
        {
            var menu = new OptionButton { Flat = true, SizeFlagsVertical = SizeFlags.ShrinkCenter,
                CustomMinimumSize = new Vector2(0, 44) };
            menu.AddThemeColorOverride("font_color", AccentColor);
            foreach (int value in values) menu.AddItem(value + unit, value);
            SettingsRow(rows, title, "", icon, menu, enabled);
            menu.ItemSelected += i => {
                if (!LauncherBusy) _displayOptions = set(_displayOptions, values[(int)i]);
                RefreshLaunchSummary();
            };
            _refreshChoices.Add(() => menu.Select(menu.GetItemIndex(read(_displayOptions))));
        }
        Toggle(rows, "Confirm reward cards", "Use the game’s checkmark to take a card.", "Confirm",
            o => o.ConfirmCards, (o,b) => o with { ConfirmCards = b });
        Toggle(rows, "Confirm shop relics", "Review the relic before paying.", "Confirm",
            o => o.ConfirmRelics, (o,b) => o with { ConfirmRelics = b });
        Toggle(rows, "Card tap and hold", "Tap a hand card to preview. Hold and release for details.", "Controls",
            o => o.CardGestures, (o,b) => o with { CardGestures = b });
        Toggle(rows, "Two-finger inspect", "Hold a hand card, tap with another finger, then release to read.", "Gesture",
            o => o.TwoFingerReader, (o,b) => o with { TwoFingerReader = b });
        Picker("Hold duration", "Controls", new[] { 350, 500, 750 }, " ms", o => o.HoldMs,
            (o,i) => o with { HoldMs = i }, o => o.TouchAssist && o.CardGestures);
        Picker("Reader", "Text", new[] { 100, 120, 140 }, "%", o => o.ReaderScale,
            (o,i) => o with { ReaderScale = i }, o => o.TouchAssist);
        Toggle(controls, "Built-in quick restart", "Single-player pause menu. External QuickRestart takes priority.",
            "System", o => o.BuiltinRestart, (o,b) => o with { BuiltinRestart = b });
        AddPresetLink(controls);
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
        _snapshotSummary.Text = string.Format(L("Snapshots: {0}/5"), _snapshotCount) +
            (_snapshotCount == 0 ? "" : "\n" + _latestSnapshot + (_snapshotFiles < 0 ? "" : " · " + string.Format(L("{0} files"), _snapshotFiles)));
        _saveNotice.Text = _language.Detail(_saveMessage);
        _saveNotice.Visible = _saveNotice.Text.Length != 0;
        _saveSelection.Text = selected
            ? _profiles.GetItemText(_profiles.Selected) + "\n" + L("Starting the game will ask before restoring this backup.")
            : L(ModLab ? "Separate Mod Lab saves" : "Current save");
    }

    private void SelectLauncherTab(Button selected)
    {
        _tabProgress = null;
        _dashboard.Visible = selected == _homeTab;
        _settingsPage.Visible = selected == _settingsTab;
        _modsPage.Visible = selected == _modsTab;
        _versionsPage.Visible = selected == _versionsTab;
        foreach (var tab in new[] { _homeTab, _modsTab, _versionsTab, _settingsTab })
            PaintButton(tab, selected: tab == selected);
        _homeScroll.ScrollVertical = 0;
    }

    // Re-read installed files on entry and after a picker or background operation.
    private VBoxContainer RefreshFileTab(VBoxContainer page, Button tab, string title)
    {
        foreach (var child in page.GetChildren())
        {
            page.RemoveChild(child);
            child.QueueFree();
        }
        page.AddChild(DashboardLabel(L(title), 28));
        var content = LauncherColumn();
        page.AddChild(content);
        SelectLauncherTab(tab);
        return content;
    }

    private void ShowTabProgress(VBoxContainer content)
    {
        content.Hide();
        _tabProgress = DashboardLabel("", 16, AccentColor);
        content.GetParent().AddChild(_tabProgress);
        _homeScroll.ScrollVertical = 0;
    }

    private void ShowDashboard()
    {
        if (_tabProgress == null) SelectLauncherTab(_homeTab);
    }

    private void ShowSettings(LauncherSettings section)
    {
        if (LauncherBusy) return;
        SelectLauncherTab(_settingsTab);
        for (int i = 0; i < _settingsGroups.Length; i++)
        {
            bool active = i == (int)section;
            _settingsGroups[i].Visible = active;
            var tab = _settingsTabs[i];
            PaintButton(tab, selected: active);
            tab.AddThemeFontSizeOverride("font_size", _language.IsChinese ? 16 : 13);
            var fill = CardStyle(active ? new Color("#292f3e") : LauncherBackground, 0, 3);
            fill.BorderColor = new Color("#616879");
            if (i == 0) fill.CornerRadiusTopLeft = fill.CornerRadiusBottomLeft = 22;
            if (i == _settingsTabs.Length - 1) fill.CornerRadiusTopRight = fill.CornerRadiusBottomRight = 22;
            tab.AddThemeStyleboxOverride("normal", fill);
            tab.AddThemeStyleboxOverride("hover", fill);
        }
        RefreshSaveSettings();
        foreach (var refresh in _refreshChoices) refresh();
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

    private static CheckButton LauncherSwitch(bool selected)
    {
        var button = new CheckButton { ButtonPressed = selected, CustomMinimumSize = new Vector2(56, 44),
            SizeFlagsVertical = SizeFlags.ShrinkCenter };
        foreach (bool on in new[] { true, false })
        {
            using var image = new Image();
            string track = on ? "#a5d4bb" : "#515769";
            string thumb = on ? "#003921" : "#d5d9e4";
            string svg = $"<svg xmlns='http://www.w3.org/2000/svg' width='50' height='30'><rect width='50' height='30' rx='15' fill='{track}'/><circle cx='{(on ? 35 : 15)}' cy='15' r='12' fill='{thumb}'/></svg>";
            if (image.LoadSvgFromString(svg) == Error.Ok)
                button.AddThemeIconOverride(on ? "checked" : "unchecked", ImageTexture.CreateFromImage(image));
        }
        return button;
    }

    private static Texture2D TileIcon(string action)
    {
        string path = action switch {
            "Players" => "M16 8A4 4 0 1 1 8 8A4 4 0 1 1 16 8 M5 20Q5 14 12 14Q19 14 19 20Z M3 9V10M21 9V10M2 18V16L4 14M22 18V16L20 14",
            "SaveDisk" => "M4 3H17L21 7V21H3V3Z M7 3V9H16V3 M15 15A3 3 0 1 1 9 15A3 3 0 1 1 15 15",
            "Camera" => "M3 7H7L9 4H15L17 7H21V20H3Z M16 13A4 4 0 1 1 8 13A4 4 0 1 1 16 13",
            "Transfer" => "M3 8H20L15 3 M21 16H4L9 21",
            "Gamepad" => "M7 6H17Q20 6 21 11L22 17Q22 21 18 18L15 15H9L6 18Q2 21 2 17L3 11Q4 6 7 6Z M6 11H10M8 9V13M15 12H15.5M18 10H18.5",
            "Confirm" => "M22 12A10 10 0 1 1 2 12A10 10 0 1 1 22 12 M7 12L11 16L17 9",
            "Gesture" => "M3 5Q13 1 6 12T13 13Q22 3 20 14Q18 23 14 19T22 13",
            "Sparkle" => "M10 3L12 10L19 12L12 14L10 21L8 14L1 12L8 10Z M19 2V8M16 5H22",
            "Text" => "M3 6V4H15V6M9 4V20 M14 11H22M18 11V20",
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
