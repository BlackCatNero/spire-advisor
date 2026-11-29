using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Godot;

namespace SpireAdvisor.Net;

public enum ManagedServerState
{
    Idle,
    Disabled,
    ExternalRemote,
    ExternalRunning,
    NoServerFiles,
    WaitingForModels,
    InstallingPython,
    CreatingVenv,
    InstallingDeps,
    Starting,
    Running,
    NoPython,
    InstallFailed,
    Failed,
}

/// <summary>
/// Automatically starts the bundled local Python inference server on game startup and shuts it down cleanly
/// when the game exits (backed by both Process.Kill(entireProcessTree: true) and --parent-pid watchdog in Python).
///
/// Safety guarantees:
/// - Never blocks the Godot main thread (runs strictly on a background monitor thread).
/// - If an external inference server is already listening on ServerHost:ServerPort (e.g. a manual CLI launch or
///   livestream server), attaches passively without spawning a second server and never stops the external server.
/// - Watches the persistent user models directory (%LOCALAPPDATA%\SpireAdvisor\models\) when empty so dropping
///   a downloaded .pt file automatically starts the server within seconds without restarting the game.
/// </summary>
public sealed class ManagedServer : IDisposable
{
    public const string WeightsReleaseUrl = "https://github.com/YuuLuo/spirenet/releases/tag/v2.0";
    public const string PythonDownloadUrl = "https://www.python.org/downloads/";

    private readonly Config _cfg;
    private readonly string _modDir;
    private readonly string _dataDir;
    private readonly object _lock = new object();
    private readonly AutoResetEvent _wake = new AutoResetEvent(false);

    private Thread? _thread;
    private Process? _proc;
    private StreamWriter? _bootLog;
    private volatile bool _stopRequested;
    private volatile bool _restartRequested;
    private volatile bool _started;
    private volatile ManagedServerState _state = ManagedServerState.Idle;
    private volatile string _detail = "";
    private int _crashCount;

    public ManagedServerState State => _state;
    public string Detail => _detail;
    public string ModelsDir { get; }
    public string BootstrapLogPath { get; }
    public string ServerLogPath { get; }
    public bool IsOwnedRunning
    {
        get
        {
            lock (_lock)
            {
                return _proc != null && !_proc.HasExited;
            }
        }
    }

    public ManagedServer(Config cfg, string modDir, string dataDir)
    {
        _cfg = cfg;
        _modDir = modDir;
        _dataDir = dataDir;
        ModelsDir = string.IsNullOrWhiteSpace(cfg.ModelsDir)
            ? Path.Combine(dataDir, "models")
            : cfg.ModelsDir.Trim();
        BootstrapLogPath = Path.Combine(dataDir, "server_bootstrap.log");
        ServerLogPath = Path.Combine(dataDir, "server_auto.log");
    }

    public void Start()
    {
        lock (_lock)
        {
            if (_started) return;
            _started = true;
            _stopRequested = false;
        }
        EnsureModelsDirWithReadme();
        _thread = new Thread(MonitorLoop) { IsBackground = true, Name = "SpireAdvisor.srv" };
        _thread.Start();
    }

    public void RequestRestart()
    {
        Log.Info("managed server: restart requested by user");
        lock (_lock)
        {
            _crashCount = 0;
            _restartRequested = true;
            KillOwnedLocked();
        }
        _wake.Set();
    }

    public void ApplyAutoManageSetting(bool enabled)
    {
        if (!enabled)
        {
            lock (_lock)
            {
                KillOwnedLocked();
                _state = ManagedServerState.Disabled;
                _detail = "";
            }
            _wake.Set();
        }
        else
        {
            lock (_lock)
            {
                _crashCount = 0;
                _restartRequested = true;
            }
            _wake.Set();
        }
    }

    public void Stop()
    {
        _stopRequested = true;
        _wake.Set();
        lock (_lock)
        {
            KillOwnedLocked();
        }
    }

    public void Dispose() => Stop();

