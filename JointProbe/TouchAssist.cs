using System;
using System.Reflection;
using Godot;

internal partial class TouchAssist : CanvasLayer
{
    private const BindingFlags Members = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Instance | BindingFlags.Static;
    private PropertyInfo _handInstance, _holders, _cardNode, _selecting;
    private PropertyInfo _targetInstance, _selectionActive, _hoveredTarget;
    private FieldInfo _activePlay, _title, _description, _targetMode;
    private MethodInfo _cancel, _inPlayZone, _finishTargeting, _canPlayCards;
    private object _targetOnRelease;
    private Control _hand;
    private Button _read, _cancelButton;
    private AcceptDialog _reader;
    private Func<string, string> _translate;
    private Action<string> _log;
    private int _scale;
    private double _untilRefresh;
    private bool _cancelPress;
    internal bool CardGestures, TwoFingerReader;
    internal int HoldMs = 500;
    private bool _inspectOnRelease;
    private int _primaryTouch = -1;
    private Control _pressedCard, _previewCard;
    private Label _preview;
    private Vector2 _pressPosition;
    private ulong _pressedAt;

    internal void Bind(Assembly game, int scale, Func<string, string> translate, Action<string> log)
    {
        Type Find(string name) => game.GetType("MegaCrit.Sts2.Core.Nodes." + name, throwOnError: true);
        var hand = Find("Combat.NPlayerHand");
        var card = Find("Cards.NCard");
        var targeting = Find("Combat.NTargetManager");
        _handInstance = hand.GetProperty("Instance", Members);
        _holders = hand.GetProperty("CardHolderContainer", Members);
        _selecting = hand.GetProperty("IsInCardSelection", Members);
        _activePlay = hand.GetField("_currentCardPlay", Members);
        _cardNode = Find("Cards.Holders.NCardHolder").GetProperty("CardNode", Members);
        _title = card.GetField("_titleLabel", Members);
        _description = card.GetField("_descriptionLabel", Members);
        _cancel = Find("Combat.NCardPlay").GetMethod("CancelPlayCard", Members, Type.EmptyTypes);
        _inPlayZone = Find("Combat.NMouseCardPlay").GetMethod("IsCardInPlayZone", Members, Type.EmptyTypes);
        _canPlayCards = hand.GetMethod("CanPlayCards", Members, Type.EmptyTypes);
        _targetInstance = targeting.GetProperty("Instance", Members);
        _selectionActive = targeting.GetProperty("IsInSelection", Members);
        _hoveredTarget = targeting.GetProperty("HoveredNode", Members);
        _targetMode = targeting.GetField("_targetMode", Members);
        _finishTargeting = targeting.GetMethod("FinishTargeting", Members, new[] { typeof(bool) });
        if (_handInstance == null || _holders == null || _selecting == null || _activePlay == null ||
            _cardNode == null || _title == null || _description == null || _cancel == null || _inPlayZone == null ||
            _canPlayCards == null || _targetInstance == null || _selectionActive == null || _hoveredTarget == null ||
            _targetMode == null || _finishTargeting == null)
            throw new MissingMemberException("Touch assist game bindings");
        _targetOnRelease = Enum.Parse(_targetMode.FieldType, "ReleaseMouseToTarget");
        _scale = scale;
        _translate = translate;
        _log = log;
        Layer = 15;
        ProcessMode = ProcessModeEnum.Always;
    }

    public override void _Ready()
    {
        _preview = new Label { Visible = false, AutowrapMode = TextServer.AutowrapMode.WordSmart,
            MouseFilter = Control.MouseFilterEnum.Ignore, MaxLinesVisible = 8,
            TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis };
        _preview.AddThemeFontSizeOverride("font_size", 22 * _scale / 100);
        var panel = new StyleBoxFlat { BgColor = new Color("#102023f4") };
        panel.SetCornerRadiusAll(14);
        panel.SetContentMarginAll(14);
        _preview.AddThemeStyleboxOverride("normal", panel);
        AddChild(_preview);
        _read = AddButton("Read hand");
        _read.Pressed += ReadHand;
        _cancelButton = AddButton("Cancel card");
        _cancelButton.Pressed += () => Try(CancelCard);
    }

    private Button AddButton(string text)
    {
        var button = new Button {
            Text = _translate(text), CustomMinimumSize = new Vector2(140, 56),
            FocusMode = Control.FocusModeEnum.None, Visible = false
        };
        button.AddThemeFontSizeOverride("font_size", 24);
        AddChild(button);
        return button;
    }

    public override void _Process(double delta)
    {
        _untilRefresh -= delta;
        if (_untilRefresh > 0) return;
        _untilRefresh = 0.15;
        Try(RefreshHand);
    }

