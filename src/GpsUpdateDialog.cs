using System;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class GpsUpdateDialog : Form
{
    private static readonly Color Ink = Color.FromArgb(20, 39, 58);
    private static readonly Color Muted = Color.FromArgb(80, 100, 117);
    private static readonly Color Error = Color.FromArgb(149, 43, 27);
    private readonly TextBox address = new TextBox();
    private readonly Button check;
    private readonly Button download;
    private readonly Button launch;
    private readonly Label message;
    private readonly ToolTip feedback = new ToolTip();
    private readonly string directory;
    private readonly string preference;
    private readonly Func<bool> canSwitchVersion;
    private readonly Action closeCurrent;
    private CancellationTokenSource pending;
    private GpsRelease release;
    private string downloaded;

    public GpsUpdateDialog(string directory, Func<bool> canSwitchVersion, Action closeCurrent, string preferencePath = null)
    {
        this.directory = directory;
        this.canSwitchVersion = canSwitchVersion;
        this.closeCurrent = closeCurrent;
        preference = preferencePath ?? LocalPreferences.PathFor("update-source.txt");
        Text = "E4438C GPS 在线更新";
        Font = new Font("Microsoft YaHei UI", 10F);
        BackColor = Color.FromArgb(240, 245, 249);
        ForeColor = Ink;
        ClientSize = new Size(576, 235);
        AutoScaleMode = AutoScaleMode.Font;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;

        var title = AddLabel("在线更新", 22, 14, 300, 32, Ink);
        title.Font = new Font(Font.FontFamily, 15F, FontStyle.Bold);
        AddLabel("当前版本 v" + GpsUpdates.VersionLabel(GpsUpdates.CurrentVersion), 362, 19, 192, 24, Muted)
            .TextAlign = ContentAlignment.MiddleRight;
        AddLabel("HTTPS 更新清单地址", 22, 60, 380, 23, Ink);
        address.Bounds = new Rectangle(22, 87, 532, 28);
        address.AccessibleName = "HTTPS 更新清单地址";
        address.Text = LocalPreferences.Read(preference);
        Controls.Add(address);
        message = AddLabel(address.Text.Length == 0 ? "填写可信发布方提供的清单地址。" : "",
            22, 123, 532, 49, Muted);
        message.AutoEllipsis = true;
        message.TextChanged += (sender, args) => feedback.SetToolTip(message, message.Text);
        check = AddButton("检查更新", 22, 181);
        download = AddButton("下载新版", 202, 181);
        launch = AddButton("启动新版", 382, 181);
        check.Click += async (sender, args) => await Check();
        download.Click += async (sender, args) => await Download();
        launch.Click += async (sender, args) => await Launch();
        address.TextChanged += (sender, args) =>
        {
            release = null;
            downloaded = null;
            SetButtons();
        };
        FormClosed += (sender, args) =>
        {
            if (pending != null)
                pending.Cancel();
            feedback.Dispose();
        };
        SetButtons();
    }

    private async Task Check()
    {
        Uri feed;
        try
        {
            feed = GpsUpdates.ParseFeed(address.Text);
        }
        catch (ArgumentException error)
        {
            SetMessage(error.Message, true);
            address.Focus();
            return;
        }
        release = null;
        downloaded = null;
        await Run(token => GpsUpdates.Check(feed, token), "正在检查更新…", found =>
        {
            var description = "v" + GpsUpdates.VersionLabel(found.Version);
            if (found.Version.CompareTo(GpsUpdates.CurrentVersion) > 0)
            {
                release = found;
                description = "发现 " + description + "。发布站点 " + feed.Host + "。";
            }
            else
                description = "当前已是此更新源的最新版本。发布版本 " + description + "。";

            try
            {
                LocalPreferences.Write(preference, feed.AbsoluteUri);
            }
            catch (IOException)
            {
                SetMessage(description + " 无法保存更新地址。", true);
                return;
            }
            catch (UnauthorizedAccessException)
            {
                SetMessage(description + " 无法保存更新地址。", true);
                return;
            }
            SetMessage(description);
        });
    }

    private Task Download()
    {
        var selected = release;
        return Run(token => GpsUpdates.Download(selected, directory, token), "正在下载并校验新版…", result =>
        {
            downloaded = result.Path;
            var publisher = result.Publisher == null ? "新版未签名，Windows 可能提示确认。"
                : "签名发布者 " + result.Publisher.Name + "。";
            SetMessage("已校验 " + Path.GetFileName(result.Path) + "。" + publisher + "启动新版会关闭当前窗口。");
        });
    }

    private async Task Launch()
    {
        if (!canSwitchVersion())
        {
            SetMessage("仪表操作正在进行。请等操作完成后启动新版。", true);
            return;
        }
        var selected = release;
        var path = downloaded;
        await Run(token => GpsUpdates.OpenForLaunch(selected, path, token), "正在复核更新文件…", file =>
        {
            if (!canSwitchVersion())
            {
                SetMessage("仪表操作正在进行。请等操作完成后启动新版。", true);
                return;
            }
            GpsUpdates.LaunchVerified(file);
            closeCurrent();
        });
    }

    private async Task Run<T>(Func<CancellationToken, T> action, string progress, Action<T> show)
    {
        using (var cancellation = new CancellationTokenSource())
        {
            pending = cancellation;
            SetButtons();
            SetMessage(progress);
            try
            {
                var result = await Task.Run(() => action(cancellation.Token));
                using ((object)result as IDisposable)
                {
                    if (!IsDisposed)
                        show(result);
                }
            }
            catch (Exception error)
            {
                if (!IsDisposed)
                    SetMessage(error.Message, true);
            }
            finally
            {
                pending = null;
                if (!IsDisposed)
                    SetButtons();
            }
        }
    }

    private void SetButtons()
    {
        var ready = pending == null;
        address.Enabled = ready;
        check.Enabled = ready;
        download.Enabled = ready && release != null && downloaded == null;
        launch.Enabled = ready && downloaded != null;
    }

    private void SetMessage(string text, bool error = false)
    {
        message.Text = text;
        message.ForeColor = error ? Error : Muted;
    }

    private Label AddLabel(string text, int x, int y, int width, int height, Color color)
    {
        var label = new Label { Text = text, ForeColor = color,
            Bounds = new Rectangle(x, y, width, height), TextAlign = ContentAlignment.MiddleLeft };
        Controls.Add(label);
        return label;
    }

    private Button AddButton(string text, int x, int y)
    {
        var button = new Button { Text = text, Bounds = new Rectangle(x, y, 172, 35) };
        Controls.Add(button);
        return button;
    }
}
