using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SpireAdvisorGui;

/// <summary>External window for SpireAdvisor. The game itself draws nothing from this mod.</summary>
internal sealed class MainForm : Form
{
    private readonly int _port;
    private readonly Label _connection;
    private readonly Label _mode;
    private readonly Label _status;
    private readonly Label _context;
    private readonly Label _coop;
    private readonly Label _metrics;
    private readonly Label _warning;
    private readonly ListView _rows;
    private readonly CheckBox _autoplay;
    private readonly CheckBox _assist;
    private readonly CheckBox _coopWait;
    private readonly CheckBox _wuppyLoss;
    private readonly CheckBox _wuppyRest;
    private readonly CheckBox _detail;
    private readonly ComboBox _models;
    private readonly Button _assistButton;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly object _gate = new object();
    private TcpClient? _client;
    private StreamWriter? _writer;
    private string _latest = "";
    private string _applied = "";
    private string _selectedModel = "auto";
    private bool _updating;

    public MainForm(int port)
    {
        _port = port;
        Text = "SpireAdvisor 확률창";
        Font = new Font("Malgun Gothic", 9f);
        BackColor = Color.FromArgb(22, 20, 16);
        ForeColor = Color.FromArgb(242, 232, 210);
        ClientSize = new Size(560, 720);
        MinimumSize = new Size(460, 560);
        StartPosition = FormStartPosition.CenterScreen;

        _connection = MakeLabel("게임 연결 대기 중…", 0, true);
        _mode = MakeLabel("◆ 추천", 22, true);
        _mode.ForeColor = Color.FromArgb(219, 178, 97);
        _status = MakeLabel("", 46, false);
        _context = MakeLabel("", 92, false);
        _context.ForeColor = Color.FromArgb(168, 163, 153);
        _coop = MakeLabel("", 114, false);
        _coop.ForeColor = Color.FromArgb(235, 110, 96);
        _coop.Visible = false;
        _metrics = MakeLabel("", 160, false);
        _warning = MakeLabel("", 182, false);
        _warning.ForeColor = Color.FromArgb(235, 110, 96);

        _rows = new ListView
        {
            View = View.Details,
            FullRowSelect = true,
            HeaderStyle = ColumnHeaderStyle.Nonclickable,
            BackColor = Color.FromArgb(32, 29, 24),
            ForeColor = Color.FromArgb(242, 232, 210),
            BorderStyle = BorderStyle.None,
            Location = new Point(16, 210),
            Size = new Size(528, 280),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
        };
        _rows.Columns.Add("#", 36);
        _rows.Columns.Add("추천", 360);
        _rows.Columns.Add("확률", 80);

        _assistButton = MakeButton("한 수 실행", 16, 500);
        _assistButton.Click += (_, _) => Send(new { op = "assist" });
        Button refresh = MakeButton("새로고침", 140, 500);
        refresh.Click += (_, _) => Send(new { op = "refresh_models" });
        Button restart = MakeButton("서버 재시작", 264, 500);
        restart.Click += (_, _) => Send(new { op = "restart_server" });
        Button modelsFolder = MakeButton("모델 폴더", 404, 500);
        modelsFolder.Click += (_, _) => Send(new { op = "open_models" });

        _autoplay = MakeCheck("풀 오토", 16, 540);
        _autoplay.CheckedChanged += (_, _) => { if (!_updating) Send(new { op = "set_autoplay", value = _autoplay.Checked }); };
        Button basic = MakeButton("기본", 140, 536);
        basic.Size = new Size(72, 28);
        basic.Click += (_, _) => Send(new { op = "set_hud_mode", value = 0 });
        Button detailMode = MakeButton("상세", 218, 536);
        detailMode.Size = new Size(72, 28);
        detailMode.Click += (_, _) => Send(new { op = "set_hud_mode", value = 1 });
        Button compact = MakeButton("간략", 296, 536);
        compact.Size = new Size(72, 28);
        compact.Click += (_, _) => Send(new { op = "set_hud_mode", value = 2 });
        _detail = MakeCheck("상세", 380, 540);
        _detail.Visible = false;
        _assist = MakeCheck("한 수 실행", 380, 540);
        _assist.CheckedChanged += (_, _) => { if (!_updating) Send(new { op = "set", key = "assist_click_enabled", value = _assist.Checked }); };

        _coopWait = MakeCheck("멀티 아군 연계 대기", 16, 568);
        _coopWait.CheckedChanged += (_, _) => { if (!_updating) Send(new { op = "set", key = "coop_wait_for_ally_synergy", value = _coopWait.Checked }); };
        _wuppyLoss = MakeCheck("워피 피해를 내 손실로 계산", 200, 568);
        _wuppyLoss.CheckedChanged += (_, _) => { if (!_updating) Send(new { op = "set", key = "protect_wuppy_hp", value = _wuppyLoss.Checked }); };
        _wuppyRest = MakeCheck("모닥불에서 워피 회복 우선", 16, 596);
        _wuppyRest.CheckedChanged += (_, _) => { if (!_updating) Send(new { op = "set", key = "prefer_wuppy_restore_at_rest", value = _wuppyRest.Checked }); };

        _models = new ComboBox
        {
            DropDownStyle = ComboBoxStyle.DropDownList,
            Location = new Point(16, 632),
            Size = new Size(528, 28),
            Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom,
            BackColor = Color.FromArgb(32, 29, 24),
            ForeColor = Color.FromArgb(242, 232, 210),
            FlatStyle = FlatStyle.Flat,
        };
        _models.SelectedIndexChanged += (_, _) =>
        {
            if (_updating || _models.SelectedItem is not string id || id == _selectedModel)
            {
                return;
            }
            Send(new { op = "select_model", value = id });
        };

        Label hint = MakeLabel("게임 안 확률창이 기본입니다. F6 추천 강조, F7 보기, F8 숨기기, F10 풀 오토, F11 설정.", 664, false);
        hint.ForeColor = Color.FromArgb(140, 136, 128);
        hint.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Bottom;

        Controls.AddRange(new Control[]
        {
            _connection, _mode, _status, _context, _coop, _metrics, _warning, _rows,
            _assistButton, refresh, restart, modelsFolder,
            _autoplay, basic, detailMode, compact, _detail, _assist, _coopWait, _wuppyLoss, _wuppyRest, _models, hint,
        });

        _timer = new System.Windows.Forms.Timer { Interval = 80 };
        _timer.Tick += (_, _) => ApplyLatest();
        _timer.Start();
        FormClosed += (_, _) => CloseClient();
        var thread = new Thread(ReadLoop) { IsBackground = true, Name = "SpireAdvisorGuiRead" };
        thread.Start();
    }

