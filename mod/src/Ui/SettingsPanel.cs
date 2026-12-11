using System;
using System.Collections.Generic;
using Godot;
using SpireAdvisor.Net;

namespace SpireAdvisor.Ui;

public readonly struct ModelOption
{
    public readonly string Id;
    public readonly string File;
    public readonly string Character;
    public readonly bool Active;
    public readonly bool Failed;
    public readonly bool IsDread;

    public ModelOption(string file, string character, bool active, bool failed, string? id = null, bool isDread = false)
    {
        File = file;
        Character = character;
        Active = active;
        Failed = failed;
        Id = id ?? file;
        IsDread = isDread;
    }
}

/// <summary>
/// Settings live in the external window. This object only keeps the callbacks and the latest model list.
/// F11 toggles <see cref="Visible"/>, which pauses auto-play the same way the old in-game panel did.
/// </summary>
public sealed class SettingsPanel
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly Func<bool> _getAutoplayEnabled;
    private readonly Action<bool> _setAutoplayEnabled;
    private bool _visible;

    public Action? Changed;
    public Action? Closed;
    public Action<string>? SelectModelRequested;
    public Action? RefreshModelsRequested;

    public bool Visible => _visible;
    public IReadOnlyList<ModelOption> Models { get; private set; } = Array.Empty<ModelOption>();
    public string SelectionMode { get; private set; } = "auto";
    public string SelectedModel { get; private set; } = "auto";
    public string ActiveModelFile { get; private set; } = "";
    public string ActiveModelChar { get; private set; } = "";
    public string RunChar { get; private set; } = "";
    public bool Switching { get; private set; }
    public string? ModelWarning { get; private set; }
    public bool ModelWarningSevere { get; private set; }

    public SettingsPanel(
        Node parent,
        Config cfg,
        string configPath,
        float scale,
        Func<bool> getAutoplayEnabled,
        Action<bool> setAutoplayEnabled,
        ManagedServer? server = null)
    {
        _ = parent;
        _ = scale;
        _ = server;
        _cfg = cfg;
        _configPath = configPath;
        _getAutoplayEnabled = getAutoplayEnabled;
        _setAutoplayEnabled = setAutoplayEnabled;
    }

    public void Toggle()
    {
        if (_visible)
        {
            Hide();
        }
        else
        {
            Show();
        }
    }

    public void Show()
    {
        RefreshFromConfig();
        RefreshModelsRequested?.Invoke();
        _visible = true;
    }

    public void Hide()
    {
        if (!_visible)
        {
            return;
        }
        _visible = false;
        Closed?.Invoke();
    }

    public void SetModelState(
        IReadOnlyList<ModelOption> models,
        string selectionMode,
        string selectedModel,
        string activeModelFile,
        string activeModelChar,
        string runChar,
        bool switching,
        string? warningText,
        bool warningSevere)
    {
        Models = models ?? Array.Empty<ModelOption>();
        SelectionMode = selectionMode ?? "auto";
        SelectedModel = selectedModel ?? "auto";
        ActiveModelFile = activeModelFile ?? "";
        ActiveModelChar = activeModelChar ?? "";
        RunChar = runChar ?? "";
        Switching = switching;
        ModelWarning = warningText;
        ModelWarningSevere = warningSevere;
    }

    public void RefreshFromConfig()
    {
        _ = _cfg;
        _ = _configPath;
        _ = _getAutoplayEnabled;
        _ = _setAutoplayEnabled;
    }

    public void Tick(double nowMs)
    {
        _ = nowMs;
    }
}
