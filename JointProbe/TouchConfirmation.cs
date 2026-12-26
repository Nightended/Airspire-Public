using System;
using System.Collections;
using System.Reflection;
using System.Threading.Tasks;
using Godot;

internal partial class TouchConfirmation : CanvasLayer
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static;
    private const int TouchDevice = (int)InputEvent.DeviceIdEmulation;
    private const float TapSlop = 24;
    private sealed record CardScreen(Type Type, FieldInfo Row, FieldInfo Completion, PropertyInfo Task,
        MethodInfo Select, FieldInfo Opened = null, FieldInfo PeekButton = null);
    private sealed record Surface(Control Screen, CardScreen Cards, Task Pending);
    private sealed record Choice(Surface Surface, Control Option, Control Hitbox, object Item);

    private CardScreen _reward, _choose;
    private PropertyInfo _screenContext, _peeking, _holderHitbox, _cardModel, _hitboxEnabled;
    private PropertyInfo _open, _entry, _stocked;
    private FieldInfo _clickable, _relicHitbox, _inputBlocked;
    private MethodInfo _activeScreen, _slots, _buy;
    private Type _relic, _shop;
    private Action<string> _log;
    private Func<string, string> _translate;
    private Button _confirm;
    private Control _nativeConfirm;
    private MethodInfo _enableConfirm, _disableConfirm;
    private bool _nativeActive, _nativeFailed;
    private Panel _selection;
    private Choice _selected, _pressed;
    private Vector2 _pressPoint;
    internal bool CardsEnabled = true, RelicsEnabled = true;
    private bool _moved;
    private Task _purchase;

    internal void Bind(Assembly game, Func<string, string> translate, Action<string> log)
    {
        Type Find(string name) => game.GetType("MegaCrit.Sts2.Core.Nodes." + name, throwOnError: true);
        var holder = Find("Cards.Holders.NCardHolder");
        var context = Find("Screens.ScreenContext.ActiveScreenContext");
        var slot = Find("Screens.Shops.NMerchantSlot");
        _shop = Find("Screens.Shops.NMerchantInventory");
        var confirm = game.GetType("MegaCrit.Sts2.Core.Nodes.CommonUi.NConfirmButton");
        _enableConfirm = confirm?.GetMethod("Enable", Type.EmptyTypes);
        _disableConfirm = confirm?.GetMethod("Disable", Type.EmptyTypes);

        CardScreen BindCards(string name, string method, bool choose)
        {
            var type = Find("Screens.CardSelection." + name);
            var completion = Field(type, "_completionSource");
            return new CardScreen(type, Field(type, "_cardRow"), completion,
                Property(completion.FieldType, "Task"), Method(type, method, holder),
                choose ? Field(type, "_openedTicks") : null, choose ? Field(type, "_peekButton") : null);
        }
        _reward = BindCards("NCardRewardSelectionScreen", "SelectCard", false);
        _choose = BindCards("NChooseACardSelectionScreen", "SelectHolder", true);
        _peeking = Property(_choose.PeekButton.FieldType, "IsPeeking");
        _screenContext = Property(context, "Instance");
        _activeScreen = Method(context, "GetCurrentScreen");
        _holderHitbox = Property(holder, "Hitbox");
        _cardModel = Property(holder, "CardModel");
        _clickable = Field(holder, "_isClickable");
        _hitboxEnabled = Property(_holderHitbox.PropertyType, "IsEnabled");
        _open = Property(_shop, "IsOpen");
        _inputBlocked = Field(_shop, "_isInputBlocked");
        _slots = Method(_shop, "GetAllSlots");
        _relic = Find("Screens.Shops.NMerchantRelic");
        _entry = Property(slot, "Entry");
        _stocked = Property(_entry.PropertyType, "IsStocked");
        _relicHitbox = Field(slot, "_hitbox");
        _buy = Method(slot, "OnSelected");
        _translate = translate;
        _log = log;
        Layer = 16;
        ProcessMode = ProcessModeEnum.Always;
    }

    private static FieldInfo Field(Type type, string name) =>
        type.GetField(name, Members) ?? throw new MissingFieldException(type.Name, name);
    private static PropertyInfo Property(Type type, string name) =>
        type.GetProperty(name, Members) ?? throw new MissingMemberException(type.Name, name);
    private static MethodInfo Method(Type type, string name, params Type[] parameters) =>
        type.GetMethod(name, Members, parameters) ?? throw new MissingMethodException(type.Name, name);

    public override void _Ready()
    {
        var border = new StyleBoxFlat { DrawCenter = false, BorderColor = new Color("#f4d783") };
        border.SetBorderWidthAll(4);
        border.SetCornerRadiusAll(9);
        _selection = new Panel { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _selection.AddThemeStyleboxOverride("panel", border);
        AddChild(_selection);
        _confirm = new Button {
            FocusMode = Control.FocusModeEnum.None, Visible = false,
            CustomMinimumSize = new Vector2(142, 64)
        };
        _confirm.AddThemeFontSizeOverride("font_size", 24);
        _confirm.Pressed += Confirm;
        AddChild(_confirm);
    }

    private Surface CurrentSurface()
    {
        if (GetTree().Paused || _screenContext.GetValue(null) is not { } context ||
            _activeScreen.Invoke(context, null) is not Control screen || !Usable(screen)) return null;
        if (_shop.IsInstanceOfType(screen))
            return _open.GetValue(screen) is true && _inputBlocked.GetValue(screen) is false
                ? new Surface(screen, null, null) : null;
        var binding = _reward.Type.IsInstanceOfType(screen) ? _reward :
            _choose.Type.IsInstanceOfType(screen) ? _choose : null;
        if (binding == null || binding.Completion.GetValue(screen) is not { } source ||
            binding.Task.GetValue(source) is not Task { IsCompleted: false } task) return null;
        if (binding.Opened != null &&
            (Time.GetTicksMsec() - (ulong)binding.Opened.GetValue(screen) <= 350 ||
             binding.PeekButton.GetValue(screen) is GodotObject peek && _peeking.GetValue(peek) is true))
            return null;
        return new Surface(screen, binding, task);
    }

    private static bool Usable(Control node) =>
        IsInstanceValid(node) && !node.IsQueuedForDeletion() && node.IsVisibleInTree();

    private IEnumerable Options(Surface surface) => surface.Cards == null
        ? (IEnumerable)_slots.Invoke(surface.Screen, null)
        : ((Control)surface.Cards.Row.GetValue(surface.Screen)).GetChildren();

    private Choice ChoiceAt(Surface surface, Control option, Vector2 position)
    {
        if (!Usable(option)) return null;
        bool shop = surface.Cards == null;
        if (shop ? !_relic.IsInstanceOfType(option) :
            !_holderHitbox.DeclaringType.IsInstanceOfType(option) || _clickable.GetValue(option) is not true)
            return null;
        var hitbox = (shop ? _relicHitbox.GetValue(option) : _holderHitbox.GetValue(option)) as Control;
        if (!Usable(hitbox) || hitbox.MouseFilter == Control.MouseFilterEnum.Ignore ||
            _hitboxEnabled.GetValue(hitbox) is not true || !Contains(hitbox, position)) return null;
        object item = (shop ? _entry : _cardModel).GetValue(option);
        return item == null || shop && _stocked.GetValue(item) is not true ? null :
            new Choice(surface, option, hitbox, item);
    }

    private static bool Contains(Control control, Vector2 position) => new Rect2(Vector2.Zero, control.Size)
        .HasPoint(control.GetGlobalTransformWithCanvas().AffineInverse() * position);

    private bool StillAvailable(Choice choice, Surface surface) =>
        surface == choice.Surface && Usable(choice.Option) && Usable(choice.Hitbox) &&
        choice.Hitbox.MouseFilter != Control.MouseFilterEnum.Ignore &&
        surface.Screen.IsAncestorOf(choice.Option) && _hitboxEnabled.GetValue(choice.Hitbox) is true &&
        (surface.Cards == null
            ? ReferenceEquals(_entry.GetValue(choice.Option), choice.Item) && _stocked.GetValue(choice.Item) is true
            : choice.Option.GetParent() == surface.Cards.Row.GetValue(surface.Screen) as Control &&
              _clickable.GetValue(choice.Option) is true && ReferenceEquals(_cardModel.GetValue(choice.Option), choice.Item));

    public override void _Input(InputEvent input)
    {
        if (input is InputEventMouseMotion { Device: TouchDevice } motion && _pressed != null)
        {
            _moved |= motion.Position.DistanceSquaredTo(_pressPoint) > TapSlop * TapSlop;
            return;
        }
        if (input is InputEventMouseButton { ButtonIndex: MouseButton.Left } click)
            Guard(() => HandleClick(click));
        else if (input is InputEventKey { Pressed: true } or InputEventJoypadButton { Pressed: true } ||
            input is InputEventMouseMotion { Device: >= 0 } mouse && mouse.Relative.LengthSquared() >= 16)
        {
            _moved = true;
            ClearSelection();
        }
    }

    private void HandleClick(InputEventMouseButton click)
    {
        if (click.Device != TouchDevice)
        {
            _moved = true;
            if (_purchase is { IsCompleted: false } && CurrentSurface() is { Cards: null } shop)
                foreach (var option in Options(shop))
                    if (option is Control control && ChoiceAt(shop, control, click.Position) != null)
                    {
                        GetViewport().SetInputAsHandled();
                        break;
                    }
            ClearSelection();
            return;
        }
        if (!click.Pressed)
        {
            var pending = _pressed;
            _pressed = null;
            if (pending == null) return;
            GetViewport().SetInputAsHandled();
            if (!click.IsCanceled() && !_moved && click.Position.DistanceSquaredTo(_pressPoint) <= TapSlop * TapSlop &&
                StillAvailable(pending, CurrentSurface()) && Contains(pending.Hitbox, click.Position) &&
                (pending.Surface.Cards != null || _purchase is not { IsCompleted: false }))
            {
                _selected = pending;
                RefreshSelection();
            }
            return;
        }
        _pressed = null;
        if (_nativeActive && Usable(_nativeConfirm) && Contains(_nativeConfirm, click.Position)) return;
        if (_confirm.Visible && Contains(_confirm, click.Position)) return;
        ClearSelection();
        var surface = CurrentSurface();
        if (surface == null || !(surface.Cards == null ? RelicsEnabled : CardsEnabled)) return;
        foreach (var option in Options(surface))
        {
            if (option is not Control control || ChoiceAt(surface, control, click.Position) is not { } choice) continue;
            _pressed = choice;
            _pressPoint = click.Position;
            _moved = false;
            GetViewport().SetInputAsHandled();
            return;
        }
    }

    public override void _Process(double delta)
    {
        if (_purchase is { IsCompleted: true } finished)
        {
            _purchase = null;
            if (finished.Exception is { } error)
                _log("TOUCH CONFIRM purchase failed " + error.GetBaseException().GetType().Name);
        }
        if (_selected != null) Guard(RefreshSelection);
    }

    public override void _Notification(int what)
    {
        if (_confirm != null && what is (int)NotificationApplicationFocusOut or (int)NotificationApplicationPaused)
        {
            ClearSelection();
            _pressed = null;
        }
    }

    // Keep the game's positioning, release handling, sound and slide animation.
    // Each screen owns its button. Never reparent or wire a different Mod's control.
    private bool ShowNativeConfirm(Control screen)
    {
        if (_nativeFailed) return false;
        if (_nativeActive) return Usable(_nativeConfirm) && _nativeConfirm.GetParent() == screen;
        try
        {
            if (!IsInstanceValid(_nativeConfirm) || _nativeConfirm.IsQueuedForDeletion() ||
                _nativeConfirm.GetParent() != screen)
            {
                _nativeConfirm = screen.GetNodeOrNull<Control>("AirspireTouchConfirm");
                if (_nativeConfirm == null)
                {
                    using var scene = ResourceLoader.Load<PackedScene>("res://scenes/ui/confirm_button.tscn");
                    var button = scene?.Instantiate<Control>();
                    if (button == null) throw new InvalidOperationException("missing confirm scene");
                    try
                    {
                        if (_enableConfirm == null || _disableConfirm == null ||
                            !_enableConfirm.DeclaringType.IsInstanceOfType(button) ||
                            button.Connect("Released", Callable.From<Node>(OnNativeReleased)) != Error.Ok)
                            throw new InvalidOperationException("invalid confirm control");
                        button.Name = "AirspireTouchConfirm";
                        screen.AddChild(button);
                        _disableConfirm.Invoke(button, null);
                        _nativeConfirm = button;
                    }
                    catch { button.QueueFree(); throw; }
                    _log("TOUCH CONFIRM native ready " + screen.GetType().Name);
                }
            }
            _enableConfirm.Invoke(_nativeConfirm, null);
            _nativeActive = true;
            return true;
        }
        catch (Exception ex)
        {
            _nativeFailed = true;
            _log("TOUCH CONFIRM native fallback " + ex.GetBaseException().GetType().Name);
            return false;
        }
    }

    private void OnNativeReleased(Node source)
    {
        if (_nativeActive && source == _nativeConfirm && _selected != null &&
            (_selected.Surface.Cards == null ? RelicsEnabled : CardsEnabled))
            Confirm();
    }

    private void RefreshSelection()
    {
        if (!StillAvailable(_selected, CurrentSurface())) { ClearSelection(); return; }
        var hitbox = _selected.Hitbox;
        Rect2 rect = hitbox.GetGlobalTransformWithCanvas() * new Rect2(Vector2.Zero, hitbox.Size);
        _selection.Position = rect.Position - new Vector2(5, 5);
        _selection.Size = rect.Size + new Vector2(10, 10);
        _selection.Show();
        if (ShowNativeConfirm(_selected.Surface.Screen)) return;
        var area = TouchAssist.SafeGameplayArea(GetTree().Root);
        string label = "✓ " + _translate(_selected.Surface.Cards == null ? "Buy relic" : "Confirm card");
        if (_confirm.Text != label) _confirm.Text = label;
        _confirm.Size = _confirm.GetCombinedMinimumSize();
        _confirm.Position = new Vector2(area.End.X - _confirm.Size.X - 20,
            area.Position.Y + area.Size.Y * 0.73f - _confirm.Size.Y / 2);
        _confirm.Show();
    }

    private void Confirm() => Guard(() => {
        var choice = _selected;
        ClearSelection();
        if (choice == null || !StillAvailable(choice, CurrentSurface())) return;
        if (choice.Surface.Cards is { } cards)
            cards.Select.Invoke(choice.Surface.Screen, new object[] { choice.Option });
        else if (_purchase is not { IsCompleted: false })
            _purchase = (Task)_buy.Invoke(choice.Option, null);
    });

    private void ClearSelection()
    {
        _selected = null;
        _confirm.Hide();
        _selection.Hide();
        if (!_nativeActive) return;
        _nativeActive = false;
        if (IsInstanceValid(_nativeConfirm) && !_nativeConfirm.IsQueuedForDeletion() && _nativeConfirm.IsInsideTree())
            _disableConfirm.Invoke(_nativeConfirm, null);
    }

    private void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is TargetInvocationException or ObjectDisposedException)
        {
            ClearSelection();
            _log("TOUCH CONFIRM failed " + (ex.InnerException ?? ex).GetType().Name);
        }
    }
}
