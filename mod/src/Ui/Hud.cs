using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>One row of the recommendation list.</summary>
public struct HudRow
{
    public string Text;
    public double Prob;
    public double DeltaLogit;
    public bool Banned;
    public bool Best;
    public bool Pending;
    public Texture2D? Image;
    /// <summary>1-based hand or choice number, matching the number drawn above the card. 0 when the row is not a card.</summary>
    public int HandNumber;
}

/// <summary>True when a texture can actually be drawn. Atlas portraits sometimes report a zero size until the atlas is ready.</summary>
public static class HudArt
{
    public static bool Usable(Texture2D? tex)
    {
        if (tex == null)
        {
            return false;
        }
        try
        {
            if (!GodotObject.IsInstanceValid(tex))
            {
                return false;
            }
            if (tex.GetWidth() > 0 && tex.GetHeight() > 0)
            {
                return true;
            }
            return tex is AtlasTexture atlas && atlas.Atlas != null && GodotObject.IsInstanceValid(atlas.Atlas);
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// The in-game overlay: a CanvasLayer above the game UI with one dark, gold-trimmed panel in the style of the game's
/// own tooltips. No node subclass (a mod assembly has no Godot script glue): plain engine nodes, built once, updated in
/// place; dragging through the panel's gui_input signal. The panel only takes mouse input where it is drawn.
/// </summary>
public sealed class Hud
{
    public static readonly Color Gold = new Color(0.86f, 0.70f, 0.38f);
    public static readonly Color GoldDim = new Color(0.62f, 0.50f, 0.30f);
    public static readonly Color Cream = new Color(0.95f, 0.91f, 0.82f);
    public static readonly Color Muted = new Color(0.66f, 0.64f, 0.60f);
    public static readonly Color Good = new Color(0.47f, 0.84f, 0.52f);
    public static readonly Color Mid = new Color(0.96f, 0.77f, 0.33f);
    public static readonly Color Bad = new Color(0.92f, 0.43f, 0.35f);
    private static readonly Color BarBack = new Color(1f, 1f, 1f, 0.08f);
    private static readonly Color BarFill = new Color(0.36f, 0.70f, 0.78f, 0.95f);
    private static readonly Color BarBest = new Color(0.90f, 0.72f, 0.36f, 1f);

    /// <summary>The game's own fonts for the HUD (FontManager substitutes for zhs etc.); null = the project theme's default.</summary>
    public static Font? BodyFont, BoldFont;

    private const int MaxRows = 16;
    private const float BarWidth = 120f;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;
    private readonly Label _title;
    private readonly Label _model;
    private readonly Button _detailBtn;
    private readonly Button _hideBtn;
    private readonly Button _eyeBtn;
    private readonly Button _feedbackBtn;
    private readonly Button _miniFeedbackBtn;
    private readonly HBoxContainer _mini;

    /// <summary>Called by the Feedback buttons (HUD header and next to the eye icon).</summary>
    public Action? FeedbackRequested;

    public string ModelText { get; private set; } = "";
    public string WarningText { get; private set; } = "";
    public bool WarningSevere => _warningSevere;
    public string Status { get; private set; } = "";
    public string ContextText { get; private set; } = "";
    public string Footer { get; private set; } = "";
    public string ExtraTitle { get; private set; } = "";
    public string CoopBanner { get; private set; } = "";
    public double? Pwin { get; private set; }
    public double? Value { get; private set; }
    public double? Hp { get; private set; }
    public double? Floors { get; private set; }
    public double? LatencyMs { get; private set; }
    public List<HudRow> Rows { get; } = new List<HudRow>();
    public List<HudRow> ExtraRows { get; } = new List<HudRow>();
    private readonly Button _settingsBtn;
    private readonly Label _win;
    private readonly Label _value;
    private readonly Label _hp;
    private readonly Label _floors;
    private readonly Label _latency;
    private readonly Label _context;
    private readonly Label _coop;
    private readonly PanelContainer _warningPanel;
    private readonly StyleBoxFlat _warningStyle;
    private readonly Label _warning;
    private bool _warningSevere;
    private readonly Label _status;
    private readonly HBoxContainer _actionBar;
    private readonly Button[] _actionBtns = new Button[3];
    private readonly Action?[] _actionHandlers = new Action?[3];
    private string _actionSignature = "";
    private readonly VBoxContainer _rows;
    private readonly List<RowNodes> _rowNodes = new List<RowNodes>(MaxRows);
    private readonly Label _extraHeader;
    private readonly Label _footer;
    private readonly float _scale;
    private bool _dragging;
    private Vector2 _dragOffset;

    /// <summary>0 = basic (option cards in a row), 1 = detailed (metrics + full list), 2 = compact (small cards, no art).</summary>
    public int Mode { get; private set; }
    public bool Detailed => Mode == 1;
    private const int MaxCards = 4;

    // ---- Resize: drag the bottom-right corner; the whole panel is zoomed, and the factor is saved ----
    public Action<float>? Zoomed;
    public float Zoom { get; private set; } = 1f;
    private Label _grip = null!;
    private bool _resizing;
    private float _resizeStartZoom;
    private float _resizeStartDist;

    public void SetOpacity(float a)
    {
        a = Math.Clamp(a, 0.1f, 1f);
        _panel.Modulate = new Color(1f, 1f, 1f, a);
        _mini.Modulate = new Color(1f, 1f, 1f, 0.85f * a);
        if (_grip != null && GodotObject.IsInstanceValid(_grip))
        {
            _grip.Modulate = new Color(1f, 1f, 1f, a);
        }
    }

    public void SetZoom(float zoom)
    {
        Zoom = float.IsFinite(zoom) ? Math.Clamp(zoom, 0.5f, 2.5f) : 1f;
        _panel.Scale = new Vector2(Zoom, Zoom);
        ResetSize();
        PlaceGrip();
    }

    private void PlaceGrip()
    {
        if (_grip == null || !GodotObject.IsInstanceValid(_grip))
        {
            return;
        }
        _grip.Visible = _panel.Visible;
        Vector2 g = _grip.Size;
        _grip.Position = _panel.Position + _panel.Size * Zoom - g + new Vector2(2, 2) * _scale;
    }

    private void OnGripInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.DoubleClick)
            {
                _resizing = false;
                SetZoom(1f);
                Zoomed?.Invoke(Zoom);
            }
            else if (mb.Pressed)
            {
                _resizing = true;
                _resizeStartZoom = Zoom;
                _resizeStartDist = Math.Max(40f, (mb.GlobalPosition - _panel.Position).Length());
            }
            else if (_resizing)
            {
                _resizing = false;
                Zoomed?.Invoke(Zoom);
            }
            _grip.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _resizing)
        {
            float dist = (mm.GlobalPosition - _panel.Position).Length();
            Zoom = Math.Clamp(_resizeStartZoom * dist / _resizeStartDist, 0.5f, 2.5f);
            _panel.Scale = new Vector2(Zoom, Zoom);
            PlaceGrip();
            _grip.AcceptEvent();
        }
    }
    public Action<int>? ModeRequested;
    private readonly Button[] _modeTabs = new Button[3];
    private bool _thinking;