    private void RefreshHand()
    {
        _hand = (Control)_handInstance.GetValue(null);
        bool usable = HandUsable();
        if (!usable) _pressedCard = null;
        if (!usable && _reader != null) _reader.Hide();
        bool playing = usable && ActivePlay() != null;
        if (!usable || playing || !IsInstanceValid(_previewCard) || !_previewCard.IsVisibleInTree())
            _preview.Hide();
        _read.Visible = usable && !playing && _canPlayCards.Invoke(_hand, null) is true;
        _cancelButton.Visible = playing;

        if (!usable) return;
        var area = SafeGameplayArea(GetTree().Root);
        _read.Position = _cancelButton.Position =
            area.Position + new Vector2(18, Mathf.Round(area.Size.Y * 0.61f));
    }

    internal static Rect2 SafeGameplayArea(Window window)
    {
        Rect2 area = window.GetVisibleRect();
        if (OS.HasFeature("ios"))
        {
            Rect2 safe = DisplayServer.GetDisplaySafeArea();
            var inside = area.Intersection(window.GetScreenTransform().AffineInverse() * safe);
            if (inside.HasArea()) area = inside;
        }
        return area;
    }

    private bool HandUsable() => !GetTree().Paused && IsInstanceValid(_hand) &&
        _hand.IsVisibleInTree() && _selecting.GetValue(_hand) is false;

    private Node ActivePlay()
    {
        var play = _activePlay.GetValue(_hand) as Node;
        return IsInstanceValid(play) && play.IsInsideTree() && !play.IsQueuedForDeletion() ? play : null;
    }

    private void CancelCard()
    {
        if (HandUsable() && ActivePlay() is { } play) _cancel.Invoke(play, null);
    }

    private Control HandCardAt(Vector2 point)
    {
        if (_holders.GetValue(_hand) is not Control holders) return null;
        var hovered = GetViewport().GuiGetHoveredControl();
        if (hovered != null && hovered != holders && !holders.IsAncestorOf(hovered)) return null;
        Control candidate = null;
        foreach (var child in holders.GetChildren())
        {
            if (child is not Control holder || !holder.IsVisibleInTree() ||
                !_cardNode.DeclaringType.IsInstanceOfType(holder) ||
                _cardNode.GetValue(holder) is not Control card || !card.IsVisibleInTree()) continue;
            if (hovered != null && (hovered == holder || holder.IsAncestorOf(hovered))) return card;
            if (new Rect2(Vector2.Zero, holder.Size).HasPoint(holder.GetGlobalTransformWithCanvas().AffineInverse() * point))
                candidate = card;
        }
        return candidate;
    }

    private void PreviewCard(Control card, bool details)
    {
        if (!IsInstanceValid(card) || !HandUsable() || !card.IsVisibleInTree() || ActivePlay() != null ||
            _holders.GetValue(_hand) is not Control holders || !holders.IsAncestorOf(card)) return;
        if (details) { ReadHand(card); return; }
        if (_title.GetValue(card) is not Label title || _description.GetValue(card) is not RichTextLabel text) return;
        var area = SafeGameplayArea(GetTree().Root);
        var width = Mathf.Min(520, area.Size.X * 0.6f);
        _previewCard = card;
        _preview.Text = title.Text + "\n" + text.GetParsedText();
        _preview.Size = new Vector2(width, 0);
        _preview.Position = area.Position + new Vector2((area.Size.X - width) / 2, area.Size.Y * 0.09f);
        _preview.Show();
    }

    public override void _Input(InputEvent input)
    {
        // Touch indices need not start at zero. The emulated press arms tracking for a hand card.
        if (TwoFingerReader && _pressedCard != null && input is InputEventScreenTouch finger)
        {
            if (finger.Canceled) { _pressedCard = null; return; }
            if (finger.Pressed)
            {
                if (_primaryTouch < 0) _primaryTouch = finger.Index;
                else if (finger.Index != _primaryTouch) _inspectOnRelease = true;
            }
            // Let gameplay receive the mouse-up before opening the reader.
            return;
        }
        if (_pressedCard != null && input is InputEventMouseMotion motion &&
            motion.Position.DistanceTo(_pressPosition) > 32) _pressedCard = null;
        // Godot dispatches the emulated mouse event before the corresponding screen touch.
        if (_reader != null || input is not InputEventMouseButton {
                ButtonIndex: MouseButton.Left, Device: (int)InputEvent.DeviceIdEmulation } touch)
            return;
        Try(() => {
            if (!touch.Pressed && _cancelPress)
            {
                _cancelPress = false;
                GetViewport().SetInputAsHandled();
                return;
            }
            _cancelPress = false;
            if (!HandUsable()) { _pressedCard = null; return; }
            var play = ActivePlay();
            if ((CardGestures || TwoFingerReader) && touch.Pressed)
            {
                _primaryTouch = -1;
                _inspectOnRelease = false;
                _pressPosition = touch.Position;
                _pressedAt = Time.GetTicksMsec();
                _pressedCard = play == null ? HandCardAt(touch.Position) : null;
                if (_preview.Visible && _pressedCard == _previewCard) _pressedCard = null;
                _preview.Hide();
            }
            if (!touch.Pressed && _pressedCard != null)
            {
                var card = _pressedCard;
                _pressedCard = null;
                if (play == null && (CardGestures || _inspectOnRelease) && !touch.Canceled && touch.Position.DistanceTo(_pressPosition) <= 32)
                {
                    bool details = _inspectOnRelease || Time.GetTicksMsec() - _pressedAt >= (ulong)HoldMs;
                    Callable.From(() => Try(() => PreviewCard(card, details))).CallDeferred();
                }
            }
            if (play == null) return;
            if (touch.Pressed)
            {
                if (!_cancelButton.Visible || !_cancelButton.GetGlobalRect().HasPoint(touch.Position)) return;
                _cancelPress = true;
                CancelCard();
                GetViewport().SetInputAsHandled();
                return;
            }
            if (!_inPlayZone.DeclaringType.IsInstanceOfType(play)) return;
            if (_targetInstance.GetValue(null) is Node target && IsInstanceValid(target) &&
                _selectionActive.GetValue(target) is true)
            {
                if (!Equals(_targetMode.GetValue(target), _targetOnRelease) ||
                    _hoveredTarget.GetValue(target) is GodotObject hovered && IsInstanceValid(hovered)) return;
                _finishTargeting.Invoke(target, new object[] { true });
                if (ActivePlay() == play) _cancel.Invoke(play, null);
            }
            else
            {
                if (_inPlayZone.Invoke(play, null) is not false) return;
                _cancel.Invoke(play, null);
            }
            GetViewport().SetInputAsHandled();
        });
    }

