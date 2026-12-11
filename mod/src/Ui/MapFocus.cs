using System.Collections.Generic;
using Godot;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using SpireAdvisor.Game;

namespace SpireAdvisor.Ui;

/// <summary>
/// Darkens map nodes the advisor does not recommend, so only the recommended next node (or the whole
/// recommended route) stays bright. Only the nodes' Modulate is touched and the original value is put back.
/// </summary>
public sealed class MapFocus
{
    private static readonly Color Dim = new Color(0.30f, 0.30f, 0.34f, 0.55f);
    private readonly Dictionary<NMapPoint, Color> _original = new Dictionary<NMapPoint, Color>();
    private readonly List<NMapPoint> _nodes = new List<NMapPoint>();
    private HashSet<MapPoint>? _dim;
    private double _nextFindMs;

    public void Set(HashSet<MapPoint>? dim)
    {
        _dim = dim;
    }

    public void Update(double nowMs)
    {
        try
        {
            NMapScreen? map = NMapScreen.Instance;
            if (_dim == null || _dim.Count == 0 || map == null || !GodotObject.IsInstanceValid(map) || !map.IsVisibleInTree())
            {
                Restore();
                return;
            }
            if (nowMs >= _nextFindMs || _nodes.Count == 0)
            {
                _nextFindMs = nowMs + 500;
                _nodes.Clear();
                _nodes.AddRange(Assist.FindAll<NMapPoint>(map));
            }
            foreach (NMapPoint n in _nodes)
            {
                if (!GodotObject.IsInstanceValid(n))
                {
                    continue;
                }
                if (_dim.Contains(n.Point))
                {
                    if (!_original.ContainsKey(n))
                    {
                        _original[n] = n.Modulate;
                    }
                    n.Modulate = Dim;
                }
                else if (_original.TryGetValue(n, out Color c))
                {
                    n.Modulate = c;
                    _original.Remove(n);
                }
            }
        }
        catch
        {
            _nodes.Clear();
        }
    }

    private void Restore()
    {
        if (_original.Count == 0)
        {
            return;
        }
        foreach (KeyValuePair<NMapPoint, Color> kv in _original)
        {
            try
            {
                if (GodotObject.IsInstanceValid(kv.Key))
                {
                    kv.Key.Modulate = kv.Value;
                }
            }
            catch
            {
            }
        }
        _original.Clear();
        _nodes.Clear();
    }
}