    public void OpenModelsFolder()
    {
        try
        {
            EnsureModelsDirWithReadme();
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{ModelsDir}\"",
                    UseShellExecute = true,
                });
            }
            else
            {
                OS.ShellOpen(ModelsDir);
            }
        }
        catch (Exception e)
        {
            Log.Warn("failed to open models folder: " + e.Message);
            try { OS.ShellOpen(ModelsDir); } catch { }
        }
    }

    public void OpenDownloadPage()
    {
        try { OS.ShellOpen(WeightsReleaseUrl); }
        catch (Exception e) { Log.Warn("failed to open weights download URL: " + e.Message); }
    }

    public void OpenPythonDownloadPage()
    {
        try { OS.ShellOpen(PythonDownloadUrl); }
        catch (Exception e) { Log.Warn("failed to open Python download URL: " + e.Message); }
    }

    public void OpenLogFile()
    {
        try
        {
            string target = File.Exists(BootstrapLogPath) ? BootstrapLogPath
                : File.Exists(ServerLogPath) ? ServerLogPath
                : Path.Combine(Log.Dir, "advisor.log");
            if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            {
                Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
            }
            else
            {
                OS.ShellOpen(target);
            }
        }
        catch (Exception e)
        {
            Log.Warn("failed to open server log: " + e.Message);
        }
    }

    private void EnsureModelsDirWithReadme()
    {
        try
        {
            Directory.CreateDirectory(ModelsDir);
            string readme = Path.Combine(ModelsDir, "请把权重放这里_README.txt");
            if (!File.Exists(readme))
            {
                string text =
                    "请把下载好的 SpireNet 模型权重（.pt 文件）直接放到本文件夹中：\r\n" +
                    $"  下载地址（游戏 v0.114.0 配套 v2.0）：{WeightsReleaseUrl}\r\n" +
                    "  角色文件：silent-19m-ema.pt / defect-19m-ema.pt / ironclad-4m-ema.pt / fool-19m-ema.pt\r\n" +
                    "  提示：按需下载，同一角色只放 1 个 .pt 文件；支持同时放多个角色，游戏内自动热切换。\r\n" +
                    "  放好后无需重启游戏，Mod 会在几秒内自动检测到模型并启动本地推理服务！\r\n\r\n" +
                    "Place downloaded SpireNet .pt checkpoints here:\r\n" +
                    $"  Download (v2.0 for STS2 v0.114.0): {WeightsReleaseUrl}\r\n" +
                    "  One .pt per character; multiple characters auto-switch in-game.\r\n" +
                    "  No game restart needed — SpireAdvisor auto-detects new .pt files and starts automatically.\r\n";
                File.WriteAllText(readme, text, new UTF8Encoding(false));
            }
        }
        catch (Exception e)
        {
            Log.Warn("could not prepare models dir: " + e.Message);
        }
    }

    private static bool IsLoopbackHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return true;
        string h = host.Trim().ToLowerInvariant();
        return h == "127.0.0.1" || h == "localhost" || h == "::1";
    }

    private static bool IsPortReachable(string host, int port, int timeoutMs = 250)
    {
        try
        {
            using TcpClient tcp = new TcpClient();
            IAsyncResult ar = tcp.BeginConnect(host, port, null, null);
            if (!ar.AsyncWaitHandle.WaitOne(timeoutMs))
            {
                return false;
            }
            tcp.EndConnect(ar);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string? FindBundledServerDir()
    {
        List<string> candidates = new List<string>
        {
            Path.Combine(_modDir, "server"),
        };
        string? parent = Directory.GetParent(_modDir)?.FullName;
        if (!string.IsNullOrEmpty(parent))
        {
            candidates.Add(Path.Combine(parent, "server"));
            string? grand = Directory.GetParent(parent)?.FullName;
            if (!string.IsNullOrEmpty(grand))
            {
                candidates.Add(Path.Combine(grand, "server"));
            }
        }
        foreach (string c in candidates)
        {
            if (File.Exists(Path.Combine(c, "advisor_server.py")))
            {
                return c;
            }
        }
        return null;
    }

    private string? FindVocabDir(string serverDir)
    {
        List<string> candidates = new List<string>
        {
            Path.Combine(_modDir, "vocab"),
            Path.Combine(Directory.GetParent(serverDir)?.FullName ?? serverDir, "vocab"),
        };
        foreach (string c in candidates)
        {
            if (File.Exists(Path.Combine(c, "vocab.json")))
            {
                return c;
            }
        }
        return Path.Combine(_modDir, "vocab");
    }

    private string? FindEffectiveModelsDir(string serverDir)
    {
        List<string> candidates = new List<string>
        {
            ModelsDir,
            Path.Combine(_modDir, "models"),
        };
        string? srvParent = Directory.GetParent(serverDir)?.FullName;
        if (!string.IsNullOrEmpty(srvParent))
        {
            candidates.Add(Path.Combine(srvParent, "models"));
        }
        string? modParent = Directory.GetParent(_modDir)?.FullName;
        if (!string.IsNullOrEmpty(modParent))
        {
            candidates.Add(Path.Combine(modParent, "models"));
            string? grand = Directory.GetParent(modParent)?.FullName;
            if (!string.IsNullOrEmpty(grand))
            {
                candidates.Add(Path.Combine(grand, "models"));
            }
        }

        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string full;
            try { full = Path.GetFullPath(dir); } catch { continue; }
            if (!seen.Add(full) || !Directory.Exists(full)) continue;
            try
            {
                foreach (string _ in Directory.EnumerateFiles(full, "*.pt", SearchOption.TopDirectoryOnly))
                {
                    return full;
                }
            }
            catch
            {
                // Ignore inaccessible directory.
            }
        }
        return null;
    }

    private void MonitorLoop()
    {
        while (!_stopRequested)
        {
            try
            {
                _restartRequested = false;

                if (!_cfg.AutoManageServer)
                {
                    _state = ManagedServerState.Disabled;
                    _detail = "";
                    _wake.WaitOne(2000);
                    continue;
                }

                if (!IsLoopbackHost(_cfg.ServerHost))
                {
                    _state = ManagedServerState.ExternalRemote;
                    _detail = $"{_cfg.ServerHost}:{_cfg.ServerPort}";
                    _wake.WaitOne(5000);
                    continue;
                }

                // Never spawn or hijack if an external inference server is already listening on our target port.
                if (!IsOwnedRunning && IsPortReachable(_cfg.ServerHost, _cfg.ServerPort))
                {
                    if (_state != ManagedServerState.ExternalRunning)
                    {
                        Log.Info($"managed server: external server already listening on {_cfg.ServerHost}:{_cfg.ServerPort}; attaching passively");
                    }
                    _state = ManagedServerState.ExternalRunning;
                    _detail = "";
                    _wake.WaitOne(3000);
                    continue;
                }

                string? serverDir = FindBundledServerDir();
                if (serverDir == null)
                {
                    _state = ManagedServerState.NoServerFiles;
                    _detail = "server/advisor_server.py missing";
                    Log.Warn("managed server: bundled server/ directory not found near " + _modDir);
                    _wake.WaitOne(10000);
                    continue;
                }

                string? effectiveModels = FindEffectiveModelsDir(serverDir);
                if (effectiveModels == null)
                {
                    if (_state != ManagedServerState.WaitingForModels)
                    {
                        Log.Info($"managed server: waiting for .pt weights in {ModelsDir}");
                    }
                    _state = ManagedServerState.WaitingForModels;
                    _detail = ModelsDir;
                    _wake.WaitOne(2500);
                    continue;
                }

                // We have bundled server + at least one .pt model + free local port: launch!
                RunManagedProcess(serverDir, effectiveModels);

                if (_stopRequested)
                {
                    break;
                }

                if (_restartRequested)
                {
                    continue;
                }

                // Decide backoff / hold behavior after process exits.
                if (_state is ManagedServerState.NoPython or ManagedServerState.InstallFailed)
                {
                    // Wait until user clicks Retry/Restart (or game exits).
                    _wake.WaitOne(60000);
                }
                else if (_state == ManagedServerState.WaitingForModels)
                {
                    _wake.WaitOne(2500);
                }
                else
                {
                    _crashCount++;
                    if (_crashCount <= 2)
                    {
                        Log.Warn($"managed server exited unexpectedly (attempt {_crashCount}/2); retrying in 3s");
                        _wake.WaitOne(3000);
                    }
                    else
                    {
                        Log.Error("managed server stopped after repeated exits; waiting for manual retry");
                        _wake.WaitOne(60000);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error("managed server monitor error: " + e);
                _state = ManagedServerState.Failed;
                _detail = e.Message;
                _wake.WaitOne(5000);
            }
        }

        lock (_lock)
        {
            KillOwnedLocked();
        }
    }

    private void RunManagedProcess(string serverDir, string effectiveModels)
    {
        string vocabDir = FindVocabDir(serverDir) ?? Path.Combine(_modDir, "vocab");
        int gamePid = System.Environment.ProcessId;
        bool isWin = RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

        ProcessStartInfo psi;
        if (isWin)
        {
            string scriptPath = Path.Combine(serverDir, "start_server.ps1");
            if (!File.Exists(scriptPath))
            {
                _state = ManagedServerState.NoServerFiles;
                _detail = "start_server.ps1 missing";
                return;
            }
            string psExe = Path.Combine(System.Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";
            psi = new ProcessStartInfo
            {
                FileName = psExe,
                WorkingDirectory = serverDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("-Bind");
            psi.ArgumentList.Add(_cfg.ServerHost);
            psi.ArgumentList.Add("-Port");
            psi.ArgumentList.Add(_cfg.ServerPort.ToString());
            psi.ArgumentList.Add("-Device");
            psi.ArgumentList.Add(string.IsNullOrWhiteSpace(_cfg.ServerDevice) ? "auto" : _cfg.ServerDevice.Trim());
            psi.ArgumentList.Add("-ModelsDir");
            psi.ArgumentList.Add(effectiveModels);
            psi.ArgumentList.Add("-VocabDir");
            psi.ArgumentList.Add(vocabDir);
            psi.ArgumentList.Add("-ParentPid");
            psi.ArgumentList.Add(gamePid.ToString());
            psi.ArgumentList.Add("-Log");
            psi.ArgumentList.Add(ServerLogPath);
            if (!string.IsNullOrWhiteSpace(_cfg.ServerPython))
            {
                psi.ArgumentList.Add("-Python");
                psi.ArgumentList.Add(_cfg.ServerPython.Trim());
            }
        }
        else
        {
            string scriptPath = Path.Combine(serverDir, "start_server.sh");
            if (!File.Exists(scriptPath))
            {
                _state = ManagedServerState.NoServerFiles;
                _detail = "start_server.sh missing";
                return;
            }
            string dev = string.IsNullOrWhiteSpace(_cfg.ServerDevice) ? "auto" : _cfg.ServerDevice.Trim();
            psi = new ProcessStartInfo
            {
                FileName = "/bin/sh",
                WorkingDirectory = serverDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add("--bind");
            psi.ArgumentList.Add(_cfg.ServerHost);
            psi.ArgumentList.Add("--port");
            psi.ArgumentList.Add(_cfg.ServerPort.ToString());
            psi.ArgumentList.Add("--device");
            psi.ArgumentList.Add(dev);
            psi.ArgumentList.Add("--models-dir");
            psi.ArgumentList.Add(effectiveModels);
            psi.ArgumentList.Add("--vocab-dir");
            psi.ArgumentList.Add(vocabDir);
            psi.ArgumentList.Add("--parent-pid");
            psi.ArgumentList.Add(gamePid.ToString());
            psi.ArgumentList.Add("--log");
            psi.ArgumentList.Add(ServerLogPath);
        }

        psi.Environment["PYTHONUTF8"] = "1";
        psi.Environment["PYTHONUNBUFFERED"] = "1";

        _state = ManagedServerState.Starting;
        _detail = "";
        string lastErrLine = "";
        string stageAtExit = "";

        Log.Info($"managed server: launching ({psi.FileName}) models={effectiveModels} vocab={vocabDir} port={_cfg.ServerPort} parentPid={gamePid}");

        try
        {
            Directory.CreateDirectory(_dataDir);
            lock (_lock)
            {
                CloseBootLogLocked();
                _bootLog = new StreamWriter(BootstrapLogPath, append: false, new UTF8Encoding(false)) { AutoFlush = true };
                _bootLog.WriteLine($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Launching SpireAdvisor managed server (models={effectiveModels}, port={_cfg.ServerPort}, parentPid={gamePid})");
            }
        }
        catch (Exception e)
        {
            Log.Warn("managed server: could not open bootstrap log: " + e.Message);
        }

        void HandleLine(string? line, bool isErr)
        {
            if (string.IsNullOrEmpty(line)) return;
            lock (_lock)
            {
                try { _bootLog?.WriteLine((isErr ? "[ERR] " : "[OUT] ") + line); } catch { }
            }
            if (line.Contains("[SA_STAGE] INSTALLING_PYTHON", StringComparison.Ordinal))
            {
                _state = ManagedServerState.InstallingPython;
                stageAtExit = "INSTALLING_PYTHON";
                Log.Info("managed server stage: INSTALLING_PYTHON");
            }
            else if (line.Contains("[SA_STAGE] CREATING_VENV", StringComparison.Ordinal))
            {
                _state = ManagedServerState.CreatingVenv;
                stageAtExit = "CREATING_VENV";
                Log.Info("managed server stage: CREATING_VENV");
            }
            else if (line.Contains("[SA_STAGE] INSTALLING_DEPS", StringComparison.Ordinal))
            {
                _state = ManagedServerState.InstallingDeps;
                stageAtExit = "INSTALLING_DEPS";
                Log.Info("managed server stage: INSTALLING_DEPS");
            }
            else if (line.Contains("[SA_STAGE] STARTING_SERVER", StringComparison.Ordinal))
            {
                _state = ManagedServerState.Starting;
                stageAtExit = "STARTING_SERVER";
                Log.Info("managed server stage: STARTING_SERVER");
            }
            else if (line.Contains("[SA_STAGE] READY", StringComparison.Ordinal) || line.Contains("listening on tcp://", StringComparison.Ordinal))
            {
                _state = ManagedServerState.Running;
                _detail = "";
                _crashCount = 0;
                stageAtExit = "READY";
                Log.Info("managed server stage: READY");
            }
            else if (line.Contains("[SA_STAGE] NO_PYTHON", StringComparison.Ordinal))
            {
                stageAtExit = "NO_PYTHON";
                _state = ManagedServerState.NoPython;
            }
            else if (line.Contains("[SA_STAGE] NO_MODELS", StringComparison.Ordinal))
            {
                stageAtExit = "NO_MODELS";
                _state = ManagedServerState.WaitingForModels;
            }
            else if (line.Contains("[SA_STAGE] INSTALL_FAILED", StringComparison.Ordinal))
            {
                stageAtExit = "INSTALL_FAILED";
                _state = ManagedServerState.InstallFailed;
            }
            else if (isErr || line.Contains("ERROR", StringComparison.OrdinalIgnoreCase) || line.Contains("Error:", StringComparison.Ordinal))
            {
                string trimmed = line.Trim();
                if (trimmed.Length > 0 && !trimmed.StartsWith("Traceback", StringComparison.Ordinal))
                {
                    lastErrLine = trimmed.Length > 140 ? trimmed.Substring(0, 140) + "..." : trimmed;
                }
            }
        }

        Process proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => HandleLine(e.Data, isErr: false);
        proc.ErrorDataReceived += (_, e) => HandleLine(e.Data, isErr: true);

        lock (_lock)
        {
            if (_stopRequested) return;
            _proc = proc;
        }

        try
        {
            if (!proc.Start())
            {
                _state = ManagedServerState.Failed;
                _detail = "process failed to start";
                return;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            while (!_stopRequested && !_restartRequested && !proc.HasExited)
            {
                if (proc.WaitForExit(400))
                {
                    break;
                }
            }

            if (_stopRequested || _restartRequested)
            {
                lock (_lock)
                {
                    KillOwnedLocked();
                }
                return;
            }

            int code = proc.ExitCode;
            Log.Warn($"managed server process exited with code {code} (stage={stageAtExit}, err={lastErrLine})");
            if (stageAtExit == "NO_PYTHON")
            {
                _state = ManagedServerState.NoPython;
                _detail = "Python 3.10+ not found";
            }
            else if (stageAtExit == "NO_MODELS")
            {
                _state = ManagedServerState.WaitingForModels;
                _detail = ModelsDir;
            }
            else if (stageAtExit == "INSTALL_FAILED")
            {
                _state = ManagedServerState.InstallFailed;
                _detail = string.IsNullOrEmpty(lastErrLine) ? "pip install failed" : lastErrLine;
            }
            else if (code == 3 && IsPortReachable(_cfg.ServerHost, _cfg.ServerPort))
            {
                _state = ManagedServerState.ExternalRunning;
                _detail = "";
            }
            else
            {
                _state = ManagedServerState.Failed;
                _detail = string.IsNullOrEmpty(lastErrLine) ? $"exit code {code}" : lastErrLine;
            }
        }
        finally
        {
            lock (_lock)
            {
                if (ReferenceEquals(_proc, proc))
                {
                    _proc = null;
                }
                CloseBootLogLocked();
            }
            try { proc.Dispose(); } catch { }
        }
    }

    private void KillOwnedLocked()
    {
        if (_proc == null) return;
        try
        {
            if (!_proc.HasExited)
            {
                Log.Info($"managed server: terminating owned process tree (pid={_proc.Id})");
                _proc.Kill(entireProcessTree: true);
                _proc.WaitForExit(3000);
            }
        }
        catch (Exception e)
        {
            Log.Warn("managed server: kill error (safe to ignore if already exited): " + e.Message);
        }
        finally
        {
            try { _proc.Dispose(); } catch { }
            _proc = null;
            CloseBootLogLocked();
        }
    }

    private void CloseBootLogLocked()
    {
        if (_bootLog == null) return;
        try { _bootLog.Dispose(); } catch { }
        _bootLog = null;
    }
}
