using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Godot;

public partial class ManagedProbe : Control
{
    [Signal] public delegate void VerifiedEventHandler(int value);
    private Label _status, _output;
    private Control _scene;
    private int _calls, _received;
    private readonly bool[] _mounted = new bool[2];
    private IntPtr _request;
    private static ManagedProbe _active;
    private int _moves;
    private readonly RoundTrip _round = new();
    private string _proxy = "SKIP";
    private ScrollContainer _homeScroll;
    private VBoxContainer _diagnostics;
    private Label _diagnosticStatus;

    // Godot generates managed dispatch for compatible script methods. Native-only
    // entry points must live on a non-Godot type to avoid direct calls (CS8901).
    private static class NativeCallbacks
    {
        [UnmanagedCallersOnly]
        internal static int MoveLabel(int x)
        {
            try
            {
                var host = _active;
                if (host == null || host._output == null || !host._output.IsInsideTree() ||
                    ++host._moves != 1 || (x != 32 && x != 96)) return -1;
                // The DLL chooses x. Only the host owns the scene and its script.
                try
                {
                    host._round.Run(host, x, typeof(ManagedProbe).Assembly);
                    host._proxy = "OK";
                    host.RecordRound(x, "ERX OK id=" + host._round.LastId);
                }
                catch (Exception ex)
                {
                    host._proxy = "FAIL " + host._round.Stage;
                    host.RecordRound(x, host._proxy + " " + ex);
                }
                var label = host._output;
                label.Position = new Vector2(x, label.Position.Y);
                return label.Position.X == x ? x : -2;
            }
            catch { return -3; }
        }
    }

    private void RecordRound(int x, string result)
    {
        string line = $"{Lab.Label} HOST PROXY X={x} {result}";
        GD.Print(line);
        try
        {
            var folder = System.Environment.GetFolderPath(System.Environment.SpecialFolder.MyDocuments);
            if (string.IsNullOrEmpty(folder)) throw new IOException("Documents unavailable");
            System.IO.File.AppendAllText(Path.Combine(folder, "Airspire-Round.txt"), line + "\n");
        }
        catch (Exception e) { GD.Print("Round log unavailable " + e.Message); }
    }

