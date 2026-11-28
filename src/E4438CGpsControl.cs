using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class GpsControl : Form
{
    private static readonly Color Ink = Color.FromArgb(20, 39, 58);
    private static readonly Color Muted = Color.FromArgb(80, 100, 117);
    private static readonly Color Accent = Color.FromArgb(0, 93, 112);
    private static readonly Color Error = Color.FromArgb(149, 43, 27);
    private E4438CInstrument instrument;
    private readonly InstrumentIpSettings ipSettings;
    private readonly TextBox ipInput = new TextBox();
    private readonly ComboBox scenarios = new ComboBox();
    private readonly TextBox powerInput = new TextBox();
    private readonly Label connection;
    private readonly Label playback;
    private readonly Label radio;
    private readonly Label message;
    private readonly Button connectAddress;
    private readonly Button refresh;
    private readonly Button import;
    private readonly Button export;
    private readonly Button applyPower;
    private readonly Button start;
    private readonly Button stop;
    private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 4000 };
    private readonly ToolTip feedback = new ToolTip();
    private CancellationTokenSource interruptible;
    private GpsUpdateDialog updateDialog;
    private int statusRevision;
    private bool busy;
    private bool stopping;
    private bool transferring;
    private bool connected;
    private bool polling;
    private bool powerEdited;

    [STAThread]
    private static void Main()
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        var settings = new InstrumentIpSettings();
        Application.Run(new GpsControl(new E4438CInstrument(settings.Load()), settings));
    }

    internal GpsControl(E4438CInstrument instrument, InstrumentIpSettings ipSettings)
    {
        this.instrument = instrument;
        this.ipSettings = ipSettings;
        Text = "E4438C GPS 场景控制";
        Font = new Font("Microsoft YaHei UI", 10F);
        ForeColor = Ink;
        BackColor = Color.FromArgb(240, 245, 249);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(684, 427);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var title = AddLabel(this, "E4438C GPS 场景控制", 25, 18, 495, 38, Ink);
        title.Font = new Font(Font.FontFamily, 18F, FontStyle.Bold);
        var updates = AddButton("在线更新…", 543, 19, 115, 32);
        updates.Click += (sender, args) => ShowUpdateDialog();
        connection = AddLabel(this, instrument.Address + "  ·  正在连接", 27, 60, 332, 24, Muted);
        AddLabel(this, "仪表 IP", 365, 58, 66, 30, Ink);
        ipInput.Bounds = new Rectangle(434, 62, 132, 28);
        ipInput.AccessibleName = "仪表 IPv4 地址";
        ipInput.Text = instrument.Address;
        Controls.Add(ipInput);
        connectAddress = AddButton("连接", 577, 57, 81, 33);

        var readback = new Panel { Bounds = new Rectangle(26, 98, 632, 88), BackColor = Color.White };
        Controls.Add(readback);
        playback = AddLabel(readback, "正在读取仪表状态…", 15, 12, 602, 29, Ink);
        playback.Font = new Font(Font.FontFamily, 12F, FontStyle.Bold);
        radio = AddLabel(readback, "", 16, 50, 601, 23, Muted);

        AddLabel(this, "GPS 场景", 26, 200, 350, 24, Ink);
        scenarios.Bounds = new Rectangle(26, 228, 288, 30);
        scenarios.DropDownStyle = ComboBoxStyle.DropDownList;
        scenarios.AccessibleName = "GPS 场景";
        scenarios.SelectedIndexChanged += (sender, args) => SetButtons();
        Controls.Add(scenarios);

        refresh = AddButton("刷新场景", 326, 226, 102, 33);
        import = AddButton("导入场景…", 438, 226, 105, 33);
        export = AddButton("导出场景…", 553, 226, 105, 33);

        AddLabel(this, "输出功率", 26, 278, 80, 32, Ink);
        powerInput.Bounds = new Rectangle(110, 281, 102, 29);
        powerInput.AccessibleName = "输出功率（dBm）";
        powerInput.TextAlign = HorizontalAlignment.Right;
        powerInput.MaxLength = 8;
        powerInput.TextChanged += (sender, args) => powerEdited = true;
        Controls.Add(powerInput);
        AddLabel(this, "dBm", 220, 278, 48, 32, Muted);
        applyPower = AddButton("应用功率", 278, 278, 105, 33);

        start = AddButton("开始 / 切换输出", 26, 330, 308, 40);
        start.BackColor = Accent;
        start.ForeColor = Color.White;
        start.FlatAppearance.BorderSize = 0;
        stop = AddButton("停止输出", 350, 330, 308, 40);
        message = AddLabel(this, "", 26, 379, 632, 42, Muted);
        message.Font = new Font(Font.FontFamily, 9F);
        message.AutoEllipsis = true;
        message.TextChanged += (sender, args) => feedback.SetToolTip(message, message.Text);
        FormClosed += (sender, args) =>
        {
            if (interruptible != null)
                interruptible.Cancel();
            timer.Dispose();
            feedback.Dispose();
        };

        connectAddress.Click += async (sender, args) => await ConnectToAddress();
        ipInput.KeyDown += (sender, args) =>
        {
            if (args.KeyCode == Keys.Enter)
            {
                args.SuppressKeyPress = true;
                connectAddress.PerformClick();
            }
        };
        refresh.Click += async (sender, args) => await RefreshScenarios();
        import.Click += async (sender, args) => await ImportScenario();
        export.Click += async (sender, args) => await ExportScenario();
        applyPower.Click += async (sender, args) => await ApplyPower();
        start.Click += async (sender, args) =>
        {
            var name = scenarios.SelectedItem as string;
            if (name != null)
                await RunInterruptible(cancellation => instrument.Start(name, cancellation),
                    "正在加载 " + name + "…", state =>
                    {
                        ShowStatus(state);
                        SetMessage(state.PanelUpdates ? name + " 正在输出。仪表屏幕已启用远程更新。"
                            : name + " 正在输出。远程屏幕更新未确认，可在仪表上查看播放时长。");
                    });
        };
        stop.Click += async (sender, args) => await StopOutput();
        timer.Tick += async (sender, args) =>
        {
            if (!busy && !stopping && !transferring && polling)
                await RunInterruptible(instrument.ReadStatus, null, ShowStatus);
        };
        Shown += async (sender, args) =>
        {
            await RefreshScenarios();
            timer.Start();
        };
        FormClosing += (sender, args) =>
        {
            args.Cancel = stopping || transferring || (busy && !readingStatus);
            if (args.Cancel)
                SetMessage(stopping ? "正在停止输出，请等候仪表确认。"
                    : "操作正在进行中。可点击停止输出，或等操作完成后关闭窗口。");
        };
        SetButtons();
    }

    private bool readingStatus;

    private void ShowUpdateDialog()
    {
        if (updateDialog != null && !updateDialog.IsDisposed)
        {
            updateDialog.Activate();
            return;
        }
        updateDialog = new GpsUpdateDialog(Path.GetDirectoryName(Application.ExecutablePath),
            () => !busy && !transferring && !stopping, Close);
        updateDialog.Show(this);
    }

    private async Task ConnectToAddress()
    {
        var address = InstrumentIpSettings.Normalize(ipInput.Text);
        if (address == null)
        {
            SetMessage("请输入有效的 IPv4 地址，例如 192.168.2.5。", true);
            ipInput.Focus();
            return;
        }

        ipInput.Text = address;
        if (address != instrument.Address)
        {
            instrument = instrument.WithAddress(address);
            connected = false;
            polling = false;
            scenarios.Items.Clear();
            feedback.SetToolTip(connection, "");
            radio.Text = "";
            powerInput.Clear();
            powerEdited = false;
        }
        connection.Text = address + "  ·  正在连接";
        playback.Text = "正在读取仪表状态…";
        if (!await RefreshScenarios())
            return;
        try
        {
            ipSettings.Save(address);
        }
        catch (IOException error)
        {
            ShowIpSaveError(error);
        }
        catch (UnauthorizedAccessException error)
        {
            ShowIpSaveError(error);
        }
    }

    private void ShowIpSaveError(Exception error)
    {
        SetMessage((message.Text + " IP 设置保存失败。 " + error.Message).Trim(), true);
    }

    private async Task<bool> RefreshScenarios()
    {
        var desired = (scenarios.SelectedItem as string) ?? E4438CInstrument.PreferredScenario;
        var confirmed = false;
        await Run(() =>
        {
            var state = instrument.ReadStatus();
            try
            {
                return new CatalogResult { Status = state, Names = instrument.ListScenarios() };
            }
            catch (Exception error)
            {
                return new CatalogResult { Status = state, Error = error.Message };
            }
        }, "正在读取场景列表…", result =>
        {
            ShowStatus(result.Status);
            confirmed = true;
            scenarios.Items.Clear();
            if (result.Names == null)
            {
                SetMessage("场景列表读取失败。 " + result.Error, true);
                return;
            }
            scenarios.Items.AddRange(result.Names);
            if (scenarios.Items.Contains(desired))
                scenarios.SelectedItem = desired;
            else if (scenarios.Items.Contains(E4438CInstrument.PreferredScenario))
                scenarios.SelectedItem = E4438CInstrument.PreferredScenario;
            SetMessage(result.Names.Length == 0 ? "仪表 GPS 目录为空。"
                : scenarios.SelectedIndex < 0 ? "请选择要播放的场景。"
                : "");
        });
        polling = connected;
        return confirmed;
    }

    private async Task ApplyPower()
    {
        double dbm;
        var text = powerInput.Text.Trim();
        var style = NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint;
        if (!double.TryParse(text, style, CultureInfo.CurrentCulture, out dbm) &&
            !double.TryParse(text, style, CultureInfo.InvariantCulture, out dbm))
        {
            SetMessage("请输入有效的 dBm 数值。", true);
            powerInput.Focus();
            return;
        }
        dbm = Math.Round(dbm, 2, MidpointRounding.AwayFromZero);
        await Run(() => instrument.SetPower(dbm), "正在设置输出功率…", state =>
        {
            powerEdited = false;
            ShowStatus(state);
            SetMessage("仪表已确认功率设定为 " + PowerText(state.Power) + " dBm。");
        });
    }

    private async Task ImportScenario()
    {
        string path;
        using (var dialog = new OpenFileDialog { Title = "导入 GPS 场景", Filter = "所有文件 (*.*)|*.*" })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            path = dialog.FileName;
        }
        await RunTransfer(() => instrument.ImportScenario(path), "正在上传并校验场景…", name =>
        {
            if (!scenarios.Items.Contains(name))
                scenarios.Items.Add(name);
            scenarios.SelectedItem = name;
            SetMessage("已导入并校验 " + name + "。");
        });
    }

    private async Task ExportScenario()
    {
        var name = scenarios.SelectedItem as string;
        if (name == null)
            return;
        string path;
        using (var dialog = new SaveFileDialog
        {
            Title = "导出 GPS 场景", FileName = name, AddExtension = false, OverwritePrompt = true,
            Filter = "所有文件 (*.*)|*.*"
        })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            path = dialog.FileName;
        }
        var overwrite = File.Exists(path);
        await RunTransfer(() =>
        {
            instrument.ExportScenario(name, path, overwrite);
            return name;
        }, "正在从仪表下载场景…", exported => SetMessage("已导出 " + exported + "。"));
    }

    private async Task RunTransfer(Func<string> operation, string progress, Action<string> show)
    {
        transferring = true;
        SetButtons();
        SetMessage(progress);
        try
        {
            var result = await Task.Run(operation);
            show(result);
        }
        catch (Exception error)
        {
            SetMessage(error.Message, true);
        }
        finally
        {
            transferring = false;
            SetButtons();
        }
    }

    private async Task StopOutput()
    {
        stopping = true;
        statusRevision++;
        if (interruptible != null)
            interruptible.Cancel();
        SetButtons();
        SetMessage("正在关闭 RF…");
        try
        {
            var state = await Task.Run(() => instrument.Stop());
            ShowStatus(state);
            polling = true;
            SetMessage("RF 已关闭，GPS 场景已停止。");
        }
        catch (Exception error)
        {
            ShowUnknownStatus();
            SetMessage(error.Message + " 请核对仪表面板的 RF 指示。", true);
        }
        finally
        {
            stopping = false;
            SetButtons();
        }
    }

    private async Task RunInterruptible(Func<CancellationToken, InstrumentStatus> operation, string progress,
        Action<InstrumentStatus> show)
    {
        using (var cancellation = new CancellationTokenSource())
        {
            interruptible = cancellation;
            try
            {
                await Run(() => operation(cancellation.Token), progress, show);
            }
            finally
            {
                interruptible = null;
            }
        }
    }

    private async Task Run<T>(Func<T> operation, string progress, Action<T> show)
    {
        var revision = statusRevision;
        busy = true;
        readingStatus = progress == null;
        SetButtons();
        if (progress != null)
            SetMessage(progress);
        try
        {
            var result = await Task.Run(operation);
            if (!IsDisposed && revision == statusRevision)
                show(result);
        }
        catch (Exception error)
        {
            if (!IsDisposed && revision == statusRevision)
            {
                if (!(error is ArgumentException) && !(error is InvalidOperationException))
                {
                    ShowUnknownStatus();
                }
                SetMessage(error.Message, true);
            }
        }
        finally
        {
            busy = false;
            if (!IsDisposed)
                SetButtons();
        }
    }

    private void ShowUnknownStatus()
    {
        connected = false;
        polling = false;
        connection.Text = instrument.Address + "  ·  状态未确认";
        playback.Text = "请检查仪表连接和 RF 状态";
        radio.Text = "";
    }

    private void ShowStatus(InstrumentStatus state)
    {
        connected = true;
        connection.Text = instrument.Address + "  ·  已连接";
        if (state.Options != null)
            feedback.SetToolTip(connection, "固件 " + state.Firmware + " · 选件 " + string.Join(", ", state.Options));
        var name = string.IsNullOrWhiteSpace(state.Scenario) ? "未选择场景" : state.Scenario;
        playback.Text = name + "   " + (state.HasPlayback
            ? DurationText(state.Elapsed) + " / " + DurationText(state.Duration) +
                (state.Elapsed >= state.Duration ? "   已播完" : "")
            : state.Gps ? "等待播放计时" : "已停止");
        radio.Text = string.Format(CultureInfo.InvariantCulture,
            "RF {0}    ·    {1:0.######} MHz    ·    {2} {3}",
            state.Rf ? "开启" : "关闭", state.Frequency / 1000000, PowerText(state.Power),
            state.PowerUnit == "DBM" ? "dBm" : state.PowerUnit);
        radio.ForeColor = state.Rf ? Accent : Muted;
        if (!powerEdited)
        {
            powerInput.Text = state.PowerUnit == "DBM" ? PowerText(state.Power) : "";
            powerEdited = false;
        }
    }

    private static string PowerText(double power)
    {
        return power.ToString("0.##", CultureInfo.CurrentCulture);
    }

    private static string DurationText(TimeSpan time)
    {
        return string.Format("{0:00}:{1:00}:{2:00}", (int)time.TotalHours, time.Minutes, time.Seconds);
    }

    private void SetButtons()
    {
        if (stop == null)
            return;
        var ready = !busy && !transferring && !stopping;
        var selected = scenarios.SelectedIndex >= 0;
        ipInput.Enabled = !transferring && !stopping && (!busy || readingStatus);
        connectAddress.Enabled = ready;
        refresh.Enabled = ready;
        scenarios.Enabled = ready && scenarios.Items.Count > 0;
        import.Enabled = ready && connected;
        export.Enabled = ready && connected && selected;
        start.Enabled = ready && connected && selected;
        powerInput.Enabled = ready && connected;
        applyPower.Enabled = ready && connected;
        stop.Enabled = !stopping;
    }

    private void SetMessage(string value, bool error = false)
    {
        message.ForeColor = error ? Error : Muted;
        message.Text = value;
    }

    private Button AddButton(string caption, int x, int y, int width, int height)
    {
        var button = new Button
        {
            Text = caption, Bounds = new Rectangle(x, y, width, height),
            FlatStyle = FlatStyle.Flat, BackColor = Color.White, UseVisualStyleBackColor = false
        };
        button.FlatAppearance.BorderColor = Color.FromArgb(197, 213, 223);
        Controls.Add(button);
        return button;
    }

    private static Label AddLabel(Control host, string caption, int x, int y, int width, int height, Color color)
    {
        var label = new Label
        {
            Text = caption, ForeColor = color, Bounds = new Rectangle(x, y, width, height),
            AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft
        };
        host.Controls.Add(label);
        return label;
    }

    private sealed class CatalogResult
    {
        public InstrumentStatus Status;
        public string[] Names;
        public string Error;
    }
}

internal sealed class InstrumentIpSettings
{
    private readonly string path;

    public InstrumentIpSettings(string path = null)
    {
        this.path = path ?? LocalPreferences.PathFor("instrument-ip.txt");
    }

    public string Load()
    {
        return Normalize(LocalPreferences.Read(path)) ?? E4438CInstrument.DefaultAddress;
    }

    public void Save(string address)
    {
        LocalPreferences.Write(path, address);
    }

    public static string Normalize(string input)
    {
        var parts = input.Trim().Split('.');
        if (parts.Length != 4)
            return null;
        for (var index = 0; index < parts.Length; index++)
        {
            byte value;
            if (!byte.TryParse(parts[index], NumberStyles.None, CultureInfo.InvariantCulture, out value))
                return null;
            parts[index] = value.ToString(CultureInfo.InvariantCulture);
        }
        return string.Join(".", parts);
    }
}

internal static class LocalPreferences
{
    public static string PathFor(string file)
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "E4438C_GPS", file);
    }

    public static string Read(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    public static void Write(string path, string value)
    {
        var directory = Path.GetDirectoryName(path);
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, value + Environment.NewLine);
            if (File.Exists(path))
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

}
