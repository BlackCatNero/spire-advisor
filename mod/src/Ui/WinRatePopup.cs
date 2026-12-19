using System;
using System.Collections.Generic;
using Godot;

namespace SpireAdvisor.Ui;

/// <summary>
/// Damage-number style floating text for win-rate swings ("-3.2%p" falls in red, "+2.1%p" rises in green).
/// Purely visual and mouse-transparent.
/// </summary>
public sealed class WinRatePopup
{
    private sealed class Item
    {
        public Label Label = null!;
        public double Age;
        public bool Drop;
        public Vector2 Origin;
        public float Magnitude;
    }

    private const double Life = 1.7;
    private readonly CanvasLayer _layer;
    private readonly List<Item> _items = new List<Item>();
    private readonly float _scale;

    public WinRatePopup(Node parent, float scale)
    {
        _scale = Math.Clamp(scale, 0.65f, 1.8f);
        _layer = new CanvasLayer { Layer = 95, Name = "SpireAdvisorWinRatePopup" };
        parent.AddChild(_layer);
    }

    public void Show(double deltaPp, Vector2? anchor, string prefix = "")
    {
        try
        {
            if (!GodotObject.IsInstanceValid(_layer))
            {
                return;
            }
            Vector2 view = _layer.GetViewport()?.GetVisibleRect().Size ?? new Vector2(1920, 1080);
            Vector2 origin = anchor ?? new Vector2(view.X * 0.5f, 96f);
            bool drop = deltaPp < 0;
            float mag = (float)Math.Clamp(Math.Abs(deltaPp) / 10.0, 0.0, 1.0);
            Label l = new Label
            {
                Text = (string.IsNullOrEmpty(prefix) ? "" : prefix + " ") + (drop ? "-" : "+") + Math.Abs(deltaPp).ToString("0.0") + "%p",
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Font? font = Hud.BoldFont ?? Hud.BodyFont;
            if (font != null)
            {
                l.AddThemeFontOverride("font", font);
            }
            l.AddThemeFontSizeOverride("font_size", (int)((30 + 18 * mag) * _scale));
            l.AddThemeColorOverride("font_color", drop ? new Color(1f, 0.30f, 0.26f) : new Color(0.45f, 0.95f, 0.50f));
            l.AddThemeColorOverride("font_outline_color", new Color(0.05f, 0.06f, 0.08f, 1f));
            l.AddThemeConstantOverride("outline_size", (int)(10 * _scale));
            l.Modulate = new Color(1f, 1f, 1f, 0f);
            _layer.AddChild(l);
            // Stack a little lower when several swings arrive close together.
            int young = 0;
            foreach (Item it in _items)
            {
                if (it.Age < 0.5)
                {
                    young++;
                }
            }
            origin.Y += young * 34f * _scale;
            _items.Add(new Item { Label = l, Drop = drop, Origin = origin, Magnitude = mag });
            while (_items.Count > 6)
            {
                Free(_items[0]);
                _items.RemoveAt(0);
            }
        }
        catch (Exception e)
        {
            Log.Warn("win-rate popup failed: " + e.Message);
        }
    }

    /// <summary>Floating numbers. They are drawn, and they do not take clicks.</summary>
    public void CopyVisualRects(List<Rect2> rects)
    {
        foreach (Item it in _items)
        {
            if (!GodotObject.IsInstanceValid(it.Label) || !it.Label.Visible)
            {
                continue;
            }
            Rect2 r = it.Label.GetGlobalRect().Grow(8f);
            if (r.Size.X >= 2f && r.Size.Y >= 2f)
            {
                rects.Add(r);
            }
        }
    }

    public void Update(double dt)
    {
        if (_items.Count == 0)
        {
            return;
        }
        dt = Math.Clamp(dt, 0.0, 0.1);
        for (int i = _items.Count - 1; i >= 0; i--)
        {
            Item it = _items[i];
            it.Age += dt;
            if (it.Age >= Life || !GodotObject.IsInstanceValid(it.Label))
            {
                Free(it);
                _items.RemoveAt(i);
                continue;
            }
            Label l = it.Label;
            float t = (float)(it.Age / Life);
            Vector2 sz = l.Size;
            l.PivotOffset = sz * 0.5f;
            float pop = it.Age < 0.12 ? Mathf.Lerp(0.6f, 1.55f, (float)(it.Age / 0.12))
                : it.Age < 0.30 ? Mathf.Lerp(1.55f, 1.0f, (float)((it.Age - 0.12) / 0.18))
                : 1.0f;
            l.Scale = new Vector2(pop, pop);
            float eased = 1f - (1f - t) * (1f - t);
            float travel = eased * (56f + 44f * it.Magnitude) * _scale;
            float shake = it.Drop && it.Age < 0.35
                ? Mathf.Sin((float)it.Age * 70f) * 7f * (0.4f + it.Magnitude) * (float)(1.0 - it.Age / 0.35)
                : 0f;
            float y = it.Drop ? it.Origin.Y + travel : it.Origin.Y + 44f * _scale - travel;
            l.Position = new Vector2(it.Origin.X - sz.X * 0.5f + shake, y);
            float alpha = it.Age < 0.08 ? (float)(it.Age / 0.08) : t < 0.6f ? 1f : 1f - (t - 0.6f) / 0.4f;
            l.Modulate = new Color(1f, 1f, 1f, Math.Clamp(alpha, 0f, 1f));
        }
    }

    private static void Free(Item it)
    {
        try
        {
            if (GodotObject.IsInstanceValid(it.Label))
            {
                it.Label.QueueFree();
            }
        }
        catch
        {
        }
    }
}
