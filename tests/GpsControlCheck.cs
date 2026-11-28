using System;
using System.Drawing;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows.Forms;

internal static class GpsControlCheck
{
    [STAThread]
    private static void Main(string[] args)
    {
        try
        {
            Run(args);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.GetType().Name + ": " + error.Message);
            Environment.ExitCode = 1;
        }
    }

    private static void Run(string[] args)
    {
        if (args.Length == 0 ||
            (args[0] != "status" && args[0] != "preview" && args[0] != "prepare" && args[0] != "mock") ||
            (args[0] == "mock" && (args.Length < 4 || args.Length > 5)) ||
            (args[0] == "preview" && args.Length != 2) ||
            ((args[0] == "status" || args[0] == "prepare") && args.Length > 2))
        {
            Console.Error.WriteLine("Usage: GpsControlCheck status [IPv4] | prepare [IPv4] | preview <image> | mock <scpi-port> <ftp-port> <fixtures> [image]");
            Environment.ExitCode = 2;
            return;
        }

        if (args[0] == "preview" || args[0] == "mock")
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
        }

        if (args[0] == "preview")
        {
            Preview(new E4438CInstrument(new InstrumentIpSettings().Load()), args[1], false);
            return;
        }

        if (args[0] == "prepare")
        {
            var live = ConnectToLiveAddress(args);
            var baseline = live.ReadStatus();
            Require(!baseline.Rf && !baseline.Gps);
            var flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic;
            var type = typeof(E4438CInstrument);
            var connect = type.GetMethod("Connect", flags);
            var prepare = type.GetMethod("PreparePlayback", flags);
            var catalog = live.ListScenarios();
            Require(catalog.Contains("KONA24H"));
            foreach (var hours in new[] { 2, 12, 24 }.Where(hours => catalog.Contains("KONA" + hours + "H")))
            {
                var name = "KONA" + hours + "H";
                var elapsed = Stopwatch.StartNew();
                try
                {
                    using (var scpi = (IDisposable)connect.Invoke(live, new object[] { CancellationToken.None, true }))
                    {
                        prepare.Invoke(live, new object[] { scpi, name, CancellationToken.None });
                        var query = scpi.GetType().GetMethod("Query");
                        var error = (string)query.Invoke(scpi, new object[] { ":SYST:ERR?", null });
                        Require(error.StartsWith("+0,") || error.StartsWith("0,"));
                    }
                    var state = live.ReadStatus();
                    Require(!state.Rf && state.Gps && state.Modulation && state.Scenario == name &&
                        state.Elapsed > TimeSpan.Zero && state.Power == baseline.Power &&
                        state.Duration == TimeSpan.FromHours(hours));
                    Console.WriteLine("Live {0}: ready in {1:F1}s, playback {2}/{3}, RF OFF",
                        name, elapsed.Elapsed.TotalSeconds, state.Elapsed, state.Duration);
                }
                finally
                {
                    var restored = live.Stop();
                    Require(!restored.Rf && !restored.Gps);
                }
            }
            return;
        }

        var mock = args[0] == "mock";
        var instrument = mock
            ? new E4438CInstrument("127.0.0.1", int.Parse(args[1]), int.Parse(args[2]))
            : ConnectToLiveAddress(args);
        var status = instrument.ReadStatus();
        var names = instrument.ListScenarios();
        Console.WriteLine("GPS directory: {0}", string.Join(", ", names));
        Console.WriteLine("RF={0} MSGPS={1} Scenario={2} Playback={3}/{4} Frequency={5} Power={6}",
            status.Rf, status.Gps, status.Scenario, status.Elapsed, status.Duration, status.Frequency, status.Power);
        Require(names.Contains("KONA12H"));
        if (!mock)
            return;

        CheckAddressSettings(instrument, args[3]);
        CheckTransfer(instrument, args[3]);
        CheckStopDuringWork(instrument, args[3]);
        RequireThrows<ArgumentException>(() => instrument.SetPower(99));
        var set = instrument.SetPower(-92.34);
        Require(!set.Rf && Math.Abs(set.Power - (-92.325)) < 0.000001);
        var first = instrument.Start("KONA12H");
        Require(first.Rf && first.Gps && first.Scenario == "KONA12H");
        Require(first.Duration == TimeSpan.FromHours(12) && first.Power == set.Power && first.PanelUpdates);
        var adjusted = instrument.SetPower(-95);
        Require(adjusted.Rf && adjusted.Scenario == first.Scenario && adjusted.Power == -95);
        var continued = instrument.Start("KONA12H");
        Require(continued.Rf && continued.Elapsed > first.Elapsed);
        var second = instrument.Start("KONA2H");
        Require(second.Rf && second.Scenario == "KONA2H" && second.Duration == TimeSpan.FromHours(2));
        var third = instrument.Start("KONA24H");
        Require(third.Rf && third.Scenario == "KONA24H" && third.Duration == TimeSpan.FromHours(24));
        try
        {
            if (args.Length > 4)
                Preview(instrument, args[4], true);
        }
        finally
        {
            var stopped = instrument.Stop();
            Require(!stopped.Rf && !stopped.Gps);
        }

        try
        {
            instrument.Start("BROKEN");
            throw new InvalidOperationException("Broken scenario should fail.");
        }
        catch (System.IO.IOException error)
        {
            Require(error.Message.Contains("已确认 RF 关闭"));
            Require(!instrument.ReadStatus().Rf);
        }
        var withoutPanel = instrument.Start("NOPANEL");
        Require(withoutPanel.Rf && !withoutPanel.PanelUpdates && withoutPanel.Scenario == "NOPANEL");
        Require(!instrument.Stop().Rf);
        Console.WriteLine("Mock IP, power, file validation, 24-hour playback, and stop-during-load/poll checks passed.");
    }

    private static E4438CInstrument ConnectToLiveAddress(string[] args)
    {
        var address = args.Length == 2 ? InstrumentIpSettings.Normalize(args[1]) : new InstrumentIpSettings().Load();
        if (address == null)
            throw new ArgumentException("Expected an IPv4 address.");
        return new E4438CInstrument(address);
    }

    private static void CheckAddressSettings(E4438CInstrument instrument, string directory)
    {
        var path = Path.Combine(directory, "instrument-ip.txt");
        var settings = new InstrumentIpSettings(path);
        var offline = "127.0.0.2";
        Require(settings.Load() == E4438CInstrument.DefaultAddress);
        File.WriteAllText(path, "300.0.0.1");
        Require(settings.Load() == E4438CInstrument.DefaultAddress);
        File.Delete(path);
        settings.Save(offline);

        using (var form = new GpsControl(instrument.WithAddress(settings.Load()), settings))
        {
            var input = ControlField<TextBox>(form, "ipInput");
            var connect = ControlField<Button>(form, "connectAddress");
            var connection = ControlField<Label>(form, "connection");
            var scenarios = ControlField<ComboBox>(form, "scenarios");
            var start = ControlField<Button>(form, "start");
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            WaitFor(() => connect.Enabled && connection.Text.Contains("状态未确认"));
            Require(input.Text == offline && scenarios.Items.Count == 0 && !start.Enabled);

            input.Text = "127.0.0.1/24";
            connect.PerformClick();
            Require(settings.Load() == offline && connection.Text.StartsWith(offline));
            Require(ControlField<Label>(form, "message").Text.Contains("IPv4"));

            input.Text = " 127.000.0.1 ";
            connect.PerformClick();
            WaitFor(() => connect.Enabled && start.Enabled && connection.Text.Contains("已连接"));
            Require(input.Text == instrument.Address && connection.Text.StartsWith(instrument.Address));
            Require(scenarios.Items.Contains("HAWAII") && Equals(scenarios.SelectedItem, "KONA12H"));
            WaitFor(() => new InstrumentIpSettings(path).Load() == instrument.Address);

            input.Text = offline;
            connect.PerformClick();
            WaitFor(() => connect.Enabled && connection.Text.Contains("状态未确认"));
            Require(connection.Text.StartsWith(offline) && scenarios.Items.Count == 0 && !start.Enabled);
            Require(settings.Load() == instrument.Address);
        }
    }

    private static void CheckStopDuringWork(E4438CInstrument instrument, string directory)
    {
        using (var form = new GpsControl(instrument, new InstrumentIpSettings(Path.Combine(directory, "test-ip.txt"))))
        {
            var scenarios = ControlField<ComboBox>(form, "scenarios");
            var start = ControlField<Button>(form, "start");
            var stop = ControlField<Button>(form, "stop");
            var refresh = ControlField<Button>(form, "refresh");
            var message = ControlField<Label>(form, "message");
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            WaitFor(() => start.Enabled);
            scenarios.SelectedItem = "SLOW";
            start.PerformClick();
            WaitFor(() => !start.Enabled && instrument.ReadStatus().Scenario == "SLOW");
            var elapsed = Stopwatch.StartNew();
            Require(stop.Enabled);
            stop.PerformClick();
            WaitFor(() => stop.Enabled && start.Enabled && message.Text.StartsWith("RF 已关闭"));
            Require(elapsed.Elapsed < TimeSpan.FromSeconds(4));
            Require(!instrument.ReadStatus().Rf && !instrument.ReadStatus().Gps);

            scenarios.SelectedItem = "RACE";
            start.PerformClick();
            WaitFor(() => !start.Enabled && instrument.ReadStatus().Rf);
            Require(stop.Enabled);
            stop.PerformClick();
            WaitFor(() => stop.Enabled && start.Enabled && message.Text.StartsWith("RF 已关闭"));
            Require(!instrument.ReadStatus().Rf && !instrument.ReadStatus().Gps);

            scenarios.SelectedItem = "POLL";
            start.PerformClick();
            WaitFor(() => start.Enabled && message.Text.Contains("正在输出"));
            // The mock blocks a status query a few seconds after starting this scenario.
            WaitFor(() => !refresh.Enabled);
            elapsed.Restart();
            Require(stop.Enabled);
            stop.PerformClick();
            WaitFor(() => stop.Enabled && refresh.Enabled && message.Text.StartsWith("RF 已关闭"));
            Require(elapsed.Elapsed < TimeSpan.FromSeconds(4));
            Require(!instrument.ReadStatus().Rf && !instrument.ReadStatus().Gps);
        }
    }

    private static void CheckTransfer(E4438CInstrument instrument, string directory)
    {
        var source = Path.Combine(directory, "KONA24H");
        var exported = Path.Combine(directory, "exported");
        var corrupt = Path.Combine(directory, "CORRUPT");
        var fixture = File.ReadAllBytes(source);
        Require(instrument.ImportScenario(source) == "KONA24H");
        RequireThrows<IOException>(() => instrument.ImportScenario(source));
        RequireThrows<IOException>(() => instrument.ImportScenario(Path.Combine(directory, "INVALID")));
        RequireThrows<IOException>(() => instrument.ImportScenario(Path.Combine(directory, "SHORT")));
        Require(!instrument.ListScenarios().Contains("INVALID"));
        Require(!instrument.ListScenarios().Contains("SHORT"));
        Require(instrument.ImportScenario(Path.Combine(directory, "FULLTAIL")) == "FULLTAIL");
        RequireThrows<IOException>(() => instrument.ImportScenario(corrupt));
        Require(!instrument.ListScenarios().Contains("CORRUPT"));
        instrument.ExportScenario("KONA24H", exported, false);
        Require(fixture.SequenceEqual(File.ReadAllBytes(exported)));
        RequireThrows<IOException>(() => instrument.ExportScenario("HAWAII", exported, false));
        RequireThrows<IOException>(() => instrument.ExportScenario("TRUNCATED", exported, true));
        Require(fixture.SequenceEqual(File.ReadAllBytes(exported)));
        instrument.ExportScenario("HAWAII", exported, true);
        Require(!fixture.SequenceEqual(File.ReadAllBytes(exported)));
        Require(!Directory.GetFiles(directory, ".gps-*.tmp").Any());
    }

    private static void Preview(E4438CInstrument instrument, string path, bool mock)
    {
        using (var form = new GpsControl(instrument, new InstrumentIpSettings()))
        {
            var list = ControlField<ComboBox>(form, "scenarios");
            var playback = ControlField<Label>(form, "playback");
            form.Opacity = 0;
            form.ShowInTaskbar = false;
            form.Show();
            WaitFor(() => list.SelectedItem != null);
            Require(list.Text == "KONA12H" && list.Items.Contains("KONA2H") && list.Items.Contains("HAWAII"));
            if (mock)
            {
                Require(playback.Text.Contains("24:00:00"));
                Require(form.Controls.OfType<Button>().Any(button => button.Text == "应用功率" && button.Enabled));
                list.SelectedItem = "KONA24H";
            }
            Console.WriteLine("UI playback: {0}", playback.Text);
            using (var preview = new Bitmap(form.Width, form.Height))
            {
                form.DrawToBitmap(preview, new Rectangle(Point.Empty, form.Size));
                preview.Save(path);
            }
        }
    }

    private static T ControlField<T>(GpsControl form, string name) where T : Control
    {
        return (T)typeof(GpsControl).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(form);
    }

    private static void WaitFor(Func<bool> ready, [CallerLineNumber] int line = 0)
    {
        var deadline = Stopwatch.StartNew();
        while (!ready() && deadline.ElapsedMilliseconds < 10000)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Require(ready(), line);
    }

    private static void RequireThrows<T>(Action operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new InvalidOperationException("Expected " + typeof(T).Name);
    }

    private static void Require(bool condition, [CallerLineNumber] int line = 0)
    {
        if (!condition)
            throw new InvalidOperationException("Verification failed at line " + line + ".");
    }
}
