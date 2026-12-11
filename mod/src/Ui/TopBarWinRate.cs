using System;

namespace SpireAdvisor.Ui;

/// <summary>Win rate is published to the external window. Nothing is added to the game's top bar.</summary>
public sealed class TopBarWinRate : IDisposable
{
    public bool Enabled { get; set; }
    public double? Pwin { get; private set; }
    public bool InRun { get; private set; }

    public TopBarWinRate(bool enabled)
    {
        Enabled = enabled;
    }

    public void SetWinRate(double? pwin) => Pwin = pwin;

    public void Sync(bool inSoloRun) => InRun = inSoloRun;

    public void Dispose()
    {
    }
}