    private StyleBoxFlat ModeTabStyle(bool open, bool hover)
    {
        StyleBoxFlat st = new StyleBoxFlat
        {
            BgColor = open ? new Color(0.17f, 0.31f, 0.39f, 1f) : hover ? new Color(0.12f, 0.22f, 0.28f, 1f) : new Color(0.07f, 0.11f, 0.15f, 0.90f),
            BorderColor = open ? Gold : new Color(0.55f, 0.66f, 0.72f, hover ? 0.80f : 0.35f),
        };
        int w = open ? Math.Max(2, (int)(2 * _scale)) : Math.Max(1, (int)(1 * _scale));
        st.BorderWidthTop = w;
        st.BorderWidthLeft = w;
        st.BorderWidthRight = w;
        st.BorderWidthBottom = 0;
        int r = Math.Max(3, (int)(7 * _scale));
        st.CornerRadiusTopLeft = r;
        st.CornerRadiusTopRight = r;
        st.ContentMarginLeft = 9 * _scale;
        st.ContentMarginRight = 9 * _scale;
        st.ContentMarginTop = (open ? 5 : 3) * _scale;
        st.ContentMarginBottom = (open ? 5 : 3) * _scale;
        return st;
    }
    private HBoxContainer _cards = null!;
    private HBoxContainer _metricsRow = null!;
    private HSeparator _sep = null!;
    private string _detailKeyHint = "F7";
    private readonly List<CardNodes> _cardNodes = new List<CardNodes>();

    private sealed class CardNodes
    {
        public PanelContainer Root = null!;
        public StyleBoxFlat Style = null!;
        public Label Number = null!;
        public TextureRect Art = null!;
        public Label Placeholder = null!;
        public Label Name = null!;
        public Label Pct = null!;
        public ColorRect BarBg = null!;
        public ColorRect Fill = null!;
    }

    public void SetMode(int mode)
    {
        Mode = ((mode % 3) + 3) % 3;
        ApplyMode();
    }

    private void ApplyMode()
    {
        bool detail = Mode == 1;
        _metricsRow.Visible = detail;
        _context.Visible = detail;
        _sep.Visible = detail;
        _rows.Visible = detail;
        _model.Visible = detail;
        _cards.Visible = !detail;
        _title.Text = detail ? "◆ SpireAdvisor" : "◆";
        _panel.CustomMinimumSize = new Vector2(detail ? 520 * _scale : 0, 0);
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        string name = Mode switch
        {
            1 => zh ? "详细" : SpireAdvisor.Decisions.Labels.Ko("Detailed", "상세"),
            2 => zh ? "精简" : SpireAdvisor.Decisions.Labels.Ko("Compact", "간략히"),
            _ => zh ? "基本" : SpireAdvisor.Decisions.Labels.Ko("Basic", "기본"),
        };
        _ = name;
        _detailBtn.Visible = false;
        string[] tabNames =
        {
            zh ? "基本" : SpireAdvisor.Decisions.Labels.Ko("Basic", "기본"),
            zh ? "详细" : SpireAdvisor.Decisions.Labels.Ko("Detailed", "상세"),
            zh ? "精简" : SpireAdvisor.Decisions.Labels.Ko("Compact", "간략히"),
        };
        for (int i = 0; i < _modeTabs.Length; i++)
        {
            Button tb = _modeTabs[i];
            if (tb == null)
            {
                continue;
            }
            bool open = i == Mode;
            tb.Text = tabNames[i];
            tb.TooltipText = string.IsNullOrWhiteSpace(_detailKeyHint)
                ? ""
                : (zh ? $"{_detailKeyHint}：切换显示方式" : SpireAdvisor.Decisions.Labels.Ko($"{_detailKeyHint}: next view", $"{_detailKeyHint}: 다음 보기로 전환"));
            tb.AddThemeColorOverride("font_color", open ? Gold : Muted);
            tb.AddThemeColorOverride("font_hover_color", open ? Gold : Cream);
            StyleBoxFlat st = ModeTabStyle(open, false);
            tb.AddThemeStyleboxOverride("normal", st);
            tb.AddThemeStyleboxOverride("hover", open ? st : ModeTabStyle(false, true));
            tb.AddThemeStyleboxOverride("pressed", st);
        }
        ResetSize();
    }