    private Label MakeLabel(string text, int top, bool bold) => new Label
    {
        Text = text,
        AutoSize = false,
        Location = new Point(16, top),
        Size = new Size(528, bold ? 22 : 36),
        Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
        Font = bold ? new Font(Font, FontStyle.Bold) : Font,
    };

    private Button MakeButton(string text, int left, int top)
    {
        Button button = new Button
        {
            Text = text,
            Location = new Point(left, top),
            Size = new Size(116, 30),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(48, 42, 32),
            ForeColor = Color.FromArgb(242, 232, 210),
            Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(219, 178, 97);
        return button;
    }

    private CheckBox MakeCheck(string text, int left, int top) => new CheckBox
    {
        Text = text,
        AutoSize = true,
        Location = new Point(left, top),
        ForeColor = Color.FromArgb(242, 232, 210),
        Anchor = AnchorStyles.Left | AnchorStyles.Bottom,
    };

    private void ReadLoop()
    {
        byte[] buffer = new byte[65536];
        var pending = new StringBuilder();
        while (!IsDisposed)
        {
            try
            {
                var client = new TcpClient();
                client.Connect("127.0.0.1", _port);
                client.NoDelay = true;
                NetworkStream stream = client.GetStream();
                lock (_gate)
                {
                    _client = client;
                    _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true };
                }
                pending.Clear();
                while (!IsDisposed && client.Connected)
                {
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                    {
                        break;
                    }
                    pending.Append(Encoding.UTF8.GetString(buffer, 0, read));
                    while (true)
                    {
                        string chunk = pending.ToString();
                        int nl = chunk.IndexOf('\n');
                        if (nl < 0)
                        {
                            break;
                        }
                        string line = chunk.Substring(0, nl).Trim();
                        pending.Remove(0, nl + 1);
                        if (line.Length > 0)
                        {
                            lock (_gate)
                            {
                                _latest = line;
                            }
                        }
                    }
                }
            }
            catch
            {
                // Game mod is not listening yet.
            }
            finally
            {
                CloseClient();
            }
            Thread.Sleep(500);
        }
    }

    private void ApplyLatest()
    {
        string line;
        lock (_gate)
        {
            line = _latest;
        }
        _connection.Text = _writer != null ? $"연결됨 · 127.0.0.1:{_port}" : $"연결 대기 · 127.0.0.1:{_port}";
        _connection.ForeColor = _writer != null ? Color.FromArgb(120, 214, 132) : Color.FromArgb(168, 163, 153);
        if (line.Length == 0 || line == _applied)
        {
            return;
        }
        _applied = line;
        try
        {
            using JsonDocument doc = JsonDocument.Parse(line);
            JsonElement root = doc.RootElement;
            string mode = TextOf(root, "mode");
            _mode.Text = mode switch
            {
                "auto" => "◆ 풀 오토",
                "hold" => "◆ 아군 연계 대기",
                _ => "◆ 추천",
            };
            _mode.ForeColor = mode switch
            {
                "auto" => Color.FromArgb(120, 214, 196),
                "hold" => Color.FromArgb(235, 110, 96),
                _ => Color.FromArgb(219, 178, 97),
            };
            _status.Text = TextOf(root, "status");
            _context.Text = TextOf(root, "context") + TextOf(root, "wuppyNote");
            string coop = TextOf(root, "coopBanner");
            _coop.Text = coop;
            _coop.Visible = coop.Length > 0;
            _metrics.Text = Metrics(root);
            _warning.Text = TextOf(root, "warning");
            if (TextOf(root, "modelWarning").Length > 0)
            {
                _warning.Text = string.IsNullOrEmpty(_warning.Text) ? TextOf(root, "modelWarning") : _warning.Text + "  " + TextOf(root, "modelWarning");
            }
            FillRows(root);
            _updating = true;
            if (root.TryGetProperty("autoplay", out JsonElement auto))
            {
                _autoplay.Checked = auto.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("detailed", out JsonElement detailed))
            {
                _detail.Checked = detailed.ValueKind == JsonValueKind.True;
            }
            if (root.TryGetProperty("config", out JsonElement config))
            {
                SetCheck(_assist, config, "assist_click_enabled");
                SetCheck(_coopWait, config, "coop_wait_for_ally_synergy");
                SetCheck(_wuppyLoss, config, "protect_wuppy_hp");
                SetCheck(_wuppyRest, config, "prefer_wuppy_restore_at_rest");
            }
            _selectedModel = TextOf(root, "selectedModel");
            if (string.IsNullOrEmpty(_selectedModel))
            {
                _selectedModel = "auto";
            }
            FillModels(root);
            _updating = false;
        }
        catch
        {
            _updating = false;
        }
    }