    public override unsafe void _Ready()
    {
        _language.Load();
        _modLabState = ReadModLabState();
        var window = GetTree().Root;
        if (OS.HasFeature("ios"))
        {
            window.ContentScaleSize = SupportsTabletLayout ? new Vector2I(1024, 768) : new Vector2I(375, 310);
            window.ContentScaleAspect = Window.ContentScaleAspectEnum.Expand;
        }
        _status = GetNode<Label>("Status");
        RemoveChild(_status);
        _status.SetAnchorsAndOffsetsPreset(LayoutPreset.TopLeft);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _status.AddThemeFontSizeOverride("font_size", 15);
        LoadLastGameCheck();
        BuildLauncher();
        Resized += LayoutLauncher;
        Callable.From(LayoutLauncher).CallDeferred();

        _launchProfiles = new LaunchProfiles(ProjectSettings.GlobalizePath("user://Airspire-launch.cfg"));
        try { _launchProfiles.Load(); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            _launchConfigMessage = "Using Default.\n" + ex.Message;
        }
        ApplyLaunchOptions(_launchProfiles.Active.Options);
        var tools = new HFlowContainer();
        _diagnostics.AddChild(tools);
        AddRun(tools, "A", 8);
        AddRun(tools, "B", 9);
        AddCode(tools, "PE", 2);
        AddCode(tools, "Types", 3);
        AddCode(tools, "Mono", 4);
        AddCode(tools, "Steam", 5);
        AddCode(tools, "Map", 6);
        AddCode(tools, "Unified", 9);
        _packButton = LauncherButton("Mount PCK");
        _packButton.Pressed += () =>
        {
            if (_packAttempted) _nativeLab?.Call("toggle_assets");
            else BeginScan(true);
        };
        tools.AddChild(_packButton);
        _diagnosticStatus = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart, Visible = false };
        _diagnostics.AddChild(_diagnosticStatus);
        RefreshLanguage();
        Verified += Receive;
        foreach (var flag in new[] { _delayDraw, _noParticles, _noBackground, _warm, _preload, _performanceHudToggle })
            flag.Toggled += _ => RefreshLaunchSummary();
        _preloadLimit.ItemSelected += _ => RefreshLaunchSummary();
        if (System.IO.File.Exists(Path.Combine(Path.GetDirectoryName(OS.GetExecutablePath())!, "Native.pck")))
        {
            var lab = GD.Load<GDScript>("res://NativeLab.gd").Call("new").AsGodotObject() as Node;
            if (lab is Control nativeControls)
            {
                _nativeLab = lab;
                _diagnostics.AddChild(nativeControls);
                var engine = NativeLibrary.Load("@executable_path/Frameworks/AirspireEngine.framework/AirspireEngine");
                _footprint = NativeLibrary.GetExport(engine, "airspire_footprint");
                NativeLibrary.TryGetExport(engine, "airspire_available_memory", out _available);
                if (OS.GetName() == "iOS" && NativeLibrary.TryLoad("/usr/lib/libSystem.B.dylib", out var system))
                    NativeLibrary.TryGetExport(system, "malloc_zone_pressure_relief", out _relief);
                NativeLibrary.TryGetExport(engine, "airspire_thermal_state", out _thermalState);
                _sampleBoot = NativeLibrary.GetExport(engine, "airspire_sample_boot_memory");
                var check = (delegate* unmanaged<IntPtr>)NativeLibrary.GetExport(engine, "airspire_audio_missing");
                var missing = Marshal.PtrToStringAnsi(check()) ?? "";
                lab.Call("configure", Lab.Label, missing);
            }
        }
    }

    private static ScrollContainer LauncherScroll(bool followFocus = false) => new() {
        HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled,
        FollowFocus = followFocus, ScrollDeadzone = 8
    };

    private static VBoxContainer LauncherColumn()
    {
        var column = new VBoxContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
        column.AddThemeConstantOverride("separation", 10);
        return column;
    }

    private static Button LauncherButton(string title) => new() {
        Text = title, CustomMinimumSize = new Vector2(44, 44), SizeFlagsHorizontal = SizeFlags.ExpandFill
    };

    private void OpenLauncherPage(AcceptDialog page, VBoxContainer content, int width, int height, Node owner = null)
    {
        var scroll = LauncherScroll(followFocus: true);
        scroll.Name = "PageScroll";
        scroll.AddChild(content);
        page.AddChild(scroll);
        page.GetOkButton().CustomMinimumSize = new Vector2(88, 44);
        (owner ?? this).AddChild(page);

        Rect2I Bounds()
        {
            var safe = TouchAssist.SafeGameplayArea(GetTree().Root).Grow(-16);
            safe.Position += new Vector2(0, 20);
            safe.Size -= new Vector2(0, 20);
            var size = new Vector2(Mathf.Min(width, safe.Size.X), Mathf.Min(height, safe.Size.Y)).Floor();
            return new Rect2I((Vector2I)(safe.GetCenter() - size * 0.5f).Floor(), (Vector2I)size);
        }
        void ResizePage()
        {
            var bounds = Bounds();
            page.MinSize = bounds.Size;
            page.Size = bounds.Size;
            page.Position = bounds.Position;
        }
        Resized += ResizePage;
        page.TreeExited += () => Resized -= ResizePage;
        var initialBounds = Bounds();
        page.MinSize = initialBounds.Size;
        page.Popup(initialBounds);
    }

    private Node _nativeLab;
    private IntPtr _footprint, _available, _sampleBoot;
    private unsafe long ReadFootprint() => ((delegate* unmanaged<long>)_footprint)();

    private void EnableAssets()
    {
        if (_nativeLab == null)
        {
            _status.Text += "\nResources require native_plugins";
            return;
        }
        _nativeLab.Call("enable_assets", Callable.From<long>(ReadFootprint));
        _resourcesEnabled = true;
        _packButton.Text = L("Resources");
        _packButton.Disabled = false;
    }

    public Func<bool> WatchStartup;
    public bool BootVerified { get; private set; }
    private bool _bootScan;
    private ulong _launchRequested, _bootStart, _nextSample;
    private BootLogger _bootLog;
    public bool EssentialsLoaded => _bootLog?.EssentialsLoaded == true;
    private ulong _menuStart, _nextMenuSample;
    private long _sampleHigh;
    private Label _bootStatus;
    private System.Collections.Generic.IEnumerator<string> _textures;
    private DisplayServer.ScreenOrientation? _launcherOrientation;

    private bool _proofNeedsRestart;

    private void BeginBoot()
    {
        if (LauncherBusy) return;
        if (_proofNeedsRestart)
        {
            ShowHomeStatus(L("Restart Mod Lab before starting the game."));
            return;
        }
        if (HasDllMods && !HasCurrentProof())
        {
            ShowHomeStatus(L("Run this build's Harmony probe successfully, then restart Mod Lab."));
            return;
        }
        if (InputCheck.InputIssues(OS.GetEnvironment("AIRSPIRE_DOCUMENTS")).Count != 0)
        {
            ShowHomeStatus();
            return;
        }
        if (!HasMods) { StartBootScan(); return; }

        // Validate the final combination once, off the UI thread, before mounting anything.
        string root = ProjectSettings.GlobalizePath("user://");
        string bundle = Path.GetDirectoryName(OS.GetExecutablePath());
        string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        bool library = BaseLibSelected, quick = DllModPairSelected;
        var extra = PortableSelection;
        var textures = new System.Collections.Generic.List<string>(_textureMods);
        foreach (string name in extra)
        {
            string reason = DllModAudit.HoldReason(name);
            if (reason.Length == 0) continue;
            _modMessage = DllModAudit.PortableId(name) + " · " + L(reason);
            ShowMods();
            return;
        }
        StartLocalOperation(() => {
            ModCompatibility.Begin(root, library, quick, extra, textures);
            try
            {
                LocalMods.CheckSelection(root, textures);
                if (library || extra.Length > 0)
                {
                    var plan = new System.Collections.Generic.List<DllModAudit.RuntimeModule>();
                    if (library) plan.AddRange(DllModAudit.ReadPair(DllModAudit.PairPath(root), quick));
                    ModCompatibility.Advance(root, "dependencies");
                    plan.AddRange(DllModAudit.ResolvePortable(root, extra, library, quick, true));
                    DllModAudit.CheckRuntime(plan.ToArray(), DllModAudit.GameInventory(documents), bundle);
                }
                ModCompatibility.Advance(root, "ready");
            }
            catch (Exception ex) { ModCompatibility.Fail(root, ex); throw; }
            return "";
        }, _ => {
            _returnToMods = false;
            _modMessage = "";
            StartBootScan();
        }, modOperation: true);
        _localFailureLabel = library || extra.Length > 0 ? "Mod dependency check failed" : "Check texture conflicts or package limits.";
    }

    private void StartBootScan()
    {
        if (_nativeLab == null || !_nativeLab.Call("hide_assets_if_idle").AsBool() || _packAttempted)
        {
            _status.Text = L("Boot needs native plugins and a clean launch. Restart app.");
            return;
        }
        _launchRequested = Time.GetTicksMsec();
        _bootScan = true;
        BeginScan(true);
    }

    // Also used by the desktop integration check after the same hash scan.
    public void RestoreGameRelease(string docs, System.Reflection.Assembly game) =>
        _bootLog.Milestone(InputCheck.RestoreRelease(docs, game));

    public void PrepareBoot(string docs, Node lab)
    {
        string path = Path.Combine(docs, "Airspire-Boot.txt");
        System.IO.File.AppendAllText(path, $"\n{DateTime.UtcNow:O} {Lab.Label} START\n");
        _bootLog = new BootLogger { LogFile = path };
        OS.AddLogger(_bootLog);
        LogDisplay("launcher");
        if (_lastInputScanMs>=0) _bootLog.Write($"VERIFY full SHA-256 background ms={_lastInputScanMs}");
        var data = ProjectSettings.GlobalizePath("user://");
        _bootLog.Write(LabProfile.HasDefault(data) ? "PROFILE resume default" : "PROFILE new default");
        string plugins = lab.Call("boot_plugins").AsString();
        if (plugins != "OK") throw new InvalidDataException("PLUGINS " + plugins);
        _bootLog.Write("PLUGINS registered");
        if (Godot.FileAccess.FileExists("res://scenes/game.tscn") ||
            !ProjectSettings.LoadResourcePack(Path.Combine(docs,"Game",InputCheck.Names[2]),false))
            throw new InvalidDataException("GAME MOUNT");
        _bootLog.Write("PACK mounted after file verification");
        BootVerified = true;
    }

    private OptionButton _profiles;
    private Button _localFiles;
    private Task<string> _localOperation;
    private Action<string> _onLocalSuccess;
    private string _localFailureLabel;
    private bool _returnToMods;
    private string _modMessage = "";
    private readonly System.Collections.Generic.List<string> _textureMods = new();
    private string _launchMod;
    public string[] PortableSelection { get; private set; } = Array.Empty<string>();
    public bool HasDllMods => BaseLibSelected || PortableSelection.Length > 0;
    private bool HasMods => HasDllMods || _textureMods.Count != 0;
    private const string BaseOnly = "BaseLib";
    public bool DllModPairSelected => ModLab && _launchMod == DllModAudit.PairName;
    public bool BaseLibSelected => ModLab && (_launchMod == BaseOnly || DllModPairSelected);
    public bool RecordSceneCosts => _displayOptions.RecordFrames && BaseLibSelected;
    public string FailedRegistration => _bootLog?.FailedRegistration;
    public bool PatchAccessFailed => _bootLog?.PatchAccessFailed == true;
    public bool FastModStartup => _displayOptions.FastModStartup;
    public bool BuiltinRestart => _displayOptions.BuiltinRestart && !DllModPairSelected &&
        !Array.Exists(PortableSelection, name => DllModAudit.PortableId(name) == "QuickSL");
    public bool ChineseRestart => _language.IsChinese;
    public void RestartTrace(string message)
    {
        _bootLog.Milestone(message);
        if (TrackRooms && message is "RESTART before-cleanup" or "RESTART after-cleanup" or "RESTART completed")
        {
            try
            {
                RoomSnapshot(message.Substring(8));
                if (message == "RESTART after-cleanup" && _displayOptions.RoomMemory &&
                    _roomPolicy.AfterCleanup(Time.GetTicksMsec(), BootAvailable()))
                    RequestRoomCollection();
            }
            catch (Exception e) { DisableRoomTracking(e); }
        }
    }
    private int _modLabState;
    private bool ModLab => _modLabState == 1;

    private static unsafe int ReadModLabState()
    {
        if (!OS.HasFeature("ios")) return OS.GetEnvironment("AIRSPIRE_MOD_LAB") == "1" ? 1 : 0;
        if (!NativeLibrary.TryLoad("@executable_path/Frameworks/AirspireEngine.framework/AirspireEngine", out var engine)) return 0;
        try
        {
            if (!NativeLibrary.TryGetExport(engine, "airspire_mod_lab", out var check)) return 0;
            return ((delegate* unmanaged<int>)check)();
        }
        finally { NativeLibrary.Free(engine); }
    }
    private LaunchProfiles _launchProfiles;
    private LaunchOptions _displayOptions = LaunchOptions.Default;
    private readonly LauncherLanguage _language = new();
    private readonly System.Collections.Generic.List<(Button Button, string English)> _homeLabels = new();
    private OptionButton _languageChoice;
    private Button _presets;
    private string _launchConfigMessage = "";
    private string _localMessage = "";
    private string _saveMessage = "";
    private const string CheckRecord = "user://Airspire-game-check.cfg";
    private (bool Passed, DateTimeOffset Time)? _lastGameCheck;
    private bool _returnToFiles;

    private void LoadLastGameCheck()
    {
        var record = new ConfigFile();
        if (!Godot.FileAccess.FileExists(CheckRecord) || record.Load(CheckRecord) != Error.Ok) return;
        var date = record.GetValue("verification", "timestamp", "").AsString();
        if (DateTimeOffset.TryParseExact(date, "O", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var timestamp))
            _lastGameCheck = (record.GetValue("verification", "passed", false).AsBool(), timestamp);
    }

    private string LastGameCheck => _lastGameCheck is { } check
        ? L(check.Passed ? "SHA-256 passed (3/3)" : "Failed") + "   " + check.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        : L("Pending");

    private void RecordGameCheck(bool passed)
    {
        var timestamp = DateTimeOffset.UtcNow;
        _lastGameCheck = (passed, timestamp);
        var record = new ConfigFile();
        record.SetValue("verification", "timestamp", timestamp.ToString("O"));
        record.SetValue("verification", "passed", passed);
        if (record.Save(CheckRecord) != Error.Ok) GD.Print("Could not save game check history");
    }

    private void ShowHomeStatus(string detail = "")
    {
        string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        var issues = InputCheck.InputIssues(documents);
        _canStartGame = issues.Count == 0;
        _startGame.Text = L(_canStartGame ? "Start" : "Import game files");
        _gameVersion.Text = L(InputCheck.CurrentVersion(documents));
        RefreshUnlockAction();
        _status.Text = _canStartGame
            ? L("Required files present") + "\n" + L("Last full check") + "   " + LastGameCheck
            : _language.Detail(string.Join("\n", issues));
        if (detail.Length > 0) _status.Text += "\n" + detail;
        if (_modLabState < 0) _status.Text += "\n" + L("Mod Lab requires a separate app identifier.");
        _homeMod.Text = ModLab
            ? L("Next launch Mod") + "\n" + LaunchModLabel()
            : L("Available in Mod Lab");
        _homeSave.Text = (ModLab ? L("Separate Mod Lab saves") : L("Current save")) +
                         "\n" + string.Format(L("Save backups: {0}"), _profiles.ItemCount - 1);
        _homePreset.Text = LaunchConfigurationLabel();
        foreach (var refresh in _refreshChoices) refresh();
    }

    private string L(string english) => _language.Get(english);
    private string LaunchModLabel()
    {
        if (!HasMods) return L("Off");
        var labels = _textureMods.ConvertAll(name => name[..^21]);
        if (BaseLibSelected) labels.Insert(0, DllModPairSelected ? DllModAudit.PairTitle : "BaseLib 3.4.10");
        foreach (string name in PortableSelection) labels.Add(DllModAudit.PortableId(name));
        return string.Join(" + ", labels);
    }

    private static string ModRecord => ProjectSettings.GlobalizePath("user://Airspire-last-mod-start.txt");
    private string _lastModStage;
    public void RecordModStage(string stage)
    {
        if (!ModLab || !HasMods) return;
        _bootLog?.Milestone("MOD STAGE " + stage);
        try
        {
            var path = ModRecord;
            string root = Path.GetDirectoryName(path);
            if (stage == "Starting") ModCompatibility.Begin(root, BaseLibSelected, DllModPairSelected, PortableSelection, _textureMods);
            else if (stage.EndsWith(" protocol rollback", StringComparison.Ordinal))
                ModCompatibility.ProtocolRollback(root, stage[..^" protocol rollback".Length]);
            else if (stage.EndsWith(" not loaded", StringComparison.Ordinal))
                ModCompatibility.Fail(root, new InvalidDataException(), stage[..^11]);
            else ModCompatibility.Advance(root, stage switch
            {
                "Checking DLL selection" => "dependencies", "DLL selection staged" => "startup",
                "Checking models" => "models", "Checking scene" => "scene",
                "Checking patches" or "Patches incomplete" => "patches", "Menu reached" => "menu", _ => ""
            });
            if (stage == "Starting")
            {
                _lastModStage = DateTime.UtcNow.ToString("u") + "  " + LaunchModLabel();
                var selected = new System.Collections.Generic.List<string>(_textureMods);
                if (BaseLibSelected) selected.Add(_launchMod);
                selected.AddRange(PortableSelection);
                File.WriteAllLines(path + ".selection.tmp", selected);
                File.Move(path + ".selection.tmp", path + ".selection", true);
            }
            _lastModStage += "\n" + stage;
            string temp = path + "." + Guid.NewGuid().ToString("N");
            File.WriteAllText(temp, _lastModStage);
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { _bootLog?.Write("MOD record unavailable"); }
    }
    private string ProfileName(LaunchProfile profile) => profile.BuiltIn ? L(profile.Name) : profile.Name;

    private void BindHome(Button button, string english) => _homeLabels.Add((button, english));

    private void SelectLanguage(long index)
    {
        if (_scan != null || _localOperation != null || _gpuProbe != null || _bootLog != null ||
            _language.Select(index == 0) != Error.Ok)
        {
            _languageChoice.Select(_language.IsChinese ? 0 : 1);
            if (_scan == null && _localOperation == null && _gpuProbe == null && _bootLog == null)
                _status.Text = L("Could not save language preference.");
            return;
        }
        _localMessage = "";
        RefreshLanguage();
    }

    private void RefreshLanguage()
    {
        foreach (var (button, english) in _homeLabels) button.Text = L(english);
        foreach (var (label, english) in _launcherHeadings) label.Text = L(english);
        _settingsTitle.Text = L("Settings");
        LayoutLauncher();
        _languageChoice.TooltipText = L("Language");
        _preloadLimit.SetItemText(0, L("1 request"));
        _preloadLimit.SetItemText(1, L("2 requests"));
        _performanceHudToggle.TooltipText = L("Show available process memory and frames per second during play.");
        _check.Text = L("Check files");
        _packButton.Text = L(_resourcesEnabled ? "Resources" : _packAttempted ? "Mount used" : "Mount PCK");
        int selectedSave = _profiles.Selected;
        RefreshProfiles();
        if (selectedSave > 0 && selectedSave < _profiles.ItemCount) _profiles.Select(selectedSave);
        ShowHomeStatus();
        RefreshSaveSettings();
    }

    private LaunchOptions ReadLaunchOptions() => new(_delayDraw.ButtonPressed, _noParticles.ButtonPressed,
        _noBackground.ButtonPressed, _warm.ButtonPressed, StagedPreload, PreloadRequestLimit, _performanceHudToggle.ButtonPressed,
        _displayOptions.Layout, _displayOptions.NativeGraphics, _displayOptions.TouchAssist, _displayOptions.ReaderScale,
        _displayOptions.Snapshots, _displayOptions.ConfirmCards, _displayOptions.ConfirmRelics, _displayOptions.CardGestures,
        _displayOptions.PowerSaving, _displayOptions.HighFps, _displayOptions.BuiltinRestart, _displayOptions.RecordFrames, _displayOptions.FastModStartup, _displayOptions.ExtraAstc, _displayOptions.SparkPool, _displayOptions.RoomMemory,
        _displayOptions.TwoFingerReader, _displayOptions.HoldMs);

    private string LaunchConfigurationLabel() => L("Config") + " " + ProfileName(_launchProfiles.Active) +
        (ReadLaunchOptions() == _launchProfiles.Active.Options ? "" : L(" (edited)"));

    private void RefreshLaunchSummary()
    {
        if (_scan == null && _pickerPath == null && _localOperation == null && _bootLog == null && !_packAttempted) ShowHomeStatus();
    }

    private void ApplyLaunchOptions(LaunchOptions options)
    {
        _displayOptions = options;
        _resumePreload = (options.StagedPreload || !options.WarmEffects, options.WarmEffects);
        _delayDraw.SetPressedNoSignal(options.PauseBeforeMenu);
        _noParticles.SetPressedNoSignal(options.MenuParticlesOff);
        _noBackground.SetPressedNoSignal(options.AnimatedBackdropOff);
        _warm.SetPressedNoSignal(options.WarmEffects);
        _preload.SetPressedNoSignal(options.StagedPreload);
        _preloadLimit.Select(_preloadLimit.GetItemIndex(options.RequestLimit));
        _performanceHudToggle.SetPressedNoSignal(options.PerfHud);
    }

    private static bool SupportsTabletLayout => !OS.HasFeature("ios") ||
        OS.GetModelName().StartsWith("iPad", StringComparison.Ordinal);

    public void ConfigureGameplayDisplay(Window root)
    {
        ApplyGameplayDisplay(root, initial: true);
        PrepareBudget(root);
    }

    private void ApplyGameplayDisplay(Window root, bool initial)
    {
        var layout = SupportsTabletLayout ? _displayOptions.Layout : GameLayout.Adaptive;
        var size = layout == GameLayout.Tablet4By3 ? new Vector2I(1680, 1260) : new Vector2I(1920, 1080);
        var mode = _displayOptions.NativeGraphics
            ? Window.ContentScaleModeEnum.CanvasItems : Window.ContentScaleModeEnum.Viewport;
        var aspect = layout == GameLayout.Adaptive ? Window.ContentScaleAspectEnum.Expand : Window.ContentScaleAspectEnum.Keep;
        // The game can apply its saved aspect while building the initial menu.
        // Reassert the selected fixed layout once, while Auto honors the game's saved settings.
        if (initial || layout != GameLayout.Adaptive)
        {
            if (root.ContentScaleSize != size) root.ContentScaleSize = size;
            if (root.ContentScaleAspect != aspect) root.ContentScaleAspect = aspect;
        }
        if ((initial || _displayOptions.NativeGraphics) && root.ContentScaleMode != mode) root.ContentScaleMode = mode;
        _bootLog?.Write($"GAME DISPLAY layout={layout} native={_displayOptions.NativeGraphics} touch={_displayOptions.TouchAssist} readerScale={_displayOptions.ReaderScale}");
    }

    public void AttachTouchAssist(Node game)
    {
        if (!_displayOptions.TouchAssist) return;
        var assist = new TouchAssist {
            CardGestures = _displayOptions.CardGestures, TwoFingerReader = _displayOptions.TwoFingerReader,
            HoldMs = _displayOptions.HoldMs
        };
        try
        {
            assist.Bind(game.GetType().Assembly, _displayOptions.ReaderScale, L, _bootLog.Write);
            // Add after the game so the cancellation guard receives input first.
            GetTree().Root.AddChild(assist);
            game.TreeExiting += assist.QueueFree;
            _bootLog.Write("TOUCH ready");
        }
        catch (Exception ex)
        {
            assist.QueueFree();
            _bootLog.Write("TOUCH unavailable " + ex.GetType().Name);
        }
        if (!_displayOptions.ConfirmCards && !_displayOptions.ConfirmRelics) return;
        var confirmation = new TouchConfirmation { CardsEnabled = _displayOptions.ConfirmCards, RelicsEnabled = _displayOptions.ConfirmRelics };
        try
        {
            confirmation.Bind(game.GetType().Assembly, L, _bootLog.Write);
            GetTree().Root.AddChild(confirmation);
            game.TreeExiting += confirmation.QueueFree;
            _bootLog.Write("TOUCH CONFIRM ready");
        }
        catch (Exception ex)
        {
            confirmation.QueueFree();
            _bootLog.Write("TOUCH CONFIRM unavailable " + ex.GetType().Name);
        }
    }

    private void RefreshProfiles()
    {
        _profiles.Clear();
        _snapshotCount = 0;
        _latestSnapshot = "";
        _profiles.AddItem(L("Current save"));
        string root = ProjectSettings.GlobalizePath("user://");
        if (Directory.Exists(root))
            foreach (var dir in LabProfile.Backups(root))
            {
                bool snapshot = dir.Name.StartsWith(LabProfile.SnapshotPrefix, StringComparison.Ordinal);
                string kind = !snapshot ? "Backup" : dir.Name.EndsWith("-exit", StringComparison.Ordinal) ? "On exit" :
                    dir.Name.EndsWith("-manual", StringComparison.Ordinal) ? "Manual snapshot" : "Before launch";
                string label = L(kind) + " " + BackupLabel(dir, LabProfile.BackupPrefix.Length, out int files);
                if (snapshot && ++_snapshotCount == 1) { _latestSnapshot = label; _snapshotFiles = files; }
                _profiles.AddItem(label);
                _profiles.SetItemMetadata(_profiles.ItemCount - 1, dir.Name);
            }
        _profiles.Selected = 0;
    }

    private string BackupLabel(DirectoryInfo dir, int prefixLength) => BackupLabel(dir, prefixLength, out _);

    private string BackupLabel(DirectoryInfo dir, int prefixLength, out int files)
    {
        files = -1;
        string label = dir.LastWriteTime.ToString("yyyy-MM-dd HH:mm") + "   " + dir.Name.Substring(prefixLength, 6);
        try
        {
            long bytes = LabProfile.BackupSize(dir, out files);
            return label + (bytes >= 1L << 30 ? $"   {bytes / (double)(1L << 30):0.##} GiB" :
                bytes >= 1L << 20 ? $"   {bytes / (double)(1L << 20):0.##} MiB" :
                bytes >= 1024 ? $"   {bytes / 1024.0:0.##} KiB" : $"   {bytes} B");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return label + "   " + L("Size unavailable"); }
    }

    private void ShowLocalFiles()
    {
        if (_scan != null || _pickerPath != null || _localOperation != null || _gpuProbe != null || _bootLog != null || _packAttempted) return;
        string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        string root = ProjectSettings.GlobalizePath("user://");
        var page = new AcceptDialog { Title = L("Game files"), OkButtonText = L("Close") };
        var content = LauncherColumn();
        void DismissPage() { page.Hide(); page.QueueFree(); }
        void ClosePage() { DismissPage(); ShowHomeStatus(); }
        page.Confirmed += ClosePage;
        page.Canceled += ClosePage;

        void Line(string text) => content.AddChild(new Label {
            Text = text,
            AutowrapMode = TextServer.AutowrapMode.WordSmart
        });
        void Scan(string replacement = null)
        {
            DismissPage();
            _returnToFiles = true;
            BeginScan(false, replacement);
        }
        Line(L("Current game") + "   " + L(InputCheck.CurrentVersion(documents)));
        Line(L("Last full check") + "   " + LastGameCheck);
        var gameActions = new HFlowContainer();
        content.AddChild(gameActions);
        AddActionButton(gameActions, "Check game", () => Scan());
        AddActionButton(gameActions, "Import game files", () => { DismissPage(); ImportGameFiles(); });
        Line(L(OS.HasFeature("ios")
            ? "Choose the folder containing release_info.json and SlayTheSpire2.pck in Files."
            : "Place new game files in Game Import."));
        var backupActions = new HFlowContainer();
        content.AddChild(backupActions);
        var gameBackups = new OptionButton {
            SizeFlagsHorizontal = SizeFlags.ExpandFill, FitToLongestItem = false,
            CustomMinimumSize = new Vector2(144, 44), TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis
        };
        gameBackups.AddItem(L("Game backups"));
        gameBackups.SetItemDisabled(0, true);
        foreach (var folder in InputCheck.GameBackups(documents))
        {
            gameBackups.AddItem(BackupLabel(folder, InputCheck.GameBackupPrefix.Length));
            gameBackups.SetItemMetadata(gameBackups.ItemCount - 1, folder.Name);
        }
        gameBackups.Selected = 0;
        gameBackups.Disabled = gameBackups.ItemCount == 1;
        if (gameBackups.Disabled) gameBackups.SetItemText(0, L("No game backups"));
        backupActions.AddChild(gameBackups);
        var backupVersion = new Label { Visible = false };
        content.AddChild(backupVersion);
        var rollback = AddActionButton(backupActions, "Roll back game", () => {
            string folder = gameBackups.GetItemMetadata(gameBackups.Selected).AsString();
            var confirm = new ConfirmationDialog {
                Title = L("Roll back game files?"), DialogAutowrap = true,
                DialogText = L("Check the selected backup and keep the current game files as a new backup."),
                OkButtonText = L("Verify & roll back"), CancelButtonText = L("Cancel")
            };
            confirm.Confirmed += () => { confirm.Hide(); confirm.QueueFree(); Scan(folder); };
            confirm.Canceled += confirm.QueueFree;
            page.AddChild(confirm);
            confirm.PopupCentered();
        });
        rollback.Disabled = true;
        gameBackups.ItemSelected += index => {
            rollback.Disabled = index <= 0;
            backupVersion.Visible = index > 0;
            if (index > 0)
            {
                string folder = gameBackups.GetItemMetadata((int)index).AsString();
                backupVersion.Text = L("Backup version") + "   " + L(InputCheck.BackupVersion(documents, folder));
            }
        };

        if (_localMessage.Length > 0) Line(_language.Detail(_localMessage));
        OpenLauncherPage(page, content, 560, 520);
    }

    private void ImportGameFiles()
    {
        if (LauncherBusy) return;
        if (OS.HasFeature("ios"))
            BeginDocumentPicker(DocumentOperation.GameFolder, InputCheck.PickedImportPrefix + Guid.NewGuid().ToString("N"));
        else
        {
            _returnToFiles = true;
            BeginScan(false, InputCheck.ImportFolder);
        }
    }

    private void ImportSaveZip()
    {
        if (LauncherBusy) return;
        string root = ProjectSettings.GlobalizePath("user://");
        if (!OS.HasFeature("ios"))
        {
            PickSaveZip(OS.GetEnvironment("AIRSPIRE_DOCUMENTS"), root);
            return;
        }
        try
        {
            string directory = SaveZip.CreatePickerStaging(root);
            BeginDocumentPicker(DocumentOperation.SaveImport, Path.Combine(directory, SaveZip.ImportName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _saveMessage = "Save operation failed\n" + Diagnose(ex);
            ShowSettings(LauncherSettings.Saves);
        }
    }

    private void ExportSaveZip(string backup)
    {
        if (LauncherBusy) return;
        string root = ProjectSettings.GlobalizePath("user://");
        if (OS.HasFeature("ios"))
            StartLocalOperation(() => SaveZip.PrepareExport(root, backup),
                path => BeginDocumentPicker(DocumentOperation.SaveExport, path));
        else
        {
            string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
            StartLocalOperation(() => "Exported to Files\n" + SaveZip.Export(root, documents, backup));
        }
    }

    private void ExportDiagnosticZip()
    {
        if (LauncherBusy) return;
        string root = ProjectSettings.GlobalizePath("user://");
        string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        bool picker = OS.HasFeature("ios");
        StartLocalOperation(() => {
            string result = DiagnosticZip.Export(documents, root, picker);
            return picker ? result : "Exported to Files\n" + result;
        }, picker ? path => BeginDocumentPicker(DocumentOperation.SaveExport, path, diagnostic: true) : null,
            diagnostic: true);
    }

    private Button AddActionButton(Container row, string label, Action action)
    {
        var button = LauncherButton(L(label));
        button.Pressed += action;
        row.AddChild(button);
        return button;
    }

    private static bool HasCurrentProof()
    {
        try
        {
            string path = ProjectSettings.GlobalizePath("user://.airspire-dll-proof");
            return File.Exists(path) && File.ReadAllText(path) ==
                Lab.Label + "\n" + DllModAudit.HarmonySha + "\n" + OS.GetVersion();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private void ShowMods()
    {
        if (!ModLab || _scan != null || _pickerPath != null || _localOperation != null ||
            _gpuProbe != null || _bootLog != null || _packAttempted) return;
        string root = ProjectSettings.GlobalizePath("user://");
        var page = new AcceptDialog { Title = L("Local Mods"), OkButtonText = L("Close") };
        var content = LauncherColumn();
        page.AddThemeStyleboxOverride("panel", CardStyle(new Color("#101218"), 16, 10));
        var choices = new System.Collections.Generic.List<(string Id, CheckButton Box, string Caption)>();
        var rows = new System.Collections.Generic.List<(Control Card, string Key, string Search, bool Texture)>();
        var dependencies = new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var header = new HBoxContainer();
        content.AddChild(header);
        var count = DashboardLabel("", 15, AccentColor);
        count.SizeFlagsHorizontal = SizeFlags.ExpandFill;
        header.AddChild(count);
        var master = LauncherSwitch(HasMods);
        master.Text = L("Allow Mods");
        header.AddChild(master);
        var search = new LineEdit { PlaceholderText = L("Name, ID, author or dependency"),
            ClearButtonEnabled = true, CustomMinimumSize = new Vector2(0, 46) };
        search.AddThemeStyleboxOverride("normal", CardStyle(new Color("#292e3d"), 22, 12));
        search.AddThemeFontSizeOverride("font_size", 15);
        content.AddChild(search);
        var actionsRow = new HBoxContainer();
        content.AddChild(actionsRow);
        var tools = LauncherColumn();
        tools.Visible = false;
        content.AddChild(tools);
        var status = DashboardLabel("", 14, AccentColor);
        content.AddChild(status);
        status.Visible = false;
        void Notify(string message)
        {
            status.Text = message;
            status.Visible = message.Length > 0;
            if (content.GetParent() is ScrollContainer scroll)
                scroll.CallDeferred(ScrollContainer.MethodName.EnsureControlVisible, status);
        }
        var list = LauncherColumn();
        content.AddChild(list);
        var rules = LauncherColumn();
        var history = LauncherColumn();
        void RefreshCount()
        {
            int number = choices.FindAll(item => item.Box.ButtonPressed).Count;
            count.Text = L("Selected") + "  " + number + " / " + choices.Count;
            master.SetPressedNoSignal(number > 0);
        }
        CheckButton Choice(string id, string key, string title, string subtitle, bool selected,
            string detail = "", string warning = "", bool texture = false)
        {
            var card = new PanelContainer { SizeFlagsHorizontal = SizeFlags.ExpandFill };
            var stack = LauncherColumn();
            stack.AddThemeConstantOverride("separation", 4);
            card.AddChild(stack);
            var line = new HBoxContainer();
            stack.AddChild(line);
            var info = LauncherColumn();
            info.AddThemeConstantOverride("separation", 2);
            line.AddChild(info);
            var expand = new Button { Text = title, Flat = true, ToggleMode = true,
                Alignment = HorizontalAlignment.Left, ClipText = true,
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                CustomMinimumSize = new Vector2(0, 44), TooltipText = title };
            expand.AddThemeFontSizeOverride("font_size", 18);
            info.AddChild(expand);
            info.AddChild(DashboardLabel(subtitle, 14, MutedColor));
            var box = LauncherSwitch(selected);
            box.TooltipText = key;
            line.AddChild(box);
            string caption = title + "\nID  " + key + "\n" + subtitle;
            var details = DashboardLabel(title + "\nID  " + key + (detail.Length == 0 ? "" : "\n" + detail), 14);
            details.Visible = false;
            stack.AddChild(details);
            expand.Toggled += on => details.Visible = on;
            if (warning.Length > 0) stack.AddChild(DashboardLabel(warning, 14, new Color("#efbf84")));
            var style = CardStyle(new Color("#1f2330"), 14, 10);
            card.AddThemeStyleboxOverride("panel", style);
            void Highlight(bool on) => style.BorderColor = new Color(on ? "#527963" : "#343945");
            Highlight(selected);
            box.Toggled += on => {
                Highlight(on);
                RefreshCount();
                status.Visible = false;
            };
            choices.Add((id, box, caption + "\n" + detail));
            rows.Add((card, key, caption + "\n" + detail, texture));
            return box;
        }
        var previous = new System.Collections.Generic.HashSet<string>();
        master.Toggled += on => {
            if (on)
            {
                if (!choices.Exists(item => item.Box.ButtonPressed))
                    foreach (var item in choices) item.Box.ButtonPressed = previous.Contains(item.Id);
                if (previous.Count == 0)
                {
                    Notify(L("Choose Mods below."));
                    return;
                }
                RefreshCount();
                Notify(L("Selection restored."));
                return;
            }
            previous.Clear();
            foreach (var item in choices)
                if (item.Box.ButtonPressed) previous.Add(item.Id);
            foreach (var item in choices) item.Box.ButtonPressed = false;
            RefreshCount();
            _launchMod = null;
            PortableSelection = Array.Empty<string>();
            _textureMods.Clear();
            ShowHomeStatus();
            Notify(L("Off"));
        };
        try
        {
            if (OS.HasFeature("ios") && System.IO.File.Exists(DllModAudit.PairPath(root)))
            {
                var library = Choice(BaseOnly, "BaseLib", "BaseLib", "v3.4.10", BaseLibSelected);
                var restart = Choice(DllModAudit.PairName, "QuickRestart", "QuickRestart", "v2.0.0", DllModPairSelected,
                    L("QuickRestart requires BaseLib and a successful Harmony probe."));
                library.Toggled += on => { if (!on) restart.ButtonPressed = false; };
                restart.Toggled += on => { if (on) library.ButtonPressed = true; };
                dependencies.Add("BaseLib");
            }
            if (OS.HasFeature("ios"))
            {
                bool any = false;
                foreach (string file in DllModAudit.PortableInstalled(root))
                {
                    any = true;
                    string id = DllModAudit.PortableId(file);
                    string version;
                    bool archiveOnly = false;
                    string[] requires = Array.Empty<string>();
                    string title, author;
                    try { version = DllModAudit.VersionLabel(root, file, out archiveOnly, out requires, out title, out author); }
                    catch (Exception) { version = "?"; title = id; author = ""; }
                    dependencies.UnionWith(requires);
                    var rule = ModCompatibility.Rule(root, file);
                    string detail = file[^68..^60] + " · " + L("Rule " + rule);
                    if (requires.Length > 0) detail += "\n" + L("Requires") + "  " + string.Join(", ", requires);
                    var choice = Choice(file, id, title, "v" + version + (author.Length > 0 ? "  ·  " + author : "  ·  " + id),
                        Array.IndexOf(PortableSelection, file) >= 0, detail,
                        archiveOnly ? L(DllModAudit.HoldReason(file)) : "");
                    choice.Toggled += on => {
                        if (!on) return;
                        foreach (var other in choices)
                            if (other.Id != file && DllModAudit.IsPortable(other.Id) &&
                                string.Equals(id, DllModAudit.PortableId(other.Id), StringComparison.OrdinalIgnoreCase))
                                other.Box.ButtonPressed = false;
                    };
                }
                if (any)
                {
                    rules.AddChild(DashboardLabel(L("Select one version per Mod. Select an older version to roll back."), 14, MutedColor));
                    var mode = new OptionButton { CustomMinimumSize = new Vector2(0, 46) };
                    string[] actions = { "auto", "sync", "models", "scene", "undo" };
                    foreach (var action in actions) mode.AddItem(L("Rule " + action));
                    rules.AddChild(DashboardLabel(L("Local rules affect one DLL version. Manual rules disable batch acceleration for this launch."), 14, MutedColor));
                    rules.AddChild(mode);
                    AddActionButton(rules, "Save or roll back local rule", () => {
                        var picked = choices.FindAll(item => DllModAudit.IsPortable(item.Id) && item.Box.ButtonPressed);
                        if (picked.Count != 1) { Notify(L("Select one DLL version for this rule.")); return; }
                        string name = picked[0].Id;
                        string action = actions[mode.Selected];
                        page.Hide();
                        page.QueueFree();
                        StartLocalOperation(() => {
                            ModCompatibility.Change(root, name, action);
                            return "Local rule saved. Check the selection before launching.";
                        }, modOperation: true);
                        _localFailureLabel = "Local rule unavailable";
                    });
                    AddActionButton(rules, "Remove one installed version", () => {
                        var picked = choices.FindAll(item => DllModAudit.IsPortable(item.Id) && item.Box.ButtonPressed);
                        if (picked.Count != 1) { Notify(L("Select one third-party DLL version to remove.")); return; }
                        var target = picked[0];
                        var confirm = new ConfirmationDialog {
                            Title = L("Remove one installed version"), DialogAutowrap = true,
                            DialogText = target.Caption + "\n" + L("Keep settings, saves and other installed versions."),
                            OkButtonText = L("Remove version"), CancelButtonText = L("Cancel")
                        };
                        confirm.Confirmed += () => {
                            target.Box.ButtonPressed = false;
                            confirm.QueueFree();
                            page.Hide();
                            page.QueueFree();
                            StartLocalOperation(() => {
                                DllModAudit.RemoveVersion(root, target.Id);
                                return "Mod version removed.";
                            }, modOperation: true);
                            _localFailureLabel = "Could not remove Mod version.";
                        };
                        confirm.Canceled += confirm.QueueFree;
                        page.AddChild(confirm);
                        confirm.PopupCentered();
                    });
                }
            }
            foreach (string name in LocalMods.Installed(root))
            {
                Choice(name, name[..^21], name[..^21], name[^20..^4], _textureMods.Contains(name), texture: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _modMessage = Diagnose(ex);
        }
        RefreshCount();
        master.Disabled = choices.Count == 0;
        var filters = new System.Collections.Generic.List<Action<string>>();
        bool Library(string key) => dependencies.Contains(key) || key.EndsWith("Lib", StringComparison.OrdinalIgnoreCase)
            || key.EndsWith("API", StringComparison.OrdinalIgnoreCase) || key.Equals("ModConfig", StringComparison.OrdinalIgnoreCase);
        foreach (string group in new[] { "Libraries", "Content Mods", "Texture Mods" })
        {
            var members = rows.FindAll(row => (row.Texture ? "Texture Mods" : Library(row.Key) ? "Libraries" : "Content Mods") == group);
            if (members.Count == 0) continue;
            var heading = LauncherButton("");
            heading.Flat = true;
            heading.Alignment = HorizontalAlignment.Left;
            heading.ToggleMode = true;
            list.AddChild(heading);
            var grid = new GridContainer();
            grid.AddThemeConstantOverride("h_separation", 10);
            grid.AddThemeConstantOverride("v_separation", 8);
            grid.Resized += () => grid.Columns = grid.Size.X >= 660 && members.Count > 1 ? 2 : 1;
            list.AddChild(grid);
            foreach (var row in members) grid.AddChild(row.Card);
            void Filter(string query)
            {
                int matches = 0;
                foreach (var row in members)
                {
                    row.Card.Visible = row.Search.Contains(query, StringComparison.OrdinalIgnoreCase);
                    if (row.Card.Visible) matches++;
                }
                heading.Visible = matches > 0;
                heading.Text = (heading.ButtonPressed ? "▸  " : "▾  ") + L(group) + "  (" + matches + ")";
                grid.Visible = matches > 0 && !heading.ButtonPressed;
            }
            filters.Add(Filter);
            heading.Toggled += _ => Filter(search.Text.Trim());
        }
        var empty = DashboardLabel(L(rows.Count == 0 ? "No installed Mods" : "No matching Mods"), 15, MutedColor);
        list.AddChild(empty);
        void Search(string text)
        {
            string query = text.Trim();
            foreach (var filter in filters) filter(query);
            empty.Visible = !rows.Exists(row => row.Card.Visible);
        }
        search.TextChanged += Search;
        Search("");
        content.AddChild(DashboardLabel(L("Mods use the separate Mod Lab saves."), 14, MutedColor));
        void Fold(string label, VBoxContainer body)
        {
            if (body.GetChildCount() == 0) { body.Free(); return; }
            var toggle = LauncherButton("");
            toggle.ToggleMode = true;
            PaintButton(toggle);
            void Display(bool open)
            {
                toggle.Text = (open ? "−  " : "+  ") + L(label);
                body.Visible = open;
            }
            toggle.Toggled += Display;
            Display(false);
            content.AddChild(toggle);
            content.AddChild(body);
        }
        Fold("Rules and removal", rules);
        try
        {
            var report = ModCompatibility.Describe(root, _language.IsChinese);
            if (report.Length > 0)
            {
                history.AddChild(DashboardLabel(L("Last Mod compatibility check"), 17, AccentColor));
                history.AddChild(DashboardLabel(report, 15, MutedColor));
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        { history.AddChild(DashboardLabel(L("Record unavailable"), 15)); }
        try
        {
            if (new FileInfo(ModRecord) is { Exists: true, Length: < 8192 } record &&
                (record.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                if (new FileInfo(ModRecord + ".selection") is { Exists: true, Length: < 4096 } selection &&
                    (selection.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    var saved = File.ReadAllLines(selection.FullName);
                    AddActionButton(tools, "Restore last selection", () => {
                        if (Array.Exists(saved, id => !choices.Exists(entry => entry.Id == id)))
                        { Notify(L("Some Mods are missing.")); return; }
                        foreach (var item in choices) item.Box.ButtonPressed = Array.IndexOf(saved, item.Id) >= 0;
                        Notify(L("Selection restored."));
                    });
                }
                var lines = File.ReadAllLines(ModRecord);
                if (lines.Length > 1)
                {
                    history.AddChild(DashboardLabel(L("Last Mod launch") + "\n" + lines[0] + "\n" +
                        string.Join(" → ", Array.ConvertAll(lines[1..], line =>
                            line.StartsWith("Mounted ", StringComparison.Ordinal) ? L("Mounted") + line[7..] : L(line))), 14, MutedColor));
                    if (lines[^1] != "Menu reached")
                        history.AddChild(DashboardLabel(L("Menu not confirmed. Mods are off on restart."), 15, new Color("#efbf84")));
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Notify(L("Record unavailable")); }
        Fold("Launch history", history);
        // Keep the selection in memory only. Reopening the app still starts with Mods off.
        void UpdateSelection()
        {
            var selected = choices.FindAll(item => item.Box.ButtonPressed);
            _launchMod = selected.Exists(item => item.Id == DllModAudit.PairName) ? DllModAudit.PairName :
                selected.Exists(item => item.Id == BaseOnly) ? BaseOnly : null;
            PortableSelection = selected.FindAll(item => DllModAudit.IsPortable(item.Id)).ConvertAll(item => item.Id).ToArray();
            _textureMods.Clear();
            foreach (var item in selected)
                if (item.Id != BaseOnly && item.Id != DllModAudit.PairName && !DllModAudit.IsPortable(item.Id))
                    _textureMods.Add(item.Id);
            ShowHomeStatus();
        }
        foreach (var item in choices) item.Box.Toggled += _ => UpdateSelection();
        void PickMod(string name)
        {
            if (OS.HasFeature("ios"))
            {
                try
                {
                    string staging = SaveZip.CreatePickerStaging(root);
                    page.Hide();
                    page.QueueFree();
                    BeginDocumentPicker(DocumentOperation.ModImport,
                        Path.Combine(staging, name));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Notify(_language.Detail(Diagnose(ex)));
                }
                return;
            }
            var dialog = new FileDialog {
                FileMode = FileDialog.FileModeEnum.OpenFile, Access = FileDialog.AccessEnum.Filesystem,
                Title = L("Choose a Mod ZIP.")
            };
            dialog.AddFilter("*.zip", "ZIP");
            dialog.FileSelected += path => { page.Hide(); page.QueueFree(); ReadModZip(path, staged: false, name); };
            dialog.Canceled += dialog.QueueFree;
            page.AddChild(dialog);
            dialog.PopupCentered(new Vector2I(590, 390));
        }
        var import = AddActionButton(actionsRow, "Import Mod", () => PickMod(LocalMods.ImportName));
        import.Icon = TileIcon("Export save");
        PaintButton(import);
        var more = AddActionButton(actionsRow, "Mod tools", () => tools.Visible = !tools.Visible);
        more.Icon = TileIcon("Settings");
        PaintButton(more);
        AddActionButton(tools, "Check DLL Mod ZIP", () => PickMod(DllModAudit.PickerName));
        if (OS.HasFeature("ios"))
        {
            AddActionButton(tools, "Import third-party DLL ZIP", () => PickMod(DllModAudit.PortablePicker));
            AddActionButton(tools, "Import BaseLib + QuickRestart ZIP", () => PickMod(DllModAudit.PairName));
            if (!_proofNeedsRestart && HasCurrentProof())
                tools.AddChild(DashboardLabel(L("Harmony verified for this build and OS."), 15, AccentColor));
            AddActionButton(tools, "Prove Harmony interpreter", () => {
                if (_proofNeedsRestart)
                {
                    Notify(L("Restart Mod Lab before starting the game."));
                    return;
                }
                if (!System.IO.File.Exists(Path.Combine(OS.GetEnvironment("AIRSPIRE_DOCUMENTS"), "Airspire-Harmony.bin")))
                {
                    Notify(L("Place Airspire-Harmony.bin in the Mod Lab folder."));
                    return;
                }
                Request(8, 11, out string report);
                _proofNeedsRestart = !report.StartsWith("HARMONY BLOCKED / ", StringComparison.Ordinal);
                Notify(_language.Detail(report + (_proofNeedsRestart ? "\nRestart Mod Lab before starting the game." : "")));
            });
        }
        if (_modMessage.Length > 0)
        {
            Notify(_language.Detail(_modMessage));
            _modMessage = "";
        }
        foreach (var child in tools.GetChildren()) if (child is Button btn) PaintButton(btn);
        page.Confirmed += page.QueueFree;
        page.Canceled += page.QueueFree;
        OpenLauncherPage(page, content, 860, 820);
    }

    private void ReadModZip(string path, bool staged, string name)
    {
        string root = ProjectSettings.GlobalizePath("user://");
        string documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        var api = typeof(Node).Assembly.GetName().Version;
        bool detectDll = ModLab && OS.HasFeature("ios") && name == LocalMods.ImportName;
        StartLocalOperation(() => {
            try
            {
                if (name == DllModAudit.PortablePicker || (detectDll && DllModAudit.ContainsDll(path)))
                    return "DLL imported (off)\n" + DllModAudit.InstallPortable(root, path);
                if (name == DllModAudit.PairName)
                {
                    DllModAudit.InstallPair(root, path);
                    return "DLL Mod pair imported. Run the Harmony probe before selecting it.";
                }
                if (name == DllModAudit.PickerName)
                {
                    var check = DllModAudit.Inspect(path, documents, api,
                        System.Reflection.Metadata.MetadataUpdater.IsSupported);
                    DllModAudit.Publish(documents, check.Report);
                    return "DLL Mod inspection complete.\n" + check.Modules + "\n" + DllModAudit.ReportName;
                }
                string installed = LocalMods.Install(root, path, mod => ModTextures.ValidateTargets(documents, mod));
                return "Mod imported. Select it for the next launch.\n" + installed;
            }
            finally { if (staged) SaveZip.RemoveTemporaryZip(path); }
        }, modOperation: true, auditDll: name == DllModAudit.PickerName);
    }

    private void ShowLaunchConfigs(AcceptDialog page = null)
    {
        if (_scan != null || _pickerPath != null || _localOperation != null || _bootLog != null || _gpuProbe != null || _packAttempted) return;
        var dialog = new AcceptDialog { Title = L("Launch presets"), OkButtonText = L("Close") };
        var content = LauncherColumn();

        var active = new Label { TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        var choices = new OptionButton { FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 44) };
        var preview = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var row = new HFlowContainer();
        var message = new Label { AutowrapMode = TextServer.AutowrapMode.WordSmart };
        var name = new LineEdit {
            PlaceholderText = L("New configuration name"), MaxLength = 28, CustomMinimumSize = new Vector2(0, 44)
        };
        content.AddChild(active);
        content.AddChild(choices);
        content.AddChild(preview);
        content.AddChild(row);
        var displayRow = new HFlowContainer();
        var quality = new OptionButton { SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 44) };
        quality.AddItem(L("Quality · Balanced"));
        quality.AddItem(L("Quality · Native clarity"));
        displayRow.AddChild(quality);
        var layout = new OptionButton {
            SizeFlagsHorizontal = SizeFlags.ExpandFill, Visible = SupportsTabletLayout, CustomMinimumSize = new Vector2(0, 44)
        };
        foreach (var item in Enum.GetValues<GameLayout>()) layout.AddItem(L(LayoutLabel(item)), (int)item);
        displayRow.AddChild(layout);
        content.AddChild(displayRow);
        var touchRow = new HFlowContainer();
        var touch = new CheckBox {
            Text = L("Touch assist"), SizeFlagsHorizontal = SizeFlags.ExpandFill, CustomMinimumSize = new Vector2(0, 44)
        };
        touchRow.AddChild(touch);
        var scales = new OptionButton { CustomMinimumSize = new Vector2(0, 44) };
        foreach (int percent in new[] { 100, 120, 140 })
            scales.AddItem(string.Format(L("Card reader · {0}%"), percent), percent);
        touchRow.AddChild(scales);
        content.AddChild(touchRow);
        content.AddChild(name);
        var update = LauncherButton(L("Save changes to active preset"));
        AddActionButton(row, "Use selected", () => Change(() => {
            _launchProfiles.Use(_launchProfiles.Entries[choices.Selected]);
            ApplyLaunchOptions(_launchProfiles.Active.Options);
        }, "Launch preset applied."));
        update.Pressed += () => Change(() => _launchProfiles.Update(ReadLaunchOptions()), "Active configuration updated.");
        row.AddChild(update);
        AddActionButton(content, "Save as new preset", () => Change(() => {
            _launchProfiles.SaveCopy(name.Text, ReadLaunchOptions());
            name.Clear();
        }, "Configuration saved and selected."));
        content.AddChild(message);

        void Preview()
        {
            var options = _launchProfiles.Entries[choices.Selected].Options;
            preview.Text = $"{L("Staged preload")} {L(options.StagedPreload ? "on" : "off")} · {L("Concurrency")} {options.RequestLimit}" +
                $"\n{L("Warm all effects")} {L(options.WarmEffects ? "on" : "off")} · {L("Perf HUD")} {L(options.PerfHud ? "on" : "off")}" +
                "\n" + L(options.NativeGraphics ? "Quality · Native clarity" : "Quality · Balanced") +
                " · " + L(LayoutLabel(SupportsTabletLayout ? options.Layout : GameLayout.Adaptive)) +
                $" · {L("Touch assist")} {L(options.TouchAssist ? "on" : "off")} · {options.ReaderScale}%" +
                $"\n{L("Frame limit")} {(options.HighFps ? "60 FPS" : L("Keep default"))}" +
                $" · {L("Idle and thermal limits")} {L(options.PowerSaving ? "on" : "off")}" +
                $"\n{L("Automatic snapshots")} {L(options.Snapshots ? "on" : "off")}";
            if (options.TouchAssist)
                preview.Text += $"\n{L("Confirm reward cards")} {L(options.ConfirmCards ? "on" : "off")}" +
                    $" · {L("Confirm shop relics")} {L(options.ConfirmRelics ? "on" : "off")}" +
                    $" · {L("Card tap and hold")} {L(options.CardGestures ? "on" : "off")} ({options.HoldMs} ms)" +
                    $" · {L("Two-finger inspect")} {L(options.TwoFingerReader ? "on" : "off")}";
        }
        choices.ItemSelected += _ => Preview();

        void Refresh(string text)
        {
            choices.Clear();
            foreach (var item in _launchProfiles.Entries)
            {
                choices.AddItem(ProfileName(item));
                if (item.Id == _launchProfiles.Active.Id) choices.Select(choices.ItemCount - 1);
            }
            active.Text = LaunchConfigurationLabel();
            message.Text = _language.Detail(text);
            quality.Select(_displayOptions.NativeGraphics ? 1 : 0);
            layout.Select(layout.GetItemIndex((int)_displayOptions.Layout));
            touch.SetPressedNoSignal(_displayOptions.TouchAssist);
            scales.Select(scales.GetItemIndex(_displayOptions.ReaderScale));
            scales.Disabled = !_displayOptions.TouchAssist;
            Preview();
            update.Disabled = _launchProfiles.Active.BuiltIn || ReadLaunchOptions() == _launchProfiles.Active.Options;
        }
        void Change(Action change, string success)
        {
            try
            {
                change();
                _launchConfigMessage = "";
                RefreshLaunchSummary();
                Refresh(success);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
            {
                message.Text = _language.Detail(ex.Message);
            }
        }
        void EditDisplay(LaunchOptions options)
        {
            _displayOptions = options;
            active.Text = LaunchConfigurationLabel();
            scales.Disabled = !options.TouchAssist;
            update.Disabled = _launchProfiles.Active.BuiltIn || ReadLaunchOptions() == _launchProfiles.Active.Options;
            RefreshLaunchSummary();
        }
        quality.ItemSelected += index => EditDisplay(_displayOptions with { NativeGraphics = index == 1 });
        layout.ItemSelected += index => EditDisplay(_displayOptions with { Layout = (GameLayout)layout.GetItemId((int)index) });
        touch.Toggled += enabled => EditDisplay(_displayOptions with { TouchAssist = enabled });
        scales.ItemSelected += index => EditDisplay(_displayOptions with { ReaderScale = scales.GetItemId((int)index) });

        Refresh(_launchConfigMessage);
        dialog.Confirmed += dialog.QueueFree;
        dialog.Canceled += dialog.QueueFree;
        OpenLauncherPage(dialog, content, 520, 520, page);
    }

    private static string LayoutLabel(GameLayout layout) => layout switch {
        GameLayout.Tablet4By3 => "iPad · Fit 4:3",
        GameLayout.Wide16By9 => "iPad · Fit 16:9",
        _ => "Adaptive layout"
    };

    private void PickSaveZip(string documents, string root)
    {
        var prompt = new ConfirmationDialog {
            Title = L("Import save ZIP from Files"), OkButtonText = L("Import as backup"), CancelButtonText = L("Cancel")
        };
        var archives = new OptionButton { FitToLongestItem = false, CustomMinimumSize = new Vector2(0, 44) };
        if (Path.IsPathFullyQualified(documents) && Directory.Exists(documents))
            foreach (string path in Directory.EnumerateFiles(documents, "*"))
            {
                string name = Path.GetFileName(path);
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                    name != "AirspireLab.zip" && name != InputCheck.DependenciesFile) archives.AddItem(name);
            }
        if (archives.ItemCount == 0)
        {
            archives.AddItem(L("Copy a save ZIP to the Airspire folder in Files"));
            archives.Disabled = true;
        }
        archives.Selected = 0;
        prompt.GetOkButton().Disabled = archives.Disabled;
        var content = LauncherColumn();
        content.AddChild(archives);
        prompt.Canceled += prompt.QueueFree;
        prompt.Confirmed += () => {
            string selected = archives.GetItemText(archives.Selected);
            prompt.Hide();
            prompt.QueueFree();
            StartLocalOperation(() => {
                SaveZip.Import(root, documents, selected);
                return "Imported as a save backup. Select it to restore.";
            });
        };
        OpenLauncherPage(prompt, content, 440, 170);
    }

    private void StartLocalOperation(Func<string> operation, Action<string> onSuccess = null, bool diagnostic = false,
        bool modOperation = false, bool auditDll = false)
    {
        _localFiles.Disabled = _check.Disabled = _packButton.Disabled = true;
        _presets.Disabled = true;
        _languageChoice.Disabled = true;
        _returnToMods = modOperation;
        _status.Text = L(modOperation ? "Checking Mod package..." : diagnostic ? "Preparing diagnostic ZIP..." : "Working with local saves...");
        _localFailureLabel = auditDll ? "DLL Mod inspection failed" :
            modOperation ? "Mod import failed" : diagnostic ? "Diagnostic export failed" : "Save operation failed";
        _localDiagnostic = diagnostic;
        _onLocalSuccess = onSuccess;
        _localOperation = Task.Run(operation);
    }

    private void FinishLocalOperation()
    {
        var operation = _localOperation;
        var onSuccess = _onLocalSuccess;
        _localOperation = null;
        _onLocalSuccess = null;
        _localFiles.Disabled = _check.Disabled = _packButton.Disabled = false;
        _presets.Disabled = false;
        _languageChoice.Disabled = false;
        try
        {
            string result = operation.GetAwaiter().GetResult();
            if (onSuccess != null) { onSuccess(result); return; }
            _localMessage = result;
        }
        catch (Exception ex) { _localMessage = _localFailureLabel + "\n" + Diagnose(ex); }
        if (_returnToMods)
        {
            _returnToMods = false;
            _modMessage = _localMessage;
            _localMessage = "";
            _status.Text = _language.Detail(_modMessage);
            ShowMods();
            return;
        }
        ReportLocalResult(game: false, _localDiagnostic);
    }

    private void ConfirmProfileAndLaunch()
    {
        if (_profiles.Selected<=0)
        {
            string root = ProjectSettings.GlobalizePath("user://");
            if (_displayOptions.Snapshots || Directory.Exists(Path.Combine(root, "Airspire-pending-previous")))
            {
                bool snapshot = _displayOptions.Snapshots;
                StartLocalOperation(() => {
                    LabProfile.RecoverRestore(root);
                    if (snapshot) LabProfile.Snapshot(root);
                    return "";
                }, onSuccess: _ => {
                    try { LaunchVerified(); }
                    catch (Exception ex) { BootError(ex); }
                });
            }
            else LaunchVerified();
            return;
        }
        string name=_profiles.GetItemMetadata(_profiles.Selected).AsString();
        ConfirmSaveRestore(name, _profiles.GetItemText(_profiles.Selected), boot: true);
    }

    private void ConfirmSaveRestore(string name, string label, bool boot)
    {
        string root = ProjectSettings.GlobalizePath("user://");
        var prompt=new ConfirmationDialog {
            Title=L("Restore backup"), DialogAutowrap = true,
            DialogText=string.Format(L("Restore {0}?"), label) + "\n" +
                L("Keep the current save as a backup and restore a copy of the selected save."),
            OkButtonText=L(boot ? "Restore & Boot" : "Restore backup"), CancelButtonText=L("Cancel")
        };
        prompt.Canceled += () => { prompt.QueueFree(); _profiles.Selected=0; _status.Text=L("Restore cancelled."); };
        prompt.Confirmed += () => {
            prompt.QueueFree();
            if (!boot)
            {
                StartLocalOperation(() => { LabProfile.Restore(root, name); return "Save backup restored."; });
                return;
            }
            bool snapshot = _displayOptions.Snapshots;
            StartLocalOperation(() => {
                LabProfile.Restore(root, name);
                if (snapshot) LabProfile.Snapshot(root);
                return "";
            }, _ => {
                _profiles.Selected = 0;
                try { LaunchVerified(); }
                catch (Exception ex) { BootError(ex); }
            });
        };
        AddChild(prompt);
        prompt.PopupCentered();
    }

    private unsafe void LaunchVerified()
    {
        _delayDraw.Hide();
        _packAttempted = true;
        _packButton.Disabled = true;
        RecordModStage("Starting");
        PrepareBoot(_documents, _nativeLab);
        BeginPhoneLandscape();
        // Keep diagnostics independent of the hidden probe and the game's fade.
        ProcessMode = ProcessModeEnum.Always;
        var layer = new CanvasLayer { Layer = 127, Name = "AirspireBootStatus" };
        GetTree().Root.AddChild(layer);
        _bootStatus = new Label { Position = new Vector2(8,4) };
        _bootStatus.AddThemeFontSizeOverride("font_size", 26);
        _bootStatus.AddThemeColorOverride("font_outline_color", Colors.Black);
        _bootStatus.AddThemeConstantOverride("outline_size", 6);
        _bootStatus.Text = Lab.Label + "   " + L("Loading NGame");
        _bootStatus.MouseFilter = MouseFilterEnum.Ignore;
        layer.AddChild(_bootStatus);
        Hide();
        foreach (Node child in _nativeLab.GetChildren())
            if (child is CanvasItem item) item.Hide();
        if (_sampleBoot != IntPtr.Zero) ((delegate* unmanaged<void>)_sampleBoot)();
        _bootLog.Write("Before textures footprint bytes=" + ReadFootprint());
        _bootLog.Write($"OPTIONS early={_delayDraw.ButtonPressed} particlesOff={_noParticles.ButtonPressed} backgroundOff={_noBackground.ButtonPressed} warm={_warm.ButtonPressed} stagedPreload={StagedPreload} ordinaryLimit={PreloadRequestLimit} perfHud={_performanceHudToggle.ButtonPressed} Config {_launchProfiles.Active.Name}{(ReadLaunchOptions() == _launchProfiles.Active.Options ? "" : " (edited)")}");
        _textures = PrepareEffects().GetEnumerator();
    }

    private unsafe void BeginPhoneLandscape()
    {
        if (!OS.HasFeature("ios")) return;
        var engine = NativeLibrary.Load("@executable_path/Frameworks/AirspireEngine.framework/AirspireEngine");
        var landscape = (delegate* unmanaged<int, int>)NativeLibrary.GetExport(engine, "airspire_phone_landscape");
        if (landscape(0) == 0) return;
        _launcherOrientation = DisplayServer.ScreenGetOrientation();
        DisplayServer.ScreenSetOrientation(DisplayServer.ScreenOrientation.SensorLandscape);
        _bootLog.Write($"DISPLAY iPhone landscape mask set geometryRequested={landscape(1) == 1}");
    }

    private System.Collections.Generic.IEnumerable<string> PrepareEffects()
    {
        if (_launcherOrientation.HasValue)
        {
            ulong deadline = Time.GetTicksMsec() + 1500;
            var size = DisplayServer.WindowGetSize();
            while (size.X <= size.Y && Time.GetTicksMsec() < deadline)
            {
                yield return "Switching to landscape...";
                size = DisplayServer.WindowGetSize();
            }
            _bootLog.Write($"DISPLAY iPhone landscape window={size} confirmed={size.X > size.Y}");
        }
        using (var work=MenuOverlay.Build(_documents,_bootLog.Write,_noParticles.ButtonPressed,_noBackground.ButtonPressed,_warm.ButtonPressed,_displayOptions.ExtraAstc))
            while (work.MoveNext()) yield return work.Current;
        if (ModLab && _textureMods.Count > 0)
        {
            string root = ProjectSettings.GlobalizePath("user://");
            LocalMods.CheckSelection(root, _textureMods);
            foreach (string name in _textureMods)
            {
                using var mod = ModTextures.Mount(_documents, root, name, _bootLog.Write);
                while (mod.MoveNext()) yield return mod.Current;
                RecordModStage("Mounted " + name[..^21]);
            }
        }
        if (!_warm.ButtonPressed) yield break;
        using var warm=MenuWarmup.Run(this,()=>BootMemoryWarning,_bootLog.Write).GetEnumerator();
        while (true)
        {
            bool more;
            try { more=warm.MoveNext(); }
            catch (Exception e) { _bootLog.Write("WARM fallback "+e.GetType().Name); break; }
            if (!more) break;
            yield return warm.Current;
        }
    }

    private void StartGame()
    {
        _bootStart = Time.GetTicksMsec();
        _bootLog.Write("Before NGame footprint bytes=" + ReadFootprint());
        int result = Request(8,10,out string report);
        _bootStatus.Text = report;
        _bootLog.Write(report);
        if (result != 1 || WatchStartup == null) throw new InvalidDataException(report);
        if (_performanceHudToggle.ButtonPressed) AttachPerformanceHud((CanvasLayer)_bootStatus.GetParent());
        _bootLog.Write("Observation started, task callback installed");
    }

    private IntPtr _thermalState;
    private ulong _lastInteraction, _nextPowerSample;
    private int _heat = -1, _touchCount, _baseFps;
    private bool _governorActive;

    public override void _Input(InputEvent input)
    {
        if (!_governorActive && !_constrained && !(_displayOptions.RoomMemory && DllCount >= 2)) return;
        if (input is InputEventScreenTouch touch) _touchCount = Math.Max(0, _touchCount + (touch.Pressed ? 1 : -1));
        _lastInteraction = Time.GetTicksMsec();
    }

    private unsafe void UpdatePower()
    {
        if (!_governorActive || Time.GetTicksMsec() < _nextPowerSample) return;
        ulong now = Time.GetTicksMsec();
        _nextPowerSample = now + 250;
        if (_thermalState != IntPtr.Zero) _heat = ((delegate* unmanaged<int>)_thermalState)();
        if (!_displayOptions.PowerSaving) return;
        int target = _baseFps;
        if (_heat >= 3) target = Math.Min(target, 20);
        else if (_heat >= 2 || (_touchCount == 0 && now - _lastInteraction >= 2000)) target = Math.Min(target, 30);
        if (Engine.MaxFps != target)
        {
            Engine.MaxFps = target;
            _bootLog.Write($"POWER fps={target} thermal={_heat}");
        }
    }

    private Label _performanceHud;
    private FrameRecorder _frames;
    private bool _suspended;
    private ulong _nextPerformanceHud;

    private void AttachPerformanceHud(CanvasLayer layer)
    {
        _performanceHud=new Label {
            Name="AirspirePerformanceHUD", MouseFilter=MouseFilterEnum.Ignore,
            HorizontalAlignment=HorizontalAlignment.Right
        };
        _performanceHud.AddThemeFontSizeOverride("font_size",22);
        _performanceHud.AddThemeColorOverride("font_color",Colors.White);
        _performanceHud.AddThemeColorOverride("font_outline_color",Colors.Black);
        _performanceHud.AddThemeConstantOverride("outline_size",5);
        layer.AddChild(_performanceHud);
        _performanceHud.SetAnchorsAndOffsetsPreset(LayoutPreset.TopRight);
        _performanceHud.OffsetLeft=-320;
        _performanceHud.OffsetRight=-16;
        _performanceHud.OffsetTop=12;
        _performanceHud.OffsetBottom=42;
        UpdatePerformanceHud();
    }

    private void UpdatePerformanceHud()
    {
        if (_performanceHud==null) return;
        ulong now=Time.GetTicksMsec();
        if (now<_nextPerformanceHud) return;
        _nextPerformanceHud=now+250;
        long available=BootAvailable();
        string memory=available<0 ? "n/a" : $"{available/1048576} MiB";
        _performanceHud.Text=$"{L("Avail")} {memory}   |   FPS {Engine.GetFramesPerSecond():F0}";
        if (_heat >= 0) _performanceHud.Text += $"   |   {L("Thermal")} {_heat}";
    }

    private void BootError(Exception error)
    {
        if (HasMods) ModCompatibility.Fail(ProjectSettings.GlobalizePath("user://"), error);
        RecordModStage("Launch failed");
        EndTrace();
        RestoreLauncherOrientation();
        WatchStartup = null;
        if ((HasDllMods || _unlockExecuting) && _bootStatus != null) GetTree().Paused = true;
        _bootLog?.Milestone("BOOT FAILURE");
        _bootLog?.Write(error.ToString());
        string message = L("BOOT STOP") + "   " + _language.Detail(error.Message) + "\nAirspire-Boot.txt / Airspire-Code.txt";
        if (_unlockExecuting) message = L("Unlock all failed. Reopen Airspire to check the save backup.") + "\nAirspire-Boot.txt / Airspire-Code.txt";
        if (ModLab && HasMods) message += "\n" + L("Reopen Mod Lab to start without a Mod.");
        if (_bootStatus != null) _bootStatus.Text = message;
        _status.Text = message;
    }

    private void RestoreLauncherOrientation()
    {
        if (_launcherOrientation is not {} orientation) return;
        _launcherOrientation = null;
        DisplayServer.ScreenSetOrientation(orientation);
    }

    private Button _check, _packButton;
    private bool _wantPack, _packAttempted, _resourcesEnabled;
    private Node _gpuProbe;
    private ulong _gpuStarted;
    private string _documents;
    private BackgroundInputScan _scan;
    private string _replacementGame;
    private IntPtr _documentPicker;
    private string _pickerPath;
    private bool _pickerCopying;
    private enum DocumentOperation { GameFolder = 1, SaveImport, SaveExport, ModImport }
    private DocumentOperation _pickerOperation;
    private bool _pickerDiagnostic;
    private enum PickerStatus { Picking = 1, Copying, Ready, Cancelled, Failed }
    private long _lastInputScanMs=-1;
    private string ScanHeader => L(_replacementGame == null ? "Read-only check" :
        IsGameImport ? "Import" : "Game rollback") + "   /   " + InputCheck.Profile +
        "\n" + (InputCheck.IsPickedImport(_replacementGame) ? L("Selected game folder") :
            L("App folder") + " / " + (_replacementGame ?? "Game")) + "\n";
    private bool IsGameImport => _replacementGame == InputCheck.ImportFolder || InputCheck.IsPickedImport(_replacementGame);

    private unsafe void BeginDocumentPicker(DocumentOperation operation, string path, bool diagnostic = false)
    {
        try
        {
            if (_documentPicker == IntPtr.Zero)
            {
                var engine = NativeLibrary.Load("@executable_path/Frameworks/AirspireEngine.framework/AirspireEngine");
                _documentPicker = NativeLibrary.GetExport(engine, "airspire_documents");
            }
            byte[] name = System.Text.Encoding.UTF8.GetBytes(path + "\0");
            fixed (byte* utf8 = name)
            {
                var status = ((delegate* unmanaged<DocumentOperation, byte*, byte*, int, PickerStatus>)_documentPicker)(
                    operation, utf8, null, 0);
                if (status == PickerStatus.Picking)
                {
                    _pickerPath = path;
                    _pickerOperation = operation;
                    _pickerDiagnostic = diagnostic;
                    _pickerCopying = false;
                    _localFiles.Disabled = _presets.Disabled = _check.Disabled = _packButton.Disabled = _languageChoice.Disabled = true;
                    _status.Text = L(operation switch {
                        DocumentOperation.GameFolder => "Select a game folder in Files.",
                        DocumentOperation.SaveImport => "Select a save ZIP in Files.",
                        DocumentOperation.ModImport => "Choose a Mod ZIP.",
                        _ => "Choose where to save the ZIP in Files."
                    });
                    return;
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            LogInput("FILES PICKER " + ex.GetType().Name);
        }
        if (operation != DocumentOperation.GameFolder) SaveZip.RemoveTemporaryZip(path);
        if (operation == DocumentOperation.ModImport)
        {
            _modMessage = "Could not open Files";
            Callable.From(ShowMods).CallDeferred();
            return;
        }
        _localMessage = "Could not open Files";
        ReportLocalResult(operation == DocumentOperation.GameFolder, diagnostic);
    }

    private unsafe void PollDocumentPicker()
    {
        byte* message = stackalloc byte[512];
        message[0] = 0;
        var status = ((delegate* unmanaged<DocumentOperation, byte*, byte*, int, PickerStatus>)_documentPicker)(
            _pickerOperation, null, message, 512);
        if (status is PickerStatus.Picking or PickerStatus.Copying)
        {
            if (status == PickerStatus.Copying && !_pickerCopying)
            {
                _pickerCopying = true;
                _status.Text = L(_pickerOperation switch {
                    DocumentOperation.GameFolder => "Copying game files...",
                    DocumentOperation.ModImport => "Copying Mod ZIP...",
                    _ => "Copying save ZIP..."
                });
            }
            return;
        }

        string path = _pickerPath;
        _pickerPath = null;
        _localFiles.Disabled = _presets.Disabled = _check.Disabled = _packButton.Disabled = _languageChoice.Disabled = false;
        if (_pickerOperation == DocumentOperation.ModImport)
        {
            if (status == PickerStatus.Ready)
                ReadModZip(path, staged: true, Path.GetFileName(path));
            else
            {
                SaveZip.RemoveTemporaryZip(path);
                _modMessage = status == PickerStatus.Cancelled ? "CANCELLED" :
                    Marshal.PtrToStringUTF8((IntPtr)message) ?? "Files operation failed";
                Callable.From(ShowMods).CallDeferred();
            }
            return;
        }
        if (status == PickerStatus.Ready && _pickerOperation == DocumentOperation.GameFolder)
        {
            _returnToFiles = true;
            BeginScan(false, path);
            return;
        }
        if (status == PickerStatus.Ready && _pickerOperation == DocumentOperation.SaveImport)
        {
            string root = ProjectSettings.GlobalizePath("user://");
            StartLocalOperation(() => {
                try { SaveZip.Import(root, Path.GetDirectoryName(path), Path.GetFileName(path)); }
                finally { SaveZip.RemoveTemporaryZip(path); }
                return "Imported as a save backup. Select it to restore.";
            });
            return;
        }
        if (_pickerOperation == DocumentOperation.GameFolder)
            InputCheck.CleanPickedImport(OS.GetEnvironment("AIRSPIRE_DOCUMENTS"), path);
        else
            SaveZip.RemoveTemporaryZip(path);
        _localMessage = status switch {
            PickerStatus.Ready => _pickerDiagnostic ? "Diagnostic ZIP exported." : "Save ZIP exported.",
            PickerStatus.Cancelled => "CANCELLED",
            _ => Marshal.PtrToStringUTF8((IntPtr)message)
        };
        if (string.IsNullOrEmpty(_localMessage)) _localMessage = "Files operation failed";
        LogInput(_localMessage);
        ReportLocalResult(_pickerOperation == DocumentOperation.GameFolder, _pickerDiagnostic);
    }

    private void ReportLocalResult(bool game, bool diagnostic)
    {
        if (game)
        {
            Callable.From(ShowLocalFiles).CallDeferred();
            return;
        }
        if (diagnostic)
        {
            ShowDashboard();
            ShowHomeStatus(_language.Detail(_localMessage));
            _localMessage = "";
            return;
        }
        _saveMessage = _localMessage;
        _localMessage = "";
        RefreshProfiles();
        ShowHomeStatus();
        ShowSettings(LauncherSettings.Saves);
    }

    private void ToggleScan()
    {
        if (_scan != null) { EndScan("CANCELLED"); return; }
        BeginScan(false);
    }

    private void BeginScan(bool mount, string replacement = null)
    {
        if (_bootLog != null || _scan != null || _pickerPath != null || _localOperation != null ||
            ((mount || replacement != null) && _packAttempted)) return;
        _profiles.Hide();
        _localFiles.Disabled = true;
        _presets.Disabled = true;
        _languageChoice.Disabled = true;
        _replacementGame = replacement;
        _wantPack = mount;
        _packButton.Disabled = true;
        _documents = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
        _lastInputScanMs=-1;
        _scan = InputCheck.StartBackground(_documents, replacement);
        _check.Text = L("Cancel");
        _status.Text = ScanHeader + L("Checking folder...");
        LogInput("VERIFY start background full SHA-256 for " + (replacement ?? "Game"));
    }

    private void EndScan(string result)
    {
        long elapsed=_scan?.ElapsedMs ?? -1;
        if (_bootScan && _scan?.IsCompleted==true && result.StartsWith("MATCH",StringComparison.Ordinal))
            _lastInputScanMs=elapsed;
        _scan?.Dispose();
        if (InputCheck.IsPickedImport(_replacementGame))
        {
            string folder = _replacementGame, docs = _documents;
            if (_scan.IsCompleted) InputCheck.CleanPickedImport(docs, folder);
            else _ = _scan.Completion.ContinueWith(_ => InputCheck.CleanPickedImport(docs, folder), TaskScheduler.Default);
        }
        _scan = null;
        _check.Text = L("Check files");
        _check.Disabled = _gpuProbe != null;
        _packButton.Disabled = _packAttempted && !_resourcesEnabled;
        _languageChoice.Disabled = _gpuProbe != null;
        _localFiles.Disabled = _packAttempted;
        _presets.Disabled = _packAttempted;
        _profiles.Show();
        _wantPack = false;
        _bootScan = false;
        string displayed = _language.Detail(result);
        _status.Text = ScanHeader + displayed;
        _replacementGame = null;
        GD.Print(_status.Text);
        LogInput(elapsed>=0 ? result+$"\nVERIFY elapsedMs={elapsed} background=true" : result);
        if (!_packAttempted) ShowHomeStatus(displayed.Split('\n')[0]);
        if (_returnToFiles)
        {
            _returnToFiles = false;
            _localMessage = result;
            Callable.From(ShowLocalFiles).CallDeferred();
        }
    }

    private void LogInput(string result)
    {
        try
        {
            string docs = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
            if (!Path.IsPathFullyQualified(docs)) return;
            System.IO.File.AppendAllText(Path.Combine(docs, "Airspire-Input.txt"),
                $"{DateTime.UtcNow:O} {Lab.Label} {InputCheck.Profile} {result}\n");
        }
        catch (Exception ex) { _status.Text += "\nLog unavailable   " + ex.GetType().Name; }
    }

    private string MountVerifiedPack()
    {
        // Godot has no per-pack unload. Do not mount a second copy into the same process.
        _packAttempted = true;
        _packButton.Text = L("Mount used");
        string path = Path.Combine(_documents, "Game", InputCheck.Names[2]);
        LogInput("MATCH 3/3   starting PCK mount");
        var script = GD.Load<GDScript>("res://PackCheck.gd");
        if (script == null) return "PACK SCRIPT MISSING";
        using var instance = script.Call("new");
        if (instance.AsGodotObject() is not Node probe) return "PACK SCRIPT INIT FAILED";
        AddChild(probe);
        try
        {
            using var report = probe.Call("check", path);
            if (report.VariantType != Variant.Type.String) return "PACK SCRIPT ERROR";
            string detail = report.AsString();
            using var ready = probe.Call("can_render");
            if (ready.AsBool())
            {
                probe.CallDeferred("render_checks");
                _gpuStarted = Time.GetTicksMsec();
                _gpuProbe = probe;
            }
            return detail;
        }
        finally
        {
            if (_gpuProbe == null) probe.QueueFree();
        }
    }

    public override void _Notification(int what)
    {
        if (what == NotificationApplicationPaused || what == NotificationApplicationResumed)
        {
            _suspended = what == NotificationApplicationPaused;
            if (_suspended) _touchCount = 0;
            if (!_suspended && _budgetRender) QueueTargetRepair();
            _frames?.Suspend();
        }
        if (what == NotificationApplicationResumed && _status != null && _bootLog == null &&
            _scan == null && _pickerPath == null && _localOperation == null && !_packAttempted) ShowHomeStatus();
        if (_bootLog == null || _footprint == IntPtr.Zero) return;
        if (what == NotificationOsMemoryWarning) BootMemoryWarning = true;
        if (what == NotificationOsMemoryWarning || what == NotificationApplicationPaused ||
            what == NotificationApplicationResumed)
            _bootLog.Write($"OS {(what == NotificationOsMemoryWarning ? "memory warning" : what.ToString())} footprint bytes={ReadFootprint()}");
    }

    public bool StagedPreload => _preload.ButtonPressed;
    public int PreloadRequestLimit => _preloadLimit?.GetSelectedId() ?? 2;
    public bool TakeResumePreloadRequest() => _bootLog?.TakeResumePreloadRequest() == true;
    public Action StopPreload;
    public Action WatchPreload;
    public Func<string> PlayState;
    private ulong _nextPlaySample, _lastPlayTick;
    private string _lastPlayState;
    private ulong _turnNoticeUntil;

    private void UpdateTurnNotice(ulong now)
    {
        if (_bootLog.SaveError || !GodotObject.IsInstanceValid(_bootStatus)) return;
        if (_bootLog.TakeTurnFailure())
        {
            _bootLog.Milestone($"COMBAT interrupted available={BootAvailable()}");
            _bootStatus.Text = ChineseRestart
                ? "战斗回合中断，请重载房间或重启游戏后继续。"
                : "Combat stopped. Reload the room or restart the game.";
            _bootStatus.Show();
            _turnNoticeUntil = now + 12000;
        }
        else if (_turnNoticeUntil != 0 && (now >= _turnNoticeUntil || !_inCombat))
        {
            _turnNoticeUntil = 0;
            _bootStatus.Hide();
        }
    }
    private bool _inCombat;
    private CheckButton _preload, _delayDraw, _noParticles, _noBackground, _warm, _performanceHudToggle;
    private OptionButton _preloadLimit;
    private ResourceTrace _resources;
    private bool _held, _drawingTrace;
    private ulong _resumeAt, _traceEnd;
    private int _beforeDraw, _afterDraw, _ticks;
    private SceneTree _traceTree;

    public void CheckMenuEffects(Node menu)
    {
        try
        {
            int count=0, steps=0;
            foreach (string name in new[]{"stars","clouds","clouds2"})
            {
                var item=menu.GetNodeOrNull<GpuParticles2D>("MainMenuBg/BgContainer/"+name);
                if (item==null) continue;
                int rate=item.FixedFps>0 ? item.FixedFps : 30;
                int cost=item.Emitting ? (int)(rate*item.Preprocess) : 0;
                count++;
                steps+=cost;
                _bootLog.Write($"PARTICLE live {name} hz={rate} seconds={item.Preprocess} steps={cost} emitting={item.Emitting}");
            }
            _bootLog.Write($"PARTICLE live count={count} total={steps}");
        }
        catch (Exception ex) { _bootLog.Write("PARTICLE live unavailable "+ex.GetType().Name); }
    }

    public void TraceResources()
    {
        if (_resources != null || _bootLog == null) return;
        // MainMenuEssentials has finished but the startup task still awaits the logo.
        if (_delayDraw?.ButtonPressed==true && RenderingServer.RenderLoopEnabled)
        {
            _resumeAt=Time.GetTicksMsec()+16000;
            _held=true;
            RenderingServer.RenderLoopEnabled=false;
            _bootLog.Write($"DRAW early hold bytes={BootFootprint()}");
        }
        try
        {
            var observer = new ResourceTrace { Log = _bootLog, Footprint = BootFootprint };
            ResourceLoader.AddResourceFormatLoader(observer,true);
            _resources = observer;
            _bootLog.Write("RESOURCE observer registered");
        }
        catch (Exception e) { _bootLog.Write("RESOURCE unavailable " + e.GetType().Name); }
    }

    private long _firstDrawStamp;
    private void BeforeDraw()
    {
        if (System.Threading.Interlocked.Increment(ref _beforeDraw)==1)
            System.Threading.Interlocked.Exchange(ref _firstDrawStamp,System.Diagnostics.Stopwatch.GetTimestamp());
    }
    private void AfterDraw()
    {
        if (System.Threading.Interlocked.Increment(ref _afterDraw)!=1) return;
        long start=System.Threading.Interlocked.Read(ref _firstDrawStamp);
        if (start==0) return;
        long elapsed=System.Diagnostics.Stopwatch.GetTimestamp()-start;
        _bootLog.Write($"DRAW first complete us={elapsed*1000000/System.Diagnostics.Stopwatch.Frequency}");
    }
    private void FrameTick() { System.Threading.Interlocked.Increment(ref _ticks); }

    private void ResumeDrawing()
    {
        if (!_held) return;
        RenderingServer.RenderLoopEnabled = true;
        _held = false;
        _bootLog.Write($"DRAW resume bytes={BootFootprint()}");
    }

    private void EndTrace()
    {
        ResumeDrawing();
        if (_drawingTrace)
        {
            RenderingServer.FramePreDraw -= BeforeDraw;
            RenderingServer.FramePostDraw -= AfterDraw;
            _traceTree.ProcessFrame -= FrameTick;
            _drawingTrace = false;
        }
        if (_resources != null)
        {
            ResourceLoader.RemoveResourceFormatLoader(_resources);
            _resources = null;
        }
        _traceEnd = 0;
    }

    private void BeginDrawTrace()
    {
        _traceEnd = _menuStart + 8500;
        if (_resources != null) _resources.Menu = true;
        _traceTree = GetTree();
        _traceTree.ProcessFrame += FrameTick;
        RenderingServer.FramePreDraw += BeforeDraw;
        RenderingServer.FramePostDraw += AfterDraw;
        _drawingTrace = true;
        if (_held) _resumeAt = Math.Min(_resumeAt,_menuStart+3000);
        _bootLog.Write($"DRAW mode={(_held ? "hold" : "normal")} bytes={BootFootprint()}");
    }

    public bool BootMemoryWarning { get; private set; }
    public long BootFootprint() => _footprint == IntPtr.Zero ? 0 : ReadFootprint();
    public unsafe long BootAvailable() => _available == IntPtr.Zero ? -1 : ((delegate* unmanaged<long>)_available)();
    public void BootTrace(string message) => _bootLog.Write(message);
    public void LogPreload(string message) => _bootLog.Preload(message);
    public Func<string> MenuCounters;

    // A blocked frame cannot run ObserveMenu. Capture only managed data and
    // the native memory function pointer here, never call Godot on the worker.
    private void StartMenuTrace()
    {
        var counters = MenuCounters;
        MenuCounters = null;
        if (counters == null) return;
        var logger = _bootLog;
        var footprint = _footprint;
        var observer = _resources;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        void Sample()
        {
            string detail;
            try { detail = counters(); }
            catch (Exception ex) { detail = "unavailable=" + ex.GetType().Name; }
            long bytes;
            unsafe { bytes = ((delegate* unmanaged<long>)footprint)(); }
            int count = observer == null ? -1 : System.Threading.Volatile.Read(ref observer.Requests);
            string path = observer == null ? "-" : System.Threading.Volatile.Read(ref observer.Last);
            logger.Write($"FRAME tick={System.Threading.Volatile.Read(ref _ticks)} pre={System.Threading.Volatile.Read(ref _beforeDraw)} post={System.Threading.Volatile.Read(ref _afterDraw)} requests={count} last={path}");
            logger.Write($"MENU TRACE +{clock.ElapsedMilliseconds}ms footprint bytes={bytes} managedBytes={GC.GetTotalMemory(false)} {detail}");
        }
        try
        {
            Sample();
            var worker = new System.Threading.Thread(() => {
                try
                {
                    for (int i = 0; i < 80 && clock.ElapsedMilliseconds < 8000; i++)
                    {
                        System.Threading.Thread.Sleep(100);
                        Sample();
                    }
                }
                catch (Exception ex) { logger.Write("MENU TRACE stopped " + ex.GetType().Name); }
            }) { IsBackground = true };
            worker.Start();
        }
        catch (Exception ex) { logger.Write("MENU TRACE unavailable " + ex.GetType().Name); }
    }

    private void LogDisplay(string phase)
    {
        if (!OS.HasFeature("ios")) return;
        var root = GetTree().Root;
        var safe = DisplayServer.GetDisplaySafeArea();
        var viewport = root.GetVisibleRect();
        _bootLog.Write($"DISPLAY phase={phase} model={OS.GetModelName()} os={OS.GetVersion()} " +
            $"window={root.Size.X}x{root.Size.Y} viewport={viewport.Size.X}x{viewport.Size.Y} " +
            $"safeOrigin={safe.Position.X},{safe.Position.Y} safeSize={safe.Size.X}x{safe.Size.Y}");
    }

    private void ObserveMenu()
    {
        ulong now = Time.GetTicksMsec();
        if (now < _nextMenuSample) return;
        ulong elapsed = now - _menuStart;
        long bytes = ReadFootprint();
        _sampleHigh = Math.Max(_sampleHigh,bytes);
        _bootLog.Write($"POST MENU +{elapsed}ms footprint bytes={bytes} sampledHigh={_sampleHigh} managedBytes={GC.GetTotalMemory(false)} saveError={_bootLog.SaveError}");
        if (elapsed < 8000)
            _bootLog.Write($"ENGINE SAMPLE texture={RoomPolicy.TextureBytes(RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed))} buffer={RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed)} static={OS.GetStaticMemoryUsage()} resources={Performance.GetMonitor(Performance.Monitor.ObjectResourceCount)}");
        if (_nextMenuSample == 0 || elapsed >= 60000)
        {
            var root = GetTree().Root;
            if (_nextMenuSample == 0) LogDisplay("menu");
            // Game graphics settings can override the launcher's cap during startup.
            if (_nextMenuSample == 0 && (Engine.MaxFps == 0 || Engine.MaxFps > 30))
            {
                _bootLog.Write($"MENU fpsLimit={Engine.MaxFps} restoring 30");
                Engine.MaxFps = 30;
            }
            _bootLog.Write($"RENDER mode={root.ContentScaleMode} size={root.ContentScaleSize} window={root.Size} fpsLimit={Engine.MaxFps} msaa={root.Msaa2D}/{root.Msaa3D} hdr={root.UseHdr2D} textureBytes={RoomPolicy.TextureBytes(RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.TextureMemUsed))} bufferBytes={RenderingServer.GetRenderingInfo(RenderingServer.RenderingInfo.BufferMemUsed)}");
            MenuOverlay.Report(_bootLog.Write);
        }
        _bootStatus.Text = $"{L("MENU READY")}   +{elapsed/1000}s   {bytes/1048576} MiB" +
            (_bootLog.SaveError ? "   " + L("SAVE ERROR") : "") + (elapsed < 10000 ? _unlockNotice : "");
        _nextMenuSample = now + (elapsed < 2500 ? 100UL : elapsed < 10000 ? 500UL : 2000UL);
        if (elapsed >= 60000)
        {
            _menuStart = 0;
            _bootLog.Write("POST MENU observation complete");
            if (!_bootLog.SaveError) _bootStatus.Hide();
        }
    }

    private Task<bool> _exitSnapshot;

    public override void _Process(double delta)
    {
        if (_pickerPath != null)
        {
            PollDocumentPicker();
            return;
        }
        if (_localOperation != null)
        {
            if (_localOperation.IsCompleted) FinishLocalOperation();
            return;
        }
        UpdatePower();
        UpdatePerformanceHud();
        if (_repairTarget && !_suspended) ApplyBudgetTarget(GetTree().Root);
        if (!_suspended) _frames?.Tick(Time.GetTicksUsec(), _inCombat);
        if (BootVerified && _bootLog != null && OS.HasFeature("ios") && (_exitSnapshot != null || _bootLog.TakeTestQuitRequest()))
        {
            if (_exitSnapshot != null)
            {
                if (!_exitSnapshot.IsCompleted) return;
                try { _bootLog.WriteQuit("QUIT snapshot created=" + _exitSnapshot.GetAwaiter().GetResult()); }
                catch (Exception ex) { _bootLog.WriteQuit("QUIT snapshot failed " + ex.GetType().Name); }
                _exitSnapshot = null;
            }
            else if (!_bootLog.SaveError && _displayOptions.Snapshots)
            {
                string root = ProjectSettings.GlobalizePath("user://");
                _bootStatus.Text = L("Saving snapshot…");
                _bootStatus.Show();
                _exitSnapshot = Task.Run(() => LabProfile.Snapshot(root, LabProfile.SnapshotKind.Exit));
                return;
            }
            if (_bootLog.SaveError)
            {
                _bootLog.WriteQuit("QUIT blocked by reported save error");
                _bootStatus.Text = L("SAVE ERROR / EXIT CANCELLED");
                _bootStatus.Show();
                return;
            }
            _bootLog.WriteQuit("QUIT test process exit code=0");
            System.Environment.Exit(0);
        }
        if (StopPreload!=null && BootMemoryWarning)
        {
            try { StopPreload(); LogPreload("PRELOAD memory warning: future sessions on demand"); }
            catch (Exception e) { LogPreload("PRELOAD fallback failed "+e.GetType().Name); }
            StopPreload=null;
        }
        if (WatchPreload!=null)
        {
            try { WatchPreload(); }
            catch (Exception e)
            {
                WatchPreload=null;
                LogPreload("PRELOAD QUEUE unavailable "+e.GetType().Name);
            }
        }
        if (PlayState!=null)
        {
            ulong now=Time.GetTicksMsec();
            bool slow=_lastPlayTick!=0 && now-_lastPlayTick>=700;
            bool exit = System.Threading.Interlocked.Exchange(ref _exitNotice, 0) != 0;
            if (exit && TrackRooms) _roomPolicy.RoomExited(now);
            if (now>=_nextPlaySample || slow || exit)
            {
                _nextPlaySample=now+500;
                try
                {
                    long startAlloc = _displayOptions.RecordFrames ? GC.GetAllocatedBytesForCurrentThread() : 0;
                    string state=PlayState();
                    if (_displayOptions.RecordFrames && _roomAct >= 0)
                        SampleAllocation(now, startAlloc, GC.GetAllocatedBytesForCurrentThread());
                    if (_roomPolicy.ConfirmingIdle || _roomPolicy.ExitPending(now))
                        _nextPlaySample = now + 160;
                    _inCombat = state.Contains("combat=True", StringComparison.Ordinal);
                    UpdateTurnNotice(now);
                    if (state!=_lastPlayState || slow)
                    {
                        string detail=slow ? $" availableBytes={BootAvailable()} {_bootLog.RecentAssetMiss()}" : "";
                        _bootLog.Play($"PLAY gapMs={(_lastPlayTick==0?0:now-_lastPlayTick)} bytes={BootFootprint()} {state}{detail}");
                    }
                    _lastPlayState=state;
                }
                catch (Exception e)
                {
                    if (_lastPlayState!="unavailable") _bootLog.Play("PLAY unavailable "+e.GetType().Name);
                    _lastPlayState="unavailable";
                    _inCombat = false;
                    _nextPlaySample=now+5000;
                }
            }
            _lastPlayTick=now;
        }
        if (_held && Time.GetTicksMsec() >= _resumeAt) ResumeDrawing();
        if (_traceEnd != 0 && Time.GetTicksMsec() >= _traceEnd) EndTrace();
        if (_textures != null)
        {
            try
            {
                if (_textures.MoveNext()) { _bootStatus.Text = _language.Detail(_textures.Current); return; }
                _textures.Dispose();
                _textures = null;
                StartGame();
            }
            catch (Exception ex)
            {
                _textures?.Dispose();
                _textures = null;
                BootError(ex);
            }
            return;
        }
        if (_menuStart != 0) { ObserveMenu(); return; }
        if (WatchStartup != null)
        {
            try
            {
                bool ready = WatchStartup();
                if (_bootLog.StartupFailed)
                {
                    WatchStartup = null;
                    RestoreLauncherOrientation();
                    _bootStatus.Text = L("Startup failed / Airspire-Boot.txt");
                    EndTrace();
                    if (HasMods) ModCompatibility.Fail(ProjectSettings.GlobalizePath("user://"), new InvalidOperationException());
                    RecordModStage("Launch failed");
                    _bootLog.Write("Observation stopped: game reported startup failure");
                    return;
                }
                if (ready)
                {
                    WatchStartup = null;
                    if (_displayOptions.Layout != GameLayout.Adaptive || _displayOptions.NativeGraphics)
                        ApplyGameplayDisplay(GetTree().Root, initial: false);
                    if (_fontPins.Count > 0)
                    {
                        int shared = _fontPins.FindAll(f => f.GetReferenceCount() > 1).Count;
                        _bootLog.Milestone($"FONT shared={shared} prepared={_fontPins.Count}");
                        _fontPins.Clear(); // loaded themes now own their fonts
                    }
                    if (_budgetRender) QueueTargetRepair();
                    _bootStatus.Text = Lab.Label + "   " + L("MENU READY");
                    RecordModStage("Menu reached");
                    _bootLog.Write("MENU READY footprint bytes=" + ReadFootprint());
                    _menuStart = Time.GetTicksMsec();
                    if (_launchRequested > 0)
                        _bootLog.Milestone($"LAUNCH TIMING totalMs={_menuStart - _launchRequested} gameMs={_menuStart - _bootStart}");
                    if (MenuCounters != null) BeginDrawTrace();
                    StartMenuTrace();
                    ObserveMenu();
                    _baseFps = _displayOptions.HighFps ? 60 : Engine.MaxFps > 0 ? Engine.MaxFps : 30;
                    if (_displayOptions.HighFps) Engine.MaxFps = _baseFps;
                    _lastInteraction = Time.GetTicksMsec();
                    _governorActive = _displayOptions.PowerSaving || _performanceHud != null;
                    UpdatePower();
                    if (_displayOptions.RecordFrames)
                    {
                        string mode = DllModPairSelected ? "pair" : BaseLibSelected ? "base" : "off";
                        if (PortableSelection.Length != 0) mode += "+dll";
                        if (_textureMods.Count > 0) mode += "+textures";
                        _frames = new FrameRecorder(mode, _bootLog.Play, BootFootprint, BootAvailable);
                    }
                    _bootLog.Write("MENU first observation returned");
                }
                else
                {
                    var seconds = (Time.GetTicksMsec() - _bootStart) / 1000;
                    if (seconds >= _nextSample)
                    {
                        _bootLog.Write($"Waiting {seconds}s footprint bytes={ReadFootprint()}");
                        _nextSample = seconds + 1;
                    }
                    _bootStatus.Text = L("First boot") + "   " + seconds + "s" +
                        (_bootLog.MissingApi == null ? "" : "\n" + L("Missing runtime API / Airspire-Boot.txt"));
                    if (seconds >= (StagedPreload ? 300UL : 120UL)) throw new TimeoutException($"No menu after {seconds}s");
                }
            }
            catch (Exception e) { BootError(e); }
            return;
        }
        if (_gpuProbe != null)
        {
            string result;
            try
            {
                using var state = _gpuProbe.Get("gpu_result");
                result = state.AsString();
                if (string.IsNullOrEmpty(result))
                {
                    if (Time.GetTicksMsec() - _gpuStarted < 15000) return;
                    result = "GPU TIMEOUT";
                }
            }
            catch (Exception ex) { result = "GPU ERROR   " + Diagnose(ex); }
            _gpuProbe.QueueFree();
            _gpuProbe = null;
            _check.Disabled = false;
            _languageChoice.Disabled = false;
            _status.Text += "\n" + result;
            LogInput(result);
            EnableAssets();
            return;
        }
        if (_scan == null) return;
        bool scanPassed = false;
        try
        {
            if (!_scan.IsCompleted)
            {
                _status.Text = ScanHeader + _language.Detail(_scan.Current);
                return;
            }
            _scan.Complete();
            scanPassed = true;
            if (_replacementGame != null)
            {
                string backup = InputCheck.ActivateVerifiedGame(_documents, _replacementGame);
                RecordGameCheck(true);
                string result = IsGameImport ? "Game imported." : "Game backup restored.";
                if (backup != null) result += "\nPrevious folder   " + backup;
                EndScan(result);
                return;
            }
            RecordGameCheck(true);
            if (_bootScan)
            {
                EndScan("MATCH 3/3   Starting...");
                try { ConfirmProfileAndLaunch(); }
                catch (Exception ex) { BootError(ex); }
                return;
            }
            string detail = _wantPack ? MountVerifiedPack() : "Game files verified.";
            EndScan("MATCH   3/3   SHA-256 OK\n" + detail);
        }
        catch (Exception ex)
        {
            if (_replacementGame == null && !scanPassed) RecordGameCheck(false);
            string prefix = _wantPack && _packAttempted ? "PACK ERROR   " : "REJECTED   ";
            EndScan(prefix + Diagnose(ex));
        }
    }

    public override void _ExitTree()
    {
        _detachTargetRepair?.Invoke();
        _detachTargetRepair = null;
        _detachExit?.Invoke();
        _detachExit = null;
        _combatResources?.Dispose();
        RestoreLauncherOrientation();
        if (GodotObject.IsInstanceValid(_performanceHud)) _performanceHud.QueueFree();
        _performanceHud=null;
        _textures?.Dispose();
        EndTrace();
        if (_bootLog != null) OS.RemoveLogger(_bootLog);
        _scan?.Dispose();
        _scan = null;
    }

    private void AddRun(Container tools, string text, int input)
    {
        var button = LauncherButton(text);
        button.Pressed += () => Run(input);
        tools.AddChild(button);
    }

    private void AddCode(Container tools, string label, int mode)
    {
        var button = LauncherButton(label);
        BindHome(button, label);
        button.Pressed += () =>
        {
            if (_scan != null || _pickerPath != null || _gpuProbe != null) return;
            if (_nativeLab != null && !_nativeLab.Call("hide_assets_if_idle").AsBool()) return;
            try
            {
                Request(8, mode, out string text);
                if (mode == 8 && text.StartsWith("LOCAL 680/680 x2\n", StringComparison.Ordinal))
                {
                    string[] payload = text.Split('|');
                    if (payload.Length != 2) throw new InvalidDataException("BATCH PAYLOAD");
                    bool visible = Array.Exists(AppDomain.CurrentDomain.GetAssemblies(),
                        a => a.GetName().Name == "sts2");
                    string boundary = visible ? "Host sees sts2" : "Host isolated";
                    string host = CheckHostNodes(payload[1].Split('\n')[0], boundary);
                    text = payload[0] + "\n" + host + "\n" + boundary + " / game nodes NOT attached" +
                        (text.EndsWith("\nLOG FAILED", StringComparison.Ordinal) ? "\nLOG FAILED" : "");
                }
                if (mode == 7 && text.StartsWith("GAME LOAD OK", StringComparison.Ordinal))
                {
                    bool visible = Array.Exists(AppDomain.CurrentDomain.GetAssemblies(),
                        a => a.GetName().Name == "sts2");
                    string boundary = visible ? "Host sees sts2" : "Host isolated";
                    GD.Print(boundary);
                    text += "\n" + boundary;
                }
                ReportDiagnostic(label + "   /   Airspire-Code.txt\n" + text);
            }
            catch (Exception error) { ReportDiagnostic(Diagnose(error)); }
        };
        tools.AddChild(button);
    }

    // Exercise a compiled C# child on each live native base. The original game's
    // constructors remain in Mono and are never called by this adapter.
    private static bool CheckCompiledChild(Node parent, int marker)
    {
        var child = new RoundNode { Marker = marker };
        long identity = (long)child.GetInstanceId();
        long challenge = (long)parent.GetInstanceId();
        int hits = 0;
        long source = 0, reply = 0;
        try
        {
            child.SetMeta("challenge", challenge);
            child.RoundProof += (id, value) => { hits++; source = id; reply = value; };
            parent.AddChild(child);
            if (!child.IsInsideTree() || child.GetMeta("round_order").AsString() != "ER") return false;
            parent.RemoveChild(child);
            return hits == 1 && source == identity && reply == (challenge ^ marker ^ identity) &&
                child.GetMeta("round_order").AsString() == "ERX";
        }
        finally { child.Free(); }
    }

    private string CheckHostNodes(string bases, string boundary)
    {
        var script = GD.Load<GDScript>("res://HostCheck.gd");
        if (script == null) return "HOST SCRIPT MISSING";
        using var instance = script.Call("new");
        if (instance.AsGodotObject() is not Node probe) return "HOST INIT FAILED";
        try
        {
            AddChild(probe);
            using var reply = probe.Call("verify", bases, Callable.From<Node, int, bool>(CheckCompiledChild));
            string result = reply.VariantType == Variant.Type.String ? reply.AsString() : "HOST SCRIPT ERROR";
            GD.Print(result);
            try
            {
                string docs = OS.GetEnvironment("AIRSPIRE_DOCUMENTS");
                if (!Path.IsPathFullyQualified(docs)) return result + " LOG PATH";
                System.IO.File.AppendAllText(Path.Combine(docs, "Airspire-Code.txt"),
                    $"{DateTime.UtcNow:O} {Lab.Label} {result} {boundary} (host proxy only, no game nodes)\n");
            }
            catch (Exception) { return result + " LOG FAILED"; }
            return result;
        }
        finally { probe.Free(); }
    }

    private unsafe int Request(int input, int mode, out string text)
    {
        if (_request == IntPtr.Zero)
        {
            var engine = NativeLibrary.Load("@executable_path/Frameworks/AirspireEngine.framework/AirspireEngine");
            _request = NativeLibrary.GetExport(engine, "airspire_request");
        }
        byte* buffer = stackalloc byte[2048];
        buffer[0] = 0;
        int value;
        if (_active != null) throw new InvalidOperationException();
        _active = this;
        try
        {
            delegate* unmanaged<int,int> handler = &NativeCallbacks.MoveLabel;
            value = ((delegate* unmanaged<int, int, byte*, int, IntPtr, int>)_request)(
                input, mode, buffer, 2048, (IntPtr)handler);
        }
        finally { _active = null; }
        text = value < 0 ? "BRIDGE " + value : Marshal.PtrToStringUTF8((IntPtr)buffer) ?? "EMPTY";
        return value;
    }

    private void Receive(int value)
    {
        _calls++;
        _received = value;
        if (_output != null) _output.Text = "Signal received   /   " + value;
    }

    private int Mount(string id, int input, string path)
    {
        string resource = "res://airspire_lab/" + id + ".tscn";
        if (!_mounted[input - 8])
        {
            if (ResourceLoader.Exists(resource)) throw new InvalidDataException("PATH ALREADY PRESENT");
            if (!ProjectSettings.LoadResourcePack(path, false)) throw new InvalidDataException("MOUNT");
            _mounted[input - 8] = true;
        }
        var packed = ResourceLoader.Load<PackedScene>(resource, "", ResourceLoader.CacheMode.Ignore);
        if (packed == null) throw new InvalidDataException("SCENE");
        var instance = packed.Instantiate<Control>();
        try
        {
            var image = instance.GetNodeOrNull<TextureRect>("Swatch");
            var output = instance.GetNodeOrNull<Label>("Result");
            if (instance.Name.ToString() != "Sample" + id || image?.Texture is not GradientTexture2D ||
                output == null || !int.TryParse(output.Text, out int sceneInput) || sceneInput != input)
                throw new InvalidDataException("SCENE CONTENT");
            instance.CustomMinimumSize = new Vector2(0, 58);
            image.ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize;
            image.SetAnchorsAndOffsetsPreset(LayoutPreset.FullRect);
            output.AnchorRight = 1;
            output.OffsetRight = -12;
            _diagnostics.AddChild(instance);
            _scene = instance;
            _output = output;
            _output.Text = "PCK " + id + "   /   waiting for DLL";
            return sceneInput;
        }
        catch { instance.QueueFree(); throw; }
    }

    private ulong _lastId;

    // The host owns this node. ExternalNode is checked separately in Mono.
    private string CheckLife()
    {
        var node = new Node();
        ulong id = node.GetInstanceId();
        string events = "";
        node.TreeEntered += () => events += "E";
        node.Ready += () => events += "R";
        node.TreeExited += () => events += "X";
        try
        {
            AddChild(node);
            if (!node.IsInsideTree() || events != "ER") return "LIFE FAIL " + events;
            RemoveChild(node);
        }
        finally
        {
            if (node.GetParent() != null) RemoveChild(node);
            node.Free();
        }
        GD.Print($"HOST NODE {id} {events}");
        bool ok = events == "ERX" && id != 0 && id != _lastId && !GodotObject.IsInstanceValid(node);
        _lastId = id;
        return ok ? "LIFE OK" : "LIFE FAIL " + events;
    }

    private static string Registry()
    {
        string[] classes = ClassDB.GetClassList();
        string[] services = Engine.GetSingletonList();
        int Count(string prefix) =>
            Array.FindAll(classes, n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Length +
            Array.FindAll(services, n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Length;
        return $"FMOD {Count("FMOD")}  Spine {Count("Spine")}  Sentry {Count("Sentry")}";
    }

    private void Run(int input)
    {
        if (_gpuProbe != null || _pickerPath != null) return;
        if (_nativeLab != null && _nativeLab.Call("hide_assets_if_idle").AsBool() == false) return;
        if (_scan != null) EndScan("CANCELLED");
        string id = input == 8 ? "A" : "B";
        if (_scene != null) { _diagnostics.RemoveChild(_scene); _scene.QueueFree(); }
        _scene = null;
        _output = null;
        _calls = _received = _moves = 0;
        _proxy = "SKIP";
        string pck, dll, life, registry;
        try { life = CheckLife(); }
        catch (Exception ex) { GD.Print(ex.ToString()); life = "LIFE FAIL"; }
        try { registry = Registry(); }
        catch (Exception ex) { GD.Print(ex.ToString()); registry = "REGISTRY FAIL"; }
        // Keep the DLL diagnostic usable if resource mounting fails. PASS still requires both.
        int operand = input;
        try
        {
            if (Request(input, 0, out string path) != 1) pck = path;
            else { operand = Mount(id, input, path); pck = "SCENE + TEXTURE OK"; }
        }
        catch (Exception ex) { pck = Diagnose(ex); }

        int value = 0;
        try
        {
            value = Request(operand, 1, out dll);
            if (value > 0) EmitSignal(SignalName.Verified, value);
        }
        catch (Exception ex) { dll = Diagnose(ex); value = 0; }

        bool signal = _calls == 1 && _received == value && value == (input == 8 ? 32 : 96);
        bool baseline = life == "LIFE OK" && registry != "REGISTRY FAIL" &&
            dll.Contains("TEXT OK   TYPE OK   GUARD 4/4") && !dll.Contains("LOG WRITE FAILED") &&
            signal && _moves == 1 && _output != null && _output.Position.X == value && _output.Text == "Signal received   /   " + value;
        bool ok = baseline && _proxy == "OK";
        ReportDiagnostic($"{id}    /    {(ok ? "PASS" : "INCOMPLETE")}\nPCK   {pck}\nM2.8b.3   {dll}\nGODOT SIGNAL   {_received}    COUNT   {_calls}    MOVE   {_moves}\n{life}   {registry}\nBASE {(baseline ? "OK" : "FAIL")}   HOST PROXY {_proxy}");
        GD.Print(_status.Text);
    }

    private void ReportDiagnostic(string text)
    {
        _status.Text = _diagnosticStatus.Text = text;
        _diagnosticStatus.Show();
    }

    private static string Diagnose(Exception e) => e is InvalidDataException
        ? e.Message : $"{e.GetType().Name} 0x{e.HResult:X8}";
}