    private CardNodes MakeCard(Control parent)
    {
        CardNodes c = new CardNodes();
        c.Root = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        c.Style = new StyleBoxFlat { BgColor = new Color(0.10f, 0.13f, 0.17f, 0.92f), BorderColor = new Color(GoldDim, 0.55f) };
        c.Style.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
        c.Style.SetCornerRadiusAll(Math.Max(3, (int)(7 * _scale)));
        c.Style.SetContentMarginAll(6 * _scale);
        c.Root.AddThemeStyleboxOverride("panel", c.Style);
        parent.AddChild(c.Root);
        VBoxContainer col = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        col.AddThemeConstantOverride("separation", (int)(3 * _scale));
        c.Root.AddChild(col);
        c.Number = MakeLabel(col, "", 16, Cream, bold: true);
        c.Number.HorizontalAlignment = HorizontalAlignment.Center;
        c.Art = new TextureRect
        {
            ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
            StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        col.AddChild(c.Art);
        c.Placeholder = MakeLabel(col, "◇", 26, GoldDim);
        c.Placeholder.HorizontalAlignment = HorizontalAlignment.Center;
        c.Name = MakeLabel(col, "", 13, Cream);
        c.Name.HorizontalAlignment = HorizontalAlignment.Center;
        c.Name.ClipText = true;
        c.Name.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        c.Pct = MakeLabel(col, "", 17, Cream, bold: true);
        c.Pct.HorizontalAlignment = HorizontalAlignment.Center;
        c.BarBg = new ColorRect { Color = new Color(1f, 1f, 1f, 0.10f), MouseFilter = Control.MouseFilterEnum.Ignore };
        col.AddChild(c.BarBg);
        c.Fill = new ColorRect { Color = BarFill, MouseFilter = Control.MouseFilterEnum.Ignore };
        c.BarBg.AddChild(c.Fill);
        return c;
    }

    private void FillCards(IReadOnlyList<HudRow> rows)
    {
        bool compact = Mode == 2;
        float w = (compact ? 96 : 118) * _scale;
        Vector2 artSize = new Vector2(w, 80 * _scale);
        bool anyArt = false;
        if (!compact && Mode != 1)
        {
            for (int i = 0; i < _cardNodes.Count && i < rows.Count; i++)
            {
                try
                {
                    Texture2D? t = rows[i].Image;
                    if (HudArt.Usable(t))
                    {
                        anyArt = true;
                        break;
                    }
                }
                catch
                {
                }
            }
        }
        for (int i = 0; i < _cardNodes.Count; i++)
        {
            CardNodes c = _cardNodes[i];
            if (Mode == 1 || i >= rows.Count)
            {
                c.Root.Visible = false;
                continue;
            }
            HudRow row = rows[i];
            c.Root.Visible = true;
            Texture2D? tex = null;
            if (!compact)
            {
                try
                {
                    if (HudArt.Usable(row.Image))
                    {
                        tex = row.Image;
                    }
                }
                catch
                {
                    tex = null;
                }
            }
            try
            {
                c.Art.Texture = tex;
            }
            catch
            {
                tex = null;
            }
            c.Art.Visible = tex != null;
            c.Art.CustomMinimumSize = artSize;
            c.Placeholder.Text = "";
            c.Placeholder.Visible = anyArt && tex == null;
            c.Placeholder.CustomMinimumSize = artSize;
            c.Number.Visible = row.HandNumber > 0;
            c.Number.Text = row.HandNumber > 0 ? row.HandNumber.ToString() : "";
            c.Number.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)((compact ? 14 : 16) * _scale)));
            c.Number.AddThemeColorOverride("font_color", row.Best ? Gold : Cream);
            string text = row.Text ?? "";
            int colon = text.IndexOf(": ", StringComparison.Ordinal);
            c.Name.Text = !compact && colon > 0 && colon + 2 < text.Length ? text.Substring(colon + 2) : text;
            c.Name.TooltipText = text;
            c.Name.CustomMinimumSize = new Vector2(w, 0);
            c.Name.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)((compact ? 12 : 13) * _scale)));
            c.Name.AddThemeColorOverride("font_color", (row.Banned || row.Pending) ? Muted : row.Best ? Gold : Cream);
            c.Pct.Text = row.Pending ? "…" : row.Banned ? "—" : (row.Prob * 100).ToString(row.Prob >= 0.995 ? "0" : row.Prob >= 0.1 ? "0.0" : "0.00") + "%";
            c.Pct.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)((compact ? 14 : 17) * _scale)));
            c.Pct.AddThemeColorOverride("font_color", row.Pending ? Muted : row.Best ? Gold : Cream);
            float barH = Math.Max(3, (compact ? 4 : 6) * _scale);
            c.BarBg.CustomMinimumSize = new Vector2(w, barH);
            c.Fill.Position = Vector2.Zero;
            c.Fill.Size = new Vector2(row.Pending ? 0 : (float)Math.Clamp(row.Prob, 0, 1) * w, barH);
            c.Fill.Color = row.Best ? BarBest : BarFill;
            c.Style.BgColor = row.Best ? new Color(0.22f, 0.18f, 0.08f, 0.94f) : new Color(0.10f, 0.13f, 0.17f, 0.92f);
            c.Style.BorderColor = row.Best ? Gold : new Color(GoldDim, 0.55f);
            c.Style.SetBorderWidthAll(Math.Max(1, (int)((row.Best ? 2 : 1) * _scale)));
            c.Style.SetContentMarginAll((compact ? 4 : 6) * _scale);
        }
    }

    public bool Visible => _panel.Visible;

    /// <summary>Screen rects that must receive clicks (the panel, the eye button, the resize grip).</summary>
    public void CopyInteractiveRects(List<Rect2> rects)
    {
        AddRect(rects, _panel);
        AddRect(rects, _mini);
        if (_grip != null)
        {
            AddRect(rects, _grip);
        }
    }

    private static void AddRect(List<Rect2> rects, Control c)
    {
        if (!GodotObject.IsInstanceValid(c) || !c.Visible)
        {
            return;
        }
        Rect2 r = c.GetGlobalRect();
        if (r.Size.X >= 2f && r.Size.Y >= 2f)
        {
            rects.Add(r);
        }
    }

    /// <summary>Header buttons (same as the detail / hide hotkeys) and the eye icon shown while hidden.</summary>
    public Action? DetailRequested;
    public Action? HideRequested;

    /// <summary>Called with the new position after a drag ends.</summary>
    public Action<Vector2>? Moved;

    /// <summary>Called when the user clicks the HUD header's Settings button.</summary>
    public Action? OpenSettings;

    private sealed class RowNodes
    {
        public PanelContainer Root = null!;
        public StyleBoxFlat Style = null!;
        public Label Rank = null!;
        public Label Text = null!;
        public ColorRect Fill = null!;
        public Label Pct = null!;
        public Label Delta = null!;
    }

    public Hud(Node parent, float scale, Vector2 position, bool visible, bool detailed)
    {
        _scale = scale;
        Mode = detailed ? 1 : 0;
        _layer = new CanvasLayer { Layer = 90, Name = "SpireAdvisorHud" };
        parent.AddChild(_layer);
        _panel = new PanelContainer { Name = "Panel", MouseFilter = Control.MouseFilterEnum.Stop };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.067f, 0.086f, 0.86f),
            BorderColor = new Color(Gold, 0.85f),
            ShadowColor = new Color(0f, 0f, 0f, 0.45f),
            ShadowSize = (int)(10 * scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * scale)));
        box.SetCornerRadiusAll((int)(10 * scale));
        box.SetContentMarginAll(12 * scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _layer.AddChild(_panel);

        VBoxContainer v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", (int)(4 * scale));
        _panel.AddChild(v);

        HBoxContainer head = Row(v, 8);
        _title = MakeLabel(head, "◆ SpireAdvisor", 17, Gold, bold: true);
        // View tabs (folder style): the open one is taller, lighter and gold-edged.
        HBoxContainer modeTabs = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkEnd };
        modeTabs.AddThemeConstantOverride("separation", (int)(2 * scale));
        head.AddChild(modeTabs);
        for (int i = 0; i < _modeTabs.Length; i++)
        {
            int tabMode = i;
            Button tb = MakeHeaderButton(modeTabs, "");
            tb.SizeFlagsVertical = Control.SizeFlags.ShrinkEnd;
            tb.Pressed += () => ModeRequested?.Invoke(tabMode);
            _modeTabs[i] = tb;
        }
        _model = MakeLabel(head, "", 13, Muted);
        _model.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        _model.ClipText = true;
        _model.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _feedbackBtn = MakeHeaderButton(head, "");
        _feedbackBtn.Pressed += () => FeedbackRequested?.Invoke();
        _feedbackBtn.Visible = false;
        _detailBtn = MakeHeaderButton(head, "");
        _detailBtn.Pressed += () => DetailRequested?.Invoke();
        _hideBtn = MakeHeaderButton(head, "");
        _hideBtn.Pressed += () => HideRequested?.Invoke();
        _settingsBtn = MakeHeaderButton(head, "⚙");
        _settingsBtn.Pressed += () => OpenSettings?.Invoke();

        ColorRect tabLine = new ColorRect
        {
            Color = new Color(Gold, 0.85f),
            CustomMinimumSize = new Vector2(0, Math.Max(1, (int)(2 * scale))),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        v.AddChild(tabLine);
        HBoxContainer metrics = Row(v, 14);
        _metricsRow = metrics;
        _win = MakeLabel(metrics, "", 18, Cream, bold: true);
        _win.MouseFilter = Control.MouseFilterEnum.Stop;
        _win.MouseDefaultCursorShape = Control.CursorShape.PointingHand;
        _win.GuiInput += e =>
        {
            if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left && mb.Pressed)
            {
                FeedbackRequested?.Invoke();
                _win.AcceptEvent();
            }
        };
        _value = MakeLabel(metrics, "", 15, Cream);
        _hp = MakeLabel(metrics, "", 15, Cream);
        _floors = MakeLabel(metrics, "", 15, Cream);
        _latency = MakeLabel(metrics, "", 13, Muted);

        _context = MakeLabel(v, "", 14, Gold);
        _context.ClipText = true;
        _context.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        _coop = MakeLabel(v, "", 13, Bad);
        _coop.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _coop.Visible = false;

        _warningPanel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, Visible = false };
        _warningStyle = new StyleBoxFlat
        {
            BgColor = new Color(0.28f, 0.14f, 0.04f, 0.88f),
            BorderColor = new Color(Mid, 0.92f),
        };
        _warningStyle.SetBorderWidthAll(Math.Max(1, (int)(1 * scale)));
        _warningStyle.SetCornerRadiusAll(Math.Max(3, (int)(6 * scale)));
        _warningStyle.ContentMarginLeft = 8 * scale;
        _warningStyle.ContentMarginRight = 8 * scale;
        _warningStyle.ContentMarginTop = 4 * scale;
        _warningStyle.ContentMarginBottom = 4 * scale;
        _warningPanel.AddThemeStyleboxOverride("panel", _warningStyle);
        v.AddChild(_warningPanel);
        _warning = MakeLabel(_warningPanel, "", 13, Mid, bold: true);
        _warning.AutowrapMode = TextServer.AutowrapMode.WordSmart;

        _status = MakeLabel(v, "", 14, Mid);
        _status.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        _status.Visible = false;

        _actionBar = Row(v, 8);
        _actionBar.Visible = false;
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            int slot = i;
            Button b = MakeHeaderButton(_actionBar, "");
            b.Visible = false;
            b.Pressed += () => _actionHandlers[slot]?.Invoke();
            _actionBtns[i] = b;
        }

        HSeparator sep = new HSeparator { MouseFilter = Control.MouseFilterEnum.Ignore };
        StyleBoxLine line = new StyleBoxLine { Color = new Color(Gold, 0.35f), Thickness = Math.Max(1, (int)scale) };
        sep.AddThemeStyleboxOverride("separator", line);
        v.AddChild(sep);
        _sep = sep;

        // Basic / compact view: the top options side by side, like the feedback window.
        _cards = Row(v, 6);
        for (int i = 0; i < MaxCards; i++)
        {
            _cardNodes.Add(MakeCard(_cards));
        }

        _rows = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _rows.AddThemeConstantOverride("separation", (int)(2 * scale));
        v.AddChild(_rows);
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes.Add(MakeRow(_rows));
        }
        _extraHeader = MakeLabel(v, "", 12, Muted);
        _footer = MakeLabel(v, "", 12, Muted);
        _footer.ClipText = true;
        _footer.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;

        v.MoveChild(_status, v.GetChildCount() - 1);
        _panel.GuiInput += OnGuiInput;
        _panel.Visible = visible;
        _panel.ResetSize();
        Vector2 vp = parent.GetViewport()?.GetVisibleRect().Size ?? Vector2.Zero;
        if ((vp.X <= 0 || vp.Y <= 0) && parent is Window hostWindow && hostWindow.Size.X > 0 && hostWindow.Size.Y > 0)
        {
            vp = new Vector2(hostWindow.Size.X, hostWindow.Size.Y);
        }
        if (vp.X <= 0 || vp.Y <= 0)
        {
            vp = new Vector2(1920, 1080);
        }
        if (position.X < 0)
        {
            position = new Vector2(vp.X - 560 * scale - 24, position.Y);
        }
        position.X = Math.Clamp(position.X, 0, Math.Max(0, vp.X - 180 * scale));
        position.Y = Math.Clamp(position.Y, 0, Math.Max(0, vp.Y - 80 * scale));
        _panel.Position = position;
        _panel.CustomMinimumSize = new Vector2(520 * scale, 0);
        // Eye icon: the only thing left on screen while the HUD is hidden; click to bring it back.
        _mini = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _mini.AddThemeConstantOverride("separation", (int)(6 * scale));
        _mini.Modulate = new Color(1f, 1f, 1f, 0.85f);
        _layer.AddChild(_mini);
        _eyeBtn = MakeHeaderButton(_mini, "👁");
        _eyeBtn.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)(17 * scale)));
        _eyeBtn.GuiInput += OnEyeInput;
        _miniFeedbackBtn = MakeHeaderButton(_mini, "");
        _miniFeedbackBtn.Pressed += () => FeedbackRequested?.Invoke();
        _miniFeedbackBtn.Visible = false;
        Button miniSettingsBtn = MakeHeaderButton(_mini, "⚙");
        miniSettingsBtn.AddThemeFontSizeOverride("font_size", Math.Max(12, (int)(17 * scale)));
        miniSettingsBtn.TooltipText = SpireAdvisor.Decisions.Labels.Chinese ? "设置" : SpireAdvisor.Decisions.Labels.Ko("Settings", "설정");
        miniSettingsBtn.Pressed += () => OpenSettings?.Invoke();
        _mini.Position = position;
        _mini.Visible = !visible;
        _grip = MakeLabel(_layer, "◢", 16, new Color(Gold, 0.85f));
        _grip.MouseFilter = Control.MouseFilterEnum.Stop;
        _grip.MouseDefaultCursorShape = Control.CursorShape.Fdiagsize;
        _grip.TooltipText = SpireAdvisor.Decisions.Labels.Chinese ? "拖动调整大小 · 双击恢复" : SpireAdvisor.Decisions.Labels.Ko("Drag to resize · double-click to reset", "끌어서 크기 조절 · 두 번 누르면 원래 크기");
        _grip.GuiInput += OnGripInput;
        _panel.ItemRectChanged += PlaceGrip;
        SetKeysHint("F7", "F8", "F11");
        ApplyMode();
        PlaceGrip();
    }

    public Vector2 Position => _panel.Position;

    public void SetKeysHint(string detail, string toggle, string settings = "F11")
    {
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _detailKeyHint = detail;
        _hideBtn.Text = zh ? $"隐藏({toggle})" : SpireAdvisor.Decisions.Labels.Ko($"Hide({toggle})", $"숨기기({toggle})");
        string fb = zh ? "反馈" : SpireAdvisor.Decisions.Labels.Ko("Feedback", "피드백");
        _feedbackBtn.Text = fb;
        _miniFeedbackBtn.Text = fb;
        _win.TooltipText = zh ? "点击查看刚才选择的反馈" : SpireAdvisor.Decisions.Labels.Ko("Click: feedback on your last decision", "누르면 방금 선택의 피드백 보기");
        _feedbackBtn.TooltipText = _miniFeedbackBtn.TooltipText = zh ? "查看刚才选择的各选项概率" : SpireAdvisor.Decisions.Labels.Ko("Show the percentages of the last decision's options", "방금 선택지들의 확률 보기");
        _eyeBtn.TooltipText = zh ? $"显示 SpireAdvisor ({toggle})" : SpireAdvisor.Decisions.Labels.Ko($"Show SpireAdvisor ({toggle})", $"SpireAdvisor 보이기 ({toggle})");
        _settingsBtn.Text = zh ? $"⚙ 设置({settings})" : SpireAdvisor.Decisions.Labels.Ko($"⚙ Settings({settings})", $"⚙ 설정({settings})");
        _settingsBtn.TooltipText = zh ? $"打开 SpireAdvisor 时长与偏好设置 ({settings})" : SpireAdvisor.Decisions.Labels.Ko($"Open SpireAdvisor timing & preferences ({settings})", $"SpireAdvisor 설정 열기 ({settings})");
    }

    private Button MakeHeaderButton(Node parent, string text)
    {
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        Font? font = BodyFont;
        if (font != null)
        {
            b.AddThemeFontOverride("font", font);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(12 * _scale)));
        b.AddThemeColorOverride("font_color", Gold);
        b.AddThemeColorOverride("font_hover_color", Cream);
        b.AddThemeColorOverride("font_pressed_color", Cream);

        StyleBoxFlat MakeBtnBox(Color bg, Color border)
        {
            StyleBoxFlat sb = new StyleBoxFlat { BgColor = bg, BorderColor = border };
            sb.SetBorderWidthAll(Math.Max(1, (int)(1 * _scale)));
            sb.SetCornerRadiusAll(Math.Max(3, (int)(5 * _scale)));
            sb.ContentMarginLeft = 7 * _scale;
            sb.ContentMarginRight = 7 * _scale;
            sb.ContentMarginTop = 2 * _scale;
            sb.ContentMarginBottom = 2 * _scale;
            return sb;
        }

        b.AddThemeStyleboxOverride("normal", MakeBtnBox(new Color(Gold, 0.10f), new Color(Gold, 0.50f)));
        b.AddThemeStyleboxOverride("hover", MakeBtnBox(new Color(Gold, 0.24f), new Color(Gold, 0.90f)));
        b.AddThemeStyleboxOverride("pressed", MakeBtnBox(new Color(Gold, 0.34f), Gold));
        parent.AddChild(b);
        return b;
    }

    public void Toggle() => SetVisible(!_panel.Visible);

    public void SetVisible(bool visible)
    {
        _panel.Visible = visible;
        _mini.Position = _panel.Position;
        _mini.Visible = !visible;
        if (!visible)
        {
            _dragging = false;
            _resizing = false;
        }
        PlaceGrip();
    }

    private void ResetSize()
    {
        _panel.ResetSize();
        Vector2 vp = _panel.GetViewportRect().Size;
        if (vp.X <= 0 || vp.Y <= 0)
        {
            return;
        }
        Vector2 sz = _panel.Size * Zoom;
        Vector2 p = _panel.Position;
        p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - sz.X));
        p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - sz.Y));
        _panel.Position = p;
    }

    public void ToggleDetail() => SetMode(Mode + 1);

    private HBoxContainer Row(Control parent, int sep)
    {
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(sep * _scale));
        parent.AddChild(h);
        return h;
    }

    private Label MakeLabel(Node parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore, VerticalAlignment = VerticalAlignment.Center };
        Font? font = bold ? BoldFont ?? BodyFont : BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", (int)(size * _scale));
        l.AddThemeColorOverride("font_color", color);
        l.AddThemeColorOverride("font_outline_color", new Color(0f, 0f, 0f, 0.85f));
        l.AddThemeConstantOverride("outline_size", Math.Max(1, (int)(3 * _scale)));
        parent.AddChild(l);
        return l;
    }

    private RowNodes MakeRow(Control parent)
    {
        RowNodes r = new RowNodes();
        r.Root = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        r.Style = new StyleBoxFlat { BgColor = new Color(0, 0, 0, 0) };
        r.Style.SetCornerRadiusAll((int)(5 * _scale));
        r.Style.ContentMarginLeft = 6 * _scale;
        r.Style.ContentMarginRight = 6 * _scale;
        r.Style.ContentMarginTop = 1 * _scale;
        r.Style.ContentMarginBottom = 1 * _scale;
        r.Root.AddThemeStyleboxOverride("panel", r.Style);
        parent.AddChild(r.Root);
        HBoxContainer h = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        h.AddThemeConstantOverride("separation", (int)(8 * _scale));
        r.Root.AddChild(h);
        r.Rank = MakeLabel(h, "", 14, GoldDim);
        r.Rank.CustomMinimumSize = new Vector2(22 * _scale, 0);
        r.Text = MakeLabel(h, "", 15, Cream);
        r.Text.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        r.Text.ClipText = true;
        r.Text.TextOverrunBehavior = TextServer.OverrunBehavior.TrimEllipsis;
        r.Text.CustomMinimumSize = new Vector2(200 * _scale, 0);
        Control bar = new Control { CustomMinimumSize = new Vector2(BarWidth * _scale, 10 * _scale), MouseFilter = Control.MouseFilterEnum.Ignore, SizeFlagsVertical = Control.SizeFlags.ShrinkCenter };
        ColorRect back = new ColorRect { Color = BarBack, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(BarWidth * _scale, 10 * _scale) };
        r.Fill = new ColorRect { Color = BarFill, MouseFilter = Control.MouseFilterEnum.Ignore, Size = new Vector2(0, 10 * _scale) };
        bar.AddChild(back);
        bar.AddChild(r.Fill);
        h.AddChild(bar);
        r.Pct = MakeLabel(h, "", 15, Cream);
        r.Pct.CustomMinimumSize = new Vector2(62 * _scale, 0);
        r.Pct.HorizontalAlignment = HorizontalAlignment.Right;
        r.Delta = MakeLabel(h, "", 12, Muted);
        r.Delta.CustomMinimumSize = new Vector2(52 * _scale, 0);
        r.Delta.HorizontalAlignment = HorizontalAlignment.Right;
        r.Root.Visible = false;
        return r;
    }

    private bool _eyeDown, _eyeDragged;
    private Vector2 _eyeDownAt, _eyeOffset;

    /// <summary>Eye icon: a plain click shows the HUD again, a drag moves it (and the hidden HUD with it).</summary>
    private void OnEyeInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _eyeDown = true;
                _eyeDragged = false;
                _eyeDownAt = mb.GlobalPosition;
                _eyeOffset = mb.GlobalPosition - _mini.Position;
            }
            else if (_eyeDown)
            {
                _eyeDown = false;
                if (_eyeDragged)
                {
                    Moved?.Invoke(_panel.Position);
                }
                else
                {
                    HideRequested?.Invoke();
                }
            }
            _eyeBtn.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _eyeDown)
        {
            if (!_eyeDragged && mm.GlobalPosition.DistanceTo(_eyeDownAt) < 6f)
            {
                return;
            }
            _eyeDragged = true;
            Vector2 vp = _panel.GetViewportRect().Size;
            Vector2 p = mm.GlobalPosition - _eyeOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _mini.Size.X));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 40));
            _mini.Position = p;
            _panel.Position = p;
            _eyeBtn.AcceptEvent();
        }
    }

    private void OnGuiInput(InputEvent e)
    {
        if (e is InputEventMouseButton mb && mb.ButtonIndex == MouseButton.Left)
        {
            if (mb.Pressed)
            {
                _dragging = true;
                _dragOffset = mb.GlobalPosition - _panel.Position;
            }
            else if (_dragging)
            {
                _dragging = false;
                Moved?.Invoke(_panel.Position);
            }
            _panel.AcceptEvent();
        }
        else if (e is InputEventMouseMotion mm && _dragging)
        {
            Vector2 vp = _panel.GetViewportRect().Size;
            Vector2 p = mm.GlobalPosition - _dragOffset;
            p.X = Math.Clamp(p.X, 0, Math.Max(0, vp.X - _panel.Size.X * Zoom));
            p.Y = Math.Clamp(p.Y, 0, Math.Max(0, vp.Y - 40));
            _panel.Position = p;
            _panel.AcceptEvent();
        }
    }

    public void SetModel(string text)
    {
        ModelText = text ?? "";
        _model.Text = ModelText;
    }

    public void SetCoopBanner(string? text)
    {
        CoopBanner = text ?? "";
        bool vis = CoopBanner.Length > 0;
        if (_coop.Visible != vis || _coop.Text != CoopBanner)
        {
            _coop.Visible = vis;
            _coop.Text = CoopBanner;
            ResetSize();
        }
    }

    public void SetWarning(string? text, bool severe = false)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        WarningText = t;
        if (_warningPanel.Visible != vis || _warning.Text != t || _warningSevere != severe)
        {
            _warningPanel.Visible = vis;
            _warning.Text = t;
            _warningSevere = severe;
            Color accent = severe ? Bad : Mid;
            _warningStyle.BgColor = severe
                ? new Color(0.30f, 0.07f, 0.06f, 0.92f)
                : new Color(0.28f, 0.14f, 0.04f, 0.88f);
            _warningStyle.BorderColor = new Color(accent, 0.92f);
            _warning.AddThemeColorOverride("font_color", accent);
            ResetSize();
        }
    }

    public void SetStatus(string? text)
    {
        bool vis = !string.IsNullOrEmpty(text);
        string t = text ?? "";
        Status = t;
        if (_status.Visible != vis || _status.Text != t)
        {
            _status.Visible = vis;
            _status.Text = t;
            ResetSize();
        }
    }

    public void SetQuickActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        int count = actions == null ? 0 : Math.Min(actions.Count, _actionBtns.Length);
        string sig = count == 0 ? "" : string.Join("|", System.Linq.Enumerable.Take(System.Linq.Enumerable.Select(actions!, a => a.Label), count));
        if (sig == _actionSignature)
        {
            for (int i = 0; i < count; i++)
            {
                _actionHandlers[i] = actions![i].OnClick;
            }
            return;
        }
        _actionSignature = sig;
        _actionBar.Visible = count > 0;
        for (int i = 0; i < _actionBtns.Length; i++)
        {
            if (i < count)
            {
                _actionBtns[i].Text = actions![i].Label;
                _actionBtns[i].Visible = true;
                _actionHandlers[i] = actions[i].OnClick;
            }
            else
            {
                _actionBtns[i].Visible = false;
                _actionHandlers[i] = null;
            }
        }
        ResetSize();
    }

    public void SetContext(string text)
    {
        ContextText = text ?? "";
        _context.Text = ContextText;
    }

    public static Color WinColor(double p) => p >= 0.6 ? Good : p >= 0.3 ? Mid : Bad;

    public void SetMetrics(double? pwin, double? value, double? hp, double? floors, double? ms)
    {
        Pwin = pwin;
        Value = value;
        Hp = hp;
        Floors = floors;
        LatencyMs = ms;
        bool zh = SpireAdvisor.Decisions.Labels.Chinese;
        _win.Text = pwin.HasValue ? (zh ? "胜率 " : SpireAdvisor.Decisions.Labels.Ko("P(win) ", "승률 ")) + (pwin.Value * 100).ToString("0.0") + "%" : (zh ? "胜率 —" : SpireAdvisor.Decisions.Labels.Ko("P(win) —", "승률 —"));
        _win.AddThemeColorOverride("font_color", pwin.HasValue ? WinColor(pwin.Value) : Muted);
        _value.Text = value.HasValue ? "V " + value.Value.ToString("0.000") : "";
        _hp.Visible = hp.HasValue;
        _hp.Text = hp.HasValue ? (zh ? "战后HP " : SpireAdvisor.Decisions.Labels.Ko("HP after ", "전투 후 HP ")) + (hp.Value * 100).ToString("0") + "%" : "";
        _floors.Text = floors.HasValue ? (zh ? "剩余 " : SpireAdvisor.Decisions.Labels.Ko("floors ", "남은 층 ")) + floors.Value.ToString("0.0") + (zh ? " 层" : "") : "";
        _latency.Text = ms.HasValue ? ms.Value.ToString("0") + " ms" : "";
    }

    /// <summary>The ranked rows, then the extra rows (end turn / potions outside the top N) under a small header.</summary>
    public void SetRows(IReadOnlyList<HudRow> rows, IReadOnlyList<HudRow> extra, string extraTitle, string footer)
    {
        Rows.Clear();
        ExtraRows.Clear();
        if (rows != null)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                Rows.Add(rows[i]);
            }
        }
        if (extra != null)
        {
            for (int i = 0; i < extra.Count; i++)
            {
                ExtraRows.Add(extra[i]);
            }
        }
        ExtraTitle = extraTitle ?? "";
        Footer = footer ?? "";
        int n = 0;
        for (int i = 0; i < rows.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], (i + 1).ToString(), rows[i]);
        }
        for (int i = 0; i < extra.Count && n < MaxRows; i++, n++)
        {
            Fill(_rowNodes[n], "·", extra[i]);
        }
        for (int i = n; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _extraHeader.Visible = false;
        _ = extraTitle;
        _thinking = rows.Count > 0 && rows[0].Pending;
        _footer.Visible = (Detailed || _thinking) && footer.Length > 0;
        _footer.Text = footer;
        FillCards(rows);
        ResetSize();
    }

    private void Fill(RowNodes r, string rank, HudRow row)
    {
        r.Root.Visible = true;
        r.Rank.Text = row.Best ? "▶" : rank;
        r.Rank.AddThemeColorOverride("font_color", row.Best ? Gold : GoldDim);
        r.Text.Text = row.HandNumber > 0 ? row.HandNumber + "  " + row.Text : row.Text;
        r.Text.AddThemeColorOverride("font_color", (row.Banned || row.Pending) ? Muted : row.Best ? Gold : Cream);
        r.Style.BgColor = row.Best ? new Color(Gold, 0.13f) : new Color(0, 0, 0, 0);
        float w = row.Pending ? 0f : (float)Math.Clamp(row.Prob, 0, 1) * BarWidth * _scale;
        r.Fill.Size = new Vector2(Math.Max(w, (!row.Pending && row.Prob > 0) ? 2 * _scale : 0), 10 * _scale);
        r.Fill.Color = row.Best ? BarBest : BarFill;
        r.Pct.Text = row.Pending ? "…" : row.Banned ? "—" : (row.Prob * 100).ToString(row.Prob >= 0.995 ? "0" : row.Prob >= 0.1 ? "0.0" : "0.00") + "%";
        r.Pct.AddThemeColorOverride("font_color", row.Pending ? Muted : row.Best ? Gold : Cream);
        r.Delta.Visible = Detailed;
        r.Delta.Text = row.Pending ? "…" : row.Banned ? "ban" : "Δ" + row.DeltaLogit.ToString("0.00");
    }

    public void ClearRows()
    {
        Rows.Clear();
        ExtraRows.Clear();
        ExtraTitle = "";
        Footer = "";
        for (int i = 0; i < MaxRows; i++)
        {
            _rowNodes[i].Root.Visible = false;
        }
        _extraHeader.Visible = false;
        _footer.Visible = false;
        FillCards(Array.Empty<HudRow>());
        ResetSize();
    }
}