    private void ReadHand() => ReadHand(null);
    private void ReadHand(Control selected) => Try(() => {
        _preview.Hide();
        if (_reader != null || !HandUsable() || _canPlayCards.Invoke(_hand, null) is not true ||
            _holders.GetValue(_hand) is not Control holders) return;
        var list = new VBoxContainer();
        var body = new RichTextLabel {
            AutowrapMode = TextServer.AutowrapMode.WordSmart,
            BbcodeEnabled = true, FitContent = true, ScrollActive = false,
            MouseFilter = Control.MouseFilterEnum.Ignore,
            SizeFlagsHorizontal = Control.SizeFlags.ExpandFill
        };
        body.AddThemeFontSizeOverride("normal_font_size", 28 * _scale / 100);
        body.AddThemeConstantOverride("line_spacing", 6);
        var scroll = new ScrollContainer {
            SizeFlagsVertical = Control.SizeFlags.ExpandFill,
            HorizontalScrollMode = ScrollContainer.ScrollMode.Disabled
        };
        scroll.AddChild(list);
        list.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        var layout = new VBoxContainer();
        var back = new Button { Text = _translate("Back to hand"), Visible = false };
        back.CustomMinimumSize = new Vector2(0, 52);
        back.Pressed += () => {
            body.Hide();
            list.Show();
            back.Hide();
            scroll.ScrollVertical = 0;
        };
        layout.AddChild(back);
        layout.AddChild(scroll);
        scroll.AddChild(body);
        body.Hide();
        foreach (var child in holders.GetChildren())
        {
            if (child is not Control holder || !holder.IsVisibleInTree() ||
                !_cardNode.DeclaringType.IsInstanceOfType(holder) ||
                _cardNode.GetValue(holder) is not Control card || !IsInstanceValid(card) ||
                _title.GetValue(card) is not Label title || _description.GetValue(card) is not RichTextLabel description)
                continue;
            string cardTitle = title.Text;
            string markup = description.BbcodeEnabled ? description.Text : "";
            string plain = markup.Length == 0 ? description.GetParsedText() : "";
            var effects = description.CustomEffects;
            var row = new Button {
                Text = cardTitle, CustomMinimumSize = new Vector2(0, 54),
                TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis,
                TooltipText = cardTitle
            };
            row.AddThemeFontSizeOverride("font_size", 24 * _scale / 100);
            row.Pressed += () => {
                body.Clear();
                body.CustomEffects = effects;
                body.AddText(cardTitle + "\n\n");
                if (markup.Length == 0) body.AddText(plain);
                else body.AppendText(markup);
                list.Hide();
                body.Show();
                back.Show();
                scroll.ScrollVertical = 0;
            };
            list.AddChild(row);
            if (card == selected) row.EmitSignal(BaseButton.SignalName.Pressed);
        }
        if (list.GetChildCount() == 0)
            list.AddChild(new Label { Text = _translate("No hand cards to read.") });

        var dialog = new AcceptDialog {
            Title = _translate("Read hand"), OkButtonText = _translate("Close"),
            Transient = true, Exclusive = true
        };
        _reader = dialog;
        dialog.VisibilityChanged += () => {
            if (dialog.Visible) return;
            _reader = null;
            dialog.QueueFree();
        };
        dialog.AddChild(layout);
        AddChild(dialog);
        var size = GetViewport().GetVisibleRect().Size;
        dialog.PopupCenteredClamped(new Vector2I((int)(size.X * 0.67f), (int)(size.Y * 0.70f)), 0.87f);
    });

    private void Try(Action action)
    {
        try { action(); }
        catch (TargetInvocationException ex)
        {
            _log("TOUCH unavailable " + (ex.InnerException ?? ex).GetType().Name);
            _reader?.Hide();
            Hide();
            SetProcess(false);
            SetProcessInput(false);
        }
    }
}
