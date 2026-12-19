using System;
using System.Collections.Generic;
using Godot;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Ui;

/// <summary>One option of a past decision, as shown in the feedback panel.</summary>
public sealed class FeedbackOption
{
    public string Label = "";
    public double? Prob;
    public Texture2D? Image;
    public bool Chosen;
    public bool AiTop;
}

/// <summary>A resolved decision: what was offered, what the advisor thought, what was actually picked.</summary>
public sealed class FeedbackEntry
{
    public string Kind = "";
    public int Act;
    public int Floor;
    public bool ByAi;
    public double? PwinBefore;
    public double? PwinAfter;
    public readonly List<FeedbackOption> Options = new List<FeedbackOption>();
}

/// <summary>
/// "Feedback" window: shows the most recent decisions as picture cards with the advisor's percentage for each
/// option, marking the option that was picked and the advisor's top choice.
/// </summary>
public sealed class FeedbackPanel
{
    public Func<int>? MaxHistoryProvider;
    private int MaxHistory => Math.Clamp(MaxHistoryProvider?.Invoke() ?? 20, 1, 200);
    private const int MaxCards = 8;

    private readonly CanvasLayer _layer;
    private readonly PanelContainer _panel;

    public void SetOpacity(float a)
    {
        if (_panel != null && GodotObject.IsInstanceValid(_panel))
        {
            _panel.Modulate = new Color(1f, 1f, 1f, Math.Clamp(a, 0.1f, 1f));
        }
    }
    private readonly Label _title;
    private readonly Label _pageLabel;
    private readonly Label _summary;
    private readonly HFlowContainer _cards;
    private readonly float _scale;
    private readonly List<FeedbackEntry> _history = new List<FeedbackEntry>();
    private int _index = -1;
    private bool _followLatest = true;

    public bool Visible => _layer.Visible;

    /// <summary>The feedback card, when it is open. Clicks outside it belong to the game.</summary>
    public void CopyInteractiveRects(List<Rect2> rects)
    {
        if (!Visible || !GodotObject.IsInstanceValid(_panel))
        {
            return;
        }
        Rect2 r = _panel.GetGlobalRect();
        if (r.Size.X >= 2f && r.Size.Y >= 2f)
        {
            rects.Add(r);
        }
    }

    private static string L3(string zh, string en, string ko) => Labels.Chinese ? zh : Labels.Ko(en, ko);

    public FeedbackPanel(Node parent, float scale)
    {
        _scale = scale;
        _layer = new CanvasLayer { Layer = 96, Name = "SpireAdvisorFeedback", Visible = false };
        parent.AddChild(_layer);

        CenterContainer center = new CenterContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        center.SetAnchorsPreset(Control.LayoutPreset.FullRect);
        _layer.AddChild(center);

        _panel = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Stop };
        StyleBoxFlat box = new StyleBoxFlat
        {
            BgColor = new Color(0.055f, 0.067f, 0.086f, 0.95f),
            BorderColor = new Color(Hud.Gold, 0.85f),
            ShadowColor = new Color(0f, 0f, 0f, 0.55f),
            ShadowSize = (int)(14 * scale),
        };
        box.SetBorderWidthAll(Math.Max(1, (int)(2 * scale)));
        box.SetCornerRadiusAll((int)(10 * scale));
        box.SetContentMarginAll(14 * scale);
        _panel.AddThemeStyleboxOverride("panel", box);
        _panel.CustomMinimumSize = new Vector2(560 * scale, 0);
        center.AddChild(_panel);

        VBoxContainer v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", (int)(8 * scale));
        _panel.AddChild(v);

        HBoxContainer head = new HBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        head.AddThemeConstantOverride("separation", (int)(8 * scale));
        v.AddChild(head);
        _title = MakeLabel(head, "", 16, Hud.Gold, bold: true);
        _title.SizeFlagsHorizontal = Control.SizeFlags.ExpandFill;
        Button prev = MakeButton(head, "◀");
        prev.Pressed += () => Step(-1);
        _pageLabel = MakeLabel(head, "", 12, Hud.Muted);
        Button next = MakeButton(head, "▶");
        next.Pressed += () => Step(+1);
        Button close = MakeButton(head, "✕");
        close.Pressed += () => _layer.Visible = false;

