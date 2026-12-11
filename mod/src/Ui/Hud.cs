using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>One row of the recommendation list, shown by the external window.</summary>
public struct HudRow
{
    public string Text;
    public double Prob;
    public double DeltaLogit;
    public bool Banned;
    public bool Best;
    public bool Pending;
}

/// <summary>
/// Headless recommendation state. The game window is not touched; <see cref="ExternalBridge"/> publishes this to the external GUI.
/// Color and font fields stay so the rest of the mod can still resolve the game's fonts without drawing them.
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

    public static Font? BodyFont, BoldFont;

    public bool Detailed { get; private set; }
    public bool Visible { get; private set; }
    public string ModelText { get; private set; } = "";
    public string WarningText { get; private set; } = "";
    public bool WarningSevere { get; private set; }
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
    public List<string> QuickActionLabels { get; } = new List<string>();

    public Action<Vector2>? Moved;
    public Action? OpenSettings;

    public Hud(Node parent, float scale, Vector2 position, bool visible, bool detailed)
    {
        Visible = visible;
        Detailed = detailed;
        _ = parent;
        _ = scale;
        _ = position;
    }

    public Vector2 Position => new Vector2(0, 0);

    public void SetKeysHint(string detail, string toggle, string settings = "F11")
    {
        _ = detail;
        _ = toggle;
        _ = settings;
    }

    public void Toggle() => Visible = !Visible;

    public void SetVisible(bool visible) => Visible = visible;

    public void ToggleDetail() => Detailed = !Detailed;

    public void SetModel(string text) => ModelText = text ?? "";

    public void SetWarning(string? text, bool severe = false)
    {
        WarningText = text ?? "";
        WarningSevere = severe && WarningText.Length > 0;
    }

    public void SetStatus(string? text) => Status = text ?? "";

    public void SetCoopBanner(string? text) => CoopBanner = text ?? "";

    public void SetQuickActions(IReadOnlyList<(string Label, Action OnClick)>? actions)
    {
        QuickActionLabels.Clear();
        if (actions == null)
        {
            return;
        }
        for (int i = 0; i < actions.Count; i++)
        {
            QuickActionLabels.Add(actions[i].Label);
        }
    }

    public void SetContext(string text) => ContextText = text ?? "";

    public static Color WinColor(double p) => p >= 0.6 ? Good : p >= 0.3 ? Mid : Bad;

    public void SetMetrics(double? pwin, double? value, double? hp, double? floors, double? ms)
    {
        Pwin = pwin;
        Value = value;
        Hp = hp;
        Floors = floors;
        LatencyMs = ms;
    }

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
    }

    public void ClearRows()
    {
        Rows.Clear();
        ExtraRows.Clear();
        ExtraTitle = "";
        Footer = "";
    }
}