    private void FillRows(JsonElement root)
    {
        _rows.BeginUpdate();
        _rows.Items.Clear();
        AddRows(root, "rows");
        if (root.TryGetProperty("extra", out JsonElement extra) && extra.ValueKind == JsonValueKind.Array && extra.GetArrayLength() > 0)
        {
            string title = TextOf(root, "extraTitle");
            _rows.Items.Add(new ListViewItem(new[] { "", string.IsNullOrEmpty(title) ? "기타" : title, "" }));
            AddRows(root, "extra");
        }
        string footer = TextOf(root, "footer");
        if (footer.Length > 0)
        {
            _rows.Items.Add(new ListViewItem(new[] { "", footer, "" }));
        }
        _rows.EndUpdate();
    }

    private void AddRows(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return;
        }
        int n = 1;
        foreach (JsonElement row in rows.EnumerateArray())
        {
            string text = row.TryGetProperty("text", out JsonElement t) ? t.GetString() ?? "" : "";
            double prob = row.TryGetProperty("prob", out JsonElement p) && p.ValueKind == JsonValueKind.Number ? p.GetDouble() : 0;
            bool banned = row.TryGetProperty("banned", out JsonElement b) && b.ValueKind == JsonValueKind.True;
            var item = new ListViewItem(new[] { n.ToString(), text, prob > 0 ? $"{prob * 100:0.0}%" : "" });
            item.ForeColor = banned ? Color.FromArgb(140, 136, 128) : n == 1 ? Color.FromArgb(219, 178, 97) : Color.FromArgb(242, 232, 210);
            _rows.Items.Add(item);
            n++;
        }
    }

    private void FillModels(JsonElement root)
    {
        string current = _models.SelectedItem as string ?? "";
        _models.BeginUpdate();
        _models.Items.Clear();
        _models.Items.Add("auto");
        if (root.TryGetProperty("models", out JsonElement models) && models.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement model in models.EnumerateArray())
            {
                string id = model.TryGetProperty("id", out JsonElement idNode) ? idNode.GetString() ?? "" : "";
                if (id.Length > 0 && id != "auto")
                {
                    _models.Items.Add(id);
                }
            }
        }
        int index = _models.Items.IndexOf(_selectedModel);
        _models.SelectedIndex = index >= 0 ? index : 0;
        _models.EndUpdate();
        _ = current;
    }

    private static void SetCheck(CheckBox box, JsonElement config, string name)
    {
        if (config.TryGetProperty(name, out JsonElement value) && (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False))
        {
            box.Checked = value.ValueKind == JsonValueKind.True;
        }
    }

    private static string Metrics(JsonElement root)
    {
        var parts = new List<string>();
        AddNum(parts, "승률", root, "pwin", true);
        AddNum(parts, "V", root, "value", false);
        AddNum(parts, "전투 후 HP", root, "hp", true);
        AddNum(parts, "남은 층", root, "floors", false);
        AddNum(parts, "ms", root, "latencyMs", false);
        string model = TextOf(root, "model");
        if (model.Length > 0)
        {
            parts.Add(model);
        }
        return string.Join("   ", parts);
    }

    private static void AddNum(List<string> parts, string label, JsonElement root, string name, bool percent)
    {
        if (!root.TryGetProperty(name, out JsonElement value) || value.ValueKind != JsonValueKind.Number)
        {
            return;
        }
        double n = value.GetDouble();
        parts.Add(percent ? $"{label} {n * 100:0.0}%" : $"{label} {n:0.##}");
    }

    private static string TextOf(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private void Send(object command)
    {
        try
        {
            StreamWriter? writer;
            lock (_gate)
            {
                writer = _writer;
            }
            writer?.WriteLine(JsonSerializer.Serialize(command));
        }
        catch
        {
            CloseClient();
        }
    }

    private void CloseClient()
    {
        lock (_gate)
        {
            try { _writer?.Dispose(); } catch { }
            try { _client?.Close(); } catch { }
            _writer = null;
            _client = null;
        }
    }
}