        _cards = new HFlowContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        _cards.AddThemeConstantOverride("h_separation", (int)(10 * scale));
        _cards.AddThemeConstantOverride("v_separation", (int)(10 * scale));
        _cards.CustomMinimumSize = new Vector2(4 * 150 * scale + 3 * 10 * scale, 0);
        v.AddChild(_cards);

        _summary = MakeLabel(v, "", 13, Hud.Cream);
        _summary.AutowrapMode = TextServer.AutowrapMode.WordSmart;
    }

    public void Toggle()
    {
        _layer.Visible = !_layer.Visible;
        if (_layer.Visible)
        {
            _followLatest = true;
            _index = _history.Count - 1;
            Rebuild();
        }
    }

    public void Clear()
    {
        if (_history.Count == 0)
        {
            return;
        }
        _history.Clear();
        _index = -1;
        if (_layer.Visible)
        {
            Rebuild();
        }
    }

    public void Add(FeedbackEntry entry)
    {
        _history.Add(entry);
        while (_history.Count > MaxHistory)
        {
            _history.RemoveAt(0);
            _index = Math.Max(0, _index - 1);
        }
        if (_followLatest || _index < 0)
        {
            _index = _history.Count - 1;
        }
        if (_layer.Visible)
        {
            Rebuild();
        }
    }

    /// <summary>The first win-rate estimate after a decision is that decision's "after" value.</summary>
    public void OnPwin(double pwin)
    {
        if (_history.Count == 0)
        {
            return;
        }
        FeedbackEntry last = _history[_history.Count - 1];
        if (last.PwinAfter.HasValue)
        {
            return;
        }
        last.PwinAfter = pwin;
        if (_layer.Visible && _index == _history.Count - 1)
        {
            Rebuild();
        }
    }

    public void StepHistory(int delta)
    {
        if (_layer.Visible)
        {
            Step(delta);
        }
    }

    private void Step(int delta)
    {
        if (_history.Count == 0)
        {
            return;
        }
        _index = Math.Clamp(_index + delta, 0, _history.Count - 1);
        _followLatest = _index == _history.Count - 1;
        Rebuild();
    }

    private void Rebuild()
    {
        foreach (Node child in _cards.GetChildren())
        {
            _cards.RemoveChild(child);
            child.QueueFree();
        }
        if (_index < 0 || _index >= _history.Count)
        {
            _title.Text = L3("选择反馈", "Choice Feedback", "선택 피드백");
            _pageLabel.Text = "0/0";
            _summary.Text = L3("还没有记录到选择。", "No decision recorded yet.", "아직 기록된 선택이 없습니다. 선택을 한 번 하면 여기에 나옵니다.");
            return;
        }
        FeedbackEntry e = _history[_index];
        string where = Labels.Chinese ? $"第{e.Act}幕 {e.Floor}层" : Labels.Ko($"Act {e.Act} · Floor {e.Floor}", $"{e.Act}막 {e.Floor}층");
        _title.Text = L3("选择反馈", "Choice Feedback", "선택 피드백") + " · " + where + " · " + e.Kind;
        _pageLabel.Text = (_index + 1) + "/" + _history.Count;

        int shown = 0;
        FeedbackOption? chosen = null, top = null;
        foreach (FeedbackOption o in e.Options)
        {
            if (o.Chosen) chosen = o;
            if (o.AiTop) top = o;
            if (shown < MaxCards)
            {
                _cards.AddChild(MakeCard(o, e.ByAi));
                shown++;
            }
        }

        List<string> parts = new List<string>();
        if (e.ByAi)
        {
            parts.Add(L3("AI 代为操作", "Played by the AI", "AI가 진행한 선택"));
        }
        else if (chosen != null && top != null)
        {
            bool agree = ReferenceEquals(chosen, top) || chosen.Label == top.Label;
            parts.Add(agree
                ? L3("✔ 与 AI 首选一致", "✔ Same as the AI's top pick", "✔ AI 1순위와 같은 선택")
                : L3("✘ 与 AI 首选不同", "✘ Different from the AI's top pick", "✘ AI 1순위와 다른 선택"));
        }
        if (e.PwinBefore.HasValue)
        {
            string before = (e.PwinBefore.Value * 100).ToString("0.0") + "%";
            if (e.PwinAfter.HasValue)
            {
                double d = (e.PwinAfter.Value - e.PwinBefore.Value) * 100;
                parts.Add(L3("胜率 ", "Win rate ", "승률 ") + before + " → " + (e.PwinAfter.Value * 100).ToString("0.0") + "% (" + (d >= 0 ? "+" : "") + d.ToString("0.0") + "%p)");
            }
            else
            {
                parts.Add(L3("胜率 ", "Win rate ", "승률 ") + before);
            }
        }
        _summary.Text = string.Join("   ·   ", parts);
    }

    private Control MakeCard(FeedbackOption o, bool byAi)
    {
        float w = 150 * _scale;
        Color border = o.Chosen && o.AiTop ? Hud.Good : o.Chosen ? Hud.Gold : o.AiTop ? Hud.Good : new Color(Hud.GoldDim, 0.45f);
        PanelContainer card = new PanelContainer { MouseFilter = Control.MouseFilterEnum.Ignore, CustomMinimumSize = new Vector2(w, 0) };
        StyleBoxFlat sb = new StyleBoxFlat
        {
            BgColor = o.Chosen ? new Color(Hud.Gold, 0.12f) : new Color(1f, 1f, 1f, 0.04f),
            BorderColor = border,
        };
        sb.SetBorderWidthAll(Math.Max(1, (int)((o.Chosen || o.AiTop ? 2 : 1) * _scale)));
        sb.SetCornerRadiusAll((int)(8 * _scale));
        sb.SetContentMarginAll(8 * _scale);
        card.AddThemeStyleboxOverride("panel", sb);

        VBoxContainer v = new VBoxContainer { MouseFilter = Control.MouseFilterEnum.Ignore };
        v.AddThemeConstantOverride("separation", (int)(4 * _scale));
        card.AddChild(v);

        Vector2 artSize = new Vector2(w - 16 * _scale, 100 * _scale);
        bool hasArt = false;
        try
        {
            hasArt = o.Image != null && GodotObject.IsInstanceValid(o.Image) && o.Image.GetWidth() > 0;
        }
        catch
        {
            hasArt = false;
        }
        if (hasArt)
        {
            TextureRect art = new TextureRect
            {
                Texture = o.Image,
                ExpandMode = TextureRect.ExpandModeEnum.IgnoreSize,
                StretchMode = TextureRect.StretchModeEnum.KeepAspectCentered,
                CustomMinimumSize = artSize,
                MouseFilter = Control.MouseFilterEnum.Ignore,
            };
            v.AddChild(art);
        }
        else
        {
            Label ph = MakeLabel(v, "◇", 30, new Color(Hud.GoldDim, 0.7f));
            ph.CustomMinimumSize = artSize;
            ph.HorizontalAlignment = HorizontalAlignment.Center;
            ph.VerticalAlignment = VerticalAlignment.Center;
        }

        Label name = MakeLabel(v, o.Label, 13, Hud.Cream, bold: true);
        name.AutowrapMode = TextServer.AutowrapMode.WordSmart;
        name.HorizontalAlignment = HorizontalAlignment.Center;
        name.CustomMinimumSize = new Vector2(artSize.X, 0);

        Label pct = MakeLabel(v, o.Prob.HasValue ? (o.Prob.Value * 100).ToString("0.0") + "%" : "—", 22,
            o.AiTop ? Hud.Good : Hud.Cream, bold: true);
        pct.HorizontalAlignment = HorizontalAlignment.Center;

        ProgressBar bar = new ProgressBar
        {
            MinValue = 0,
            MaxValue = 1,
            Value = Math.Clamp(o.Prob ?? 0, 0, 1),
            ShowPercentage = false,
            CustomMinimumSize = new Vector2(artSize.X, Math.Max(4, 6 * _scale)),
            MouseFilter = Control.MouseFilterEnum.Ignore,
        };
        StyleBoxFlat barBg = new StyleBoxFlat { BgColor = new Color(1f, 1f, 1f, 0.10f) };
        barBg.SetCornerRadiusAll(3);
        StyleBoxFlat barFill = new StyleBoxFlat { BgColor = o.AiTop ? Hud.Good : Hud.Gold };
        barFill.SetCornerRadiusAll(3);
        bar.AddThemeStyleboxOverride("background", barBg);
        bar.AddThemeStyleboxOverride("fill", barFill);
        v.AddChild(bar);

        List<string> tags = new List<string>();
        if (o.Chosen)
        {
            tags.Add(byAi ? L3("▶ AI 执行", "▶ AI played", "▶ AI 실행") : L3("▶ 我的选择", "▶ My pick", "▶ 내 선택"));
        }
        if (o.AiTop)
        {
            tags.Add(L3("★ AI 首选", "★ AI top", "★ AI 추천"));
        }
        Label tag = MakeLabel(v, string.Join("  ", tags), 12, o.AiTop ? Hud.Good : Hud.Gold, bold: true);
        tag.HorizontalAlignment = HorizontalAlignment.Center;
        tag.CustomMinimumSize = new Vector2(0, 16 * _scale);
        return card;
    }

    private Label MakeLabel(Control parent, string text, int size, Color color, bool bold = false)
    {
        Label l = new Label { Text = text, MouseFilter = Control.MouseFilterEnum.Ignore };
        Font? font = bold ? Hud.BoldFont : Hud.BodyFont;
        if (font != null)
        {
            l.AddThemeFontOverride("font", font);
        }
        l.AddThemeFontSizeOverride("font_size", Math.Max(9, (int)(size * _scale)));
        l.AddThemeColorOverride("font_color", color);
        parent.AddChild(l);
        return l;
    }

    private Button MakeButton(Control parent, string text)
    {
        Button b = new Button
        {
            Text = text,
            FocusMode = Control.FocusModeEnum.None,
            MouseFilter = Control.MouseFilterEnum.Stop,
            MouseDefaultCursorShape = Control.CursorShape.PointingHand,
        };
        if (Hud.BodyFont != null)
        {
            b.AddThemeFontOverride("font", Hud.BodyFont);
        }
        b.AddThemeFontSizeOverride("font_size", Math.Max(10, (int)(13 * _scale)));
        b.AddThemeColorOverride("font_color", Hud.Gold);
        b.AddThemeColorOverride("font_hover_color", Hud.Cream);
        StyleBoxFlat Box(float a)
        {
            StyleBoxFlat sb = new StyleBoxFlat { BgColor = new Color(Hud.Gold, a), BorderColor = new Color(Hud.Gold, 0.55f) };
            sb.SetBorderWidthAll(Math.Max(1, (int)_scale));
            sb.SetCornerRadiusAll(Math.Max(3, (int)(5 * _scale)));
            sb.ContentMarginLeft = sb.ContentMarginRight = 8 * _scale;
            sb.ContentMarginTop = sb.ContentMarginBottom = 2 * _scale;
            return sb;
        }
        b.AddThemeStyleboxOverride("normal", Box(0.10f));
        b.AddThemeStyleboxOverride("hover", Box(0.26f));
        b.AddThemeStyleboxOverride("pressed", Box(0.36f));
        parent.AddChild(b);
        return b;
    }
}
