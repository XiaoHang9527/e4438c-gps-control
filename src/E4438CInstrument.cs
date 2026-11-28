using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

internal sealed class InstrumentStatus
{
    public string Scenario;
    public bool Rf;
    public bool Modulation;
    public bool Gps;
    public double Frequency;
    public double Power;
    public string PowerUnit;
    public TimeSpan Elapsed;
    public TimeSpan Duration;
    public bool PanelUpdates;
    public string Firmware;
    public string[] Options;

    public bool HasPlayback { get { return Duration > TimeSpan.Zero; } }
}

internal sealed class E4438CInstrument
{
    public const string DefaultAddress = "192.168.2.5";
    public const string PreferredScenario = "KONA12H";
    private const double GpsFrequency = 1575420000;
    private const int ScenarioLoadTimeout = 90000;
    private const int FtpTimeout = 60000;
    private const string Gps = ":SOUR:RAD:MSGP";
    private const string Scenario = Gps + ":SCEN";
    private static readonly Regex FileName = new Regex(@"\A[A-Za-z0-9_. -]{1,64}\z");
    private static readonly Regex UnixList = new Regex(
        @"^(?<kind>[-dl])[rwxstST-]{9}[+.@]?\s+(?:\S+\s+){7}(?<name>.+)$");
    private static readonly Regex DosList = new Regex(
        @"^\s*\d{1,2}[-/]\d{1,2}[-/]\d{2,4}\s+\d{1,2}:\d{2}\s*(?:AM|PM)?\s+(?<kind><DIR>|\d+)\s+(?<name>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex ListSummary = new Regex(@"^\s*total\s+\d+\s*$", RegexOptions.IgnoreCase);
    private static readonly Regex ScenarioDuration = new Regex(@"\|DURATION=([0-9]{2}:[0-9]{2}:[0-9]{2})(?=\||>)");
    private static readonly CultureInfo ScpiCulture = CultureInfo.InvariantCulture;
    private readonly string address;
    private readonly int scpiPort;
    private readonly int ftpPort;
    private readonly object outputGate = new object();
    private readonly object enablingGate = new object();
    private LineSocket enablingSocket;

    public E4438CInstrument(string address = DefaultAddress, int scpiPort = 5025, int ftpPort = 21)
    {
        this.address = address;
        this.scpiPort = scpiPort;
        this.ftpPort = ftpPort;
    }

    public string Address { get { return address; } }

    public E4438CInstrument WithAddress(string newAddress)
    {
        return new E4438CInstrument(newAddress, scpiPort, ftpPort);
    }

    public InstrumentStatus ReadStatus(CancellationToken cancellation = default(CancellationToken))
    {
        using (var scpi = Connect(cancellation))
        using (cancellation.Register(scpi.Abort))
            return ReadStatus(scpi);
    }

    public string[] ListScenarios(CancellationToken cancellation = default(CancellationToken))
    {
        using (var ftp = ConnectFtp(cancellation))
        using (cancellation.Register(ftp.Abort))
            return ListScenarios(ftp, cancellation);
    }

    public string ImportScenario(string path)
    {
        var name = Path.GetFileName(path);
        Require(IsScenarioName(name) && name.Length <= 23,
            "仪表文件名须为 1–23 个英文字母、数字、空格、点、连字符或下划线。");
        using (var source = File.OpenRead(path))
        {
            ValidateScenarioLength(source);
            source.Position = 0;
            using (var sha = SHA256.Create())
            {
                var expected = sha.ComputeHash(source);
                source.Position = 0;
                var uploaded = false;
                try
                {
                    using (Connect()) { }
                    using (var ftp = ConnectFtp())
                    {
                        Require(!ListScenarios(ftp).Contains(name, StringComparer.OrdinalIgnoreCase),
                            "仪表已有同名场景 " + name + "。请给本地文件改名后再导入。");
                        TransferFtp(ftp, "STOR " + name, data =>
                        {
                            uploaded = true;
                            source.CopyTo(data.Stream);
                        });
                        byte[] actual = null;
                        TransferFtp(ftp, "RETR " + name, data => actual = sha.ComputeHash(data.Stream));
                        Require(expected.SequenceEqual(actual), "导入后的文件与本地文件的校验值不一致。");
                        var stored = ListScenarios(ftp).FirstOrDefault(
                            item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                        Require(stored != null, "已传输文件，但在仪表目录中找不到该场景。");
                        return stored;
                    }
                }
                catch (Exception error)
                {
                    if (uploaded)
                        throw RemoveFailedUpload(name, error);
                    throw;
                }
            }
        }
    }

    private static void ValidateScenarioLength(FileStream source)
    {
        var header = new StringBuilder();
        for (var index = 0; index < 1024; index++)
        {
            var value = source.ReadByte();
            if (value < 0 || value > 127)
                break;
            header.Append((char)value);
            if (value == '>')
                break;
        }
        var text = header.ToString();
        Require(text.StartsWith("<REV=B|", StringComparison.Ordinal) && text.EndsWith(">", StringComparison.Ordinal),
            "请选择带有完整 REV B 文件头的 GPS 场景。");
        TimeSpan duration;
        Require(TryParseDuration(ScenarioDuration.Match(text).Groups[1].Value, out duration) &&
            duration > TimeSpan.Zero && (int)duration.TotalSeconds % 3 == 0,
            "REV B 文件头的 DURATION 无效。");
        var steps = (long)duration.TotalSeconds * 5 / 3;
        // Native samples can retain all 18 bytes of the last channel.
        var lastEpoch = source.Length - header.Length - steps * 144;
        Require(lastEpoch == 140 || lastEpoch == 144, "文件长度与 REV B 头中的时长不符。");
    }

    public void ExportScenario(string name, string path, bool overwrite)
    {
        Require(IsScenarioName(name), "场景文件名无效。");
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        var temporary = Path.Combine(directory, ".gps-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
            using (var ftp = ConnectFtp())
            {
                TransferFtp(ftp, "RETR " + name, data => data.Stream.CopyTo(file));
                Require(file.Length > 0, "仪表返回了空的场景文件。");
            }
            if (overwrite)
                File.Replace(temporary, path, null);
            else
                File.Move(temporary, path);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public InstrumentStatus SetPower(double dbm)
    {
        if (double.IsInfinity(dbm) || double.IsNaN(dbm))
            throw new ArgumentException("请输入有效的 dBm 数值。");
        using (var scpi = Connect())
        {
            var state = ReadStatus(scpi);
            if (state.PowerUnit != "DBM" || Math.Abs(ReadNumber(scpi, ":POW:OFFS?")) > 0.000001)
                throw new InvalidOperationException("请在仪表上使用 dBm，关闭幅度参考，并将幅度偏移设为 0 dB。");
            var options = scpi.Options;
            var maximum = MaximumPower(state.Frequency, options.Contains("UNB"), options.Contains("506"));
            if (dbm < -136 || dbm > maximum)
                throw new ArgumentException(string.Format(ScpiCulture,
                    "当前频率的功率范围为 −136 至 {0} dBm。", maximum));
            scpi.Send(":POW " + dbm.ToString("0.00", ScpiCulture) + "DBM");
            var updated = ReadStatus(scpi);
            Require(updated.PowerUnit == "DBM" && Math.Abs(updated.Power - dbm) <= 0.021,
                "仪表回读的功率与设定值不同。请查看仪表面板。");
            return updated;
        }
    }

    private static double MaximumPower(double frequency, bool unb, bool option506)
    {
        // E4428C/E4438C SCPI Command Reference, RF amplitude range by option.
        if (frequency <= 250e6) return unb ? 15 : option506 ? 12 : 11;
        if (frequency <= 1e9) return unb ? 17 : option506 ? 14 : 13;
        if (frequency <= 3e9) return unb ? 16 : option506 ? 13 : 10;
        if (frequency <= 4e9) return unb ? 13 : option506 ? 10 : 7;
        return 10;
    }

    private LineSocket ConnectFtp(CancellationToken cancellation = default(CancellationToken))
    {
        cancellation.ThrowIfCancellationRequested();
        var ftp = new LineSocket(address, ftpPort, FtpTimeout);
        try
        {
            using (cancellation.Register(ftp.Abort))
            {
                ExpectFtp(ftp, 220);
                ftp.Send("USER ");
                if (ExpectFtp(ftp, 230, 331).StartsWith("331", StringComparison.Ordinal))
                {
                    ftp.Send("PASS ");
                    ExpectFtp(ftp, 230);
                }
                ftp.Send("CWD GPS");
                ExpectFtp(ftp, 250);
            }
            return ftp;
        }
        catch
        {
            ftp.Dispose();
            throw;
        }
    }

    private string[] ListScenarios(LineSocket ftp, CancellationToken cancellation = default(CancellationToken))
    {
        var names = new List<string>();
        TransferFtp(ftp, "LIST", data =>
        {
            string line;
            while ((line = data.ReadLine()) != null)
            {
                if (string.IsNullOrWhiteSpace(line) || ListSummary.IsMatch(line))
                    continue;
                var row = line.TrimEnd();
                var match = UnixList.Match(row);
                if (!match.Success)
                    match = DosList.Match(row);
                Require(match.Success, "无法识别仪表 FTP 目录格式，请检查仪表 GPS 目录。");
                var kind = match.Groups["kind"].Value;
                if (kind == "d" || kind == "l" || kind.Equals("<DIR>", StringComparison.OrdinalIgnoreCase))
                    continue;
                var file = match.Groups["name"].Value;
                if (IsScenarioName(file))
                    names.Add(file);
            }
        }, cancellation);
        return names.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private void TransferFtp(LineSocket ftp, string command, Action<LineSocket> transfer,
        CancellationToken cancellation = default(CancellationToken))
    {
        ftp.Send(command == "LIST" ? "TYPE A" : "TYPE I");
        ExpectFtp(ftp, 200);
        ftp.Send("PASV");
        var response = ExpectFtp(ftp, 227);
        var match = Regex.Match(response, @"\(\d+,\d+,\d+,\d+,(\d{1,3}),(\d{1,3})\)");
        if (!match.Success)
            throw new IOException("仪表未返回有效的 FTP 数据端口。");
        var high = int.Parse(match.Groups[1].Value, ScpiCulture);
        var low = int.Parse(match.Groups[2].Value, ScpiCulture);
        var port = high * 256 + low;
        if (high > 255 || low > 255 || port == 0)
            throw new IOException("仪表返回的 FTP 数据端口无效。");

        using (var data = new LineSocket(address, port, FtpTimeout))
        using (cancellation.Register(data.Abort))
        {
            ftp.Send(command);
            ExpectFtp(ftp, 125, 150);
            transfer(data);
        }
        ExpectFtp(ftp, 226, 250);
    }

    private Exception RemoveFailedUpload(string name, Exception error)
    {
        try
        {
            using (var ftp = ConnectFtp())
            {
                var stored = ListScenarios(ftp).FirstOrDefault(
                    item => string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
                if (stored != null)
                {
                    ftp.Send("DELE " + stored);
                    ExpectFtp(ftp, 250);
                }
            }
        }
        catch (Exception cleanup)
        {
            return new IOException(error.Message + " 请检查仪表 GPS 目录是否残留 " + name +
                "。清理失败：" + cleanup.Message, error);
        }
        return new IOException(error.Message + " 仪表上未保留这次导入的文件。", error);
    }

    private static bool IsScenarioName(string name)
    {
        return !string.IsNullOrEmpty(name) && name == name.Trim() &&
            name != "." && name != ".." && FileName.IsMatch(name);
    }

    public InstrumentStatus Start(string name, CancellationToken cancellation = default(CancellationToken))
    {
        cancellation.ThrowIfCancellationRequested();
        if (!IsScenarioName(name) ||
            !ListScenarios(cancellation).Contains(name, StringComparer.Ordinal))
            throw new InvalidOperationException("仪表 GPS 目录中找不到所选场景。请刷新列表。");

        cancellation.ThrowIfCancellationRequested();
        var panelUpdates = TryEnablePanelUpdates(cancellation);
        using (var scpi = Connect(cancellation))
        {
            var preparing = false;
            try
            {
                using (cancellation.Register(scpi.Abort))
                {
                    var before = ReadStatus(scpi);
                    if (ReadyForRf(before, name) && before.Rf)
                    {
                        WaitForStartup(1100, cancellation);
                        var current = ReadStatus(scpi);
                        if (current.Rf && ReadyForRf(current, name) && current.Elapsed > before.Elapsed)
                        {
                            current.PanelUpdates = panelUpdates;
                            return current;
                        }
                    }

                    preparing = true;
                    PreparePlayback(scpi, name, cancellation);
                }
                lock (outputGate)
                {
                    lock (enablingGate)
                    {
                        cancellation.ThrowIfCancellationRequested();
                        scpi.Send(":OUTP ON");
                        scpi.Send(":OUTP?");
                        enablingSocket = scpi;
                    }
                    try
                    {
                        // A separate connection waits for this confirmation or its read timeout.
                        Require((scpi.ReadLine() ?? "").Trim() == "1", "仪表未确认 RF 开启。");
                    }
                    finally
                    {
                        lock (enablingGate)
                            enablingSocket = null;
                    }
                }
                cancellation.ThrowIfCancellationRequested();
                InstrumentStatus running;
                using (cancellation.Register(scpi.Abort))
                    running = ReadStatus(scpi);
                Require(running.Rf && ReadyForRf(running, name), "仪表未确认 GPS 射频输出。");
                running.PanelUpdates = panelUpdates;
                return running;
            }
            catch (Exception error)
            {
                cancellation.ThrowIfCancellationRequested();
                if (!preparing)
                    throw;
                scpi.Dispose();
                throw OutputFailure(error);
            }
        }
    }

    private bool TryEnablePanelUpdates(CancellationToken cancellation)
    {
        try
        {
            using (var scpi = Connect(cancellation))
            using (cancellation.Register(scpi.Abort))
            {
                scpi.Send(":DISP:REM ON");
                return ReadSwitch(scpi, ":DISP:REM?");
            }
        }
        catch (IOException)
        {
            cancellation.ThrowIfCancellationRequested();
            return false;
        }
    }

    private void PreparePlayback(LineSocket scpi, string name, CancellationToken cancellation)
    {
        SendWhileStarting(scpi, ":OUTP OFF", cancellation);
        Require(!ReadSwitch(scpi, ":OUTP?"), "仪表未确认 RF 关闭。");
        SendWhileStarting(scpi, Gps + " OFF", cancellation);
        Require(!ReadSwitch(scpi, Gps + "?"), "仪表未退出原 GPS 场景。");
        if (ReadScenario(scpi) != name)
        {
            // Loading a large scenario blocks the next SCPI reply for several seconds.
            SendWhileStarting(scpi, Scenario + " \"" + name + "\"", cancellation);
            Require(ReadScenario(scpi, ScenarioLoadTimeout) == name, "仪表未选中 " + name + "。");
        }
        SendWhileStarting(scpi, ":FREQ 1575420000", cancellation);
        SendWhileStarting(scpi, ":OUTP:MOD ON", cancellation);
        SendWhileStarting(scpi, Gps + " ON", cancellation);
        Require(ReadSwitch(scpi, Gps + "?"), "仪表未进入 MS-GPS 模式。");
        SendWhileStarting(scpi, Gps + ":PMOD RUN", cancellation);
        SendWhileStarting(scpi, Gps + ":REST", cancellation);
        ConfirmPlayback(scpi, name, cancellation);
    }

    private void SendWhileStarting(LineSocket scpi, string command, CancellationToken cancellation)
    {
        lock (outputGate)
        {
            cancellation.ThrowIfCancellationRequested();
            scpi.Send(command);
        }
    }

    public InstrumentStatus Stop()
    {
        lock (enablingGate)
        {
            if (enablingSocket != null)
            {
                try
                {
                    // Queue OFF behind ON on the same TCP stream, even if the ON readback is delayed.
                    enablingSocket.Send(":OUTP OFF");
                }
                catch (IOException)
                {
                    // The independent connection below still attempts OFF and verifies its state.
                }
            }
        }
        using (var scpi = Connect(checkOption: false))
        {
            try
            {
                lock (outputGate)
                    DisableRf(scpi);
                scpi.Send(Gps + " OFF");
                var stopped = ReadStatus(scpi);
                Require(!stopped.Rf && !stopped.Gps, "仪表未确认 GPS 场景已停止。");
                return stopped;
            }
            catch (Exception error)
            {
                scpi.Dispose();
                throw OutputFailure(error);
            }
        }
    }

    private static InstrumentStatus ReadStatus(LineSocket scpi)
    {
        var status = new InstrumentStatus
        {
            Rf = ReadSwitch(scpi, ":OUTP?"),
            Modulation = ReadSwitch(scpi, ":OUTP:MOD?"),
            Gps = ReadSwitch(scpi, Gps + "?"),
            Scenario = ReadScenario(scpi),
            Frequency = ReadNumber(scpi, ":FREQ?"),
            Power = ReadNumber(scpi, ":POW?"),
            PowerUnit = scpi.Query(":DISP:ANN:AMPL:UNIT?").Trim('"').ToUpperInvariant(),
            Firmware = scpi.Firmware,
            Options = scpi.Options
        };
        if (status.Gps)
        {
            var fields = scpi.Query(Scenario + ":STAT?").Split(',');
            TimeSpan elapsed, duration;
            if (fields.Length >= 4 &&
                TryParseDuration(fields[2], out elapsed) &&
                TryParseDuration(fields[3], out duration))
            {
                status.Elapsed = elapsed;
                status.Duration = duration;
            }
        }
        return status;
    }

    private static double ReadNumber(LineSocket scpi, string command)
    {
        return double.Parse(scpi.Query(command), NumberStyles.Float, ScpiCulture);
    }

    private static bool TryParseDuration(string value, out TimeSpan time)
    {
        time = TimeSpan.Zero;
        var parts = value.Trim().Split(':');
        int hours, minutes, seconds;
        if (parts.Length != 3 ||
            !int.TryParse(parts[0], NumberStyles.None, ScpiCulture, out hours) || hours > 24 ||
            !int.TryParse(parts[1], NumberStyles.None, ScpiCulture, out minutes) || minutes >= 60 ||
            !int.TryParse(parts[2], NumberStyles.None, ScpiCulture, out seconds) || seconds >= 60)
            return false;
        time = new TimeSpan(hours, minutes, seconds);
        return time <= TimeSpan.FromHours(24);
    }

    private static bool ReadyForRf(InstrumentStatus status, string name)
    {
        return status.Scenario == name && status.Gps && status.Modulation &&
            Math.Abs(status.Frequency - GpsFrequency) < 1 &&
            status.HasPlayback && status.Elapsed < status.Duration &&
            (name != PreferredScenario || status.Duration == TimeSpan.FromHours(12)) &&
            (name != "KONA24H" || status.Duration == TimeSpan.FromHours(24));
    }

    private static void ConfirmPlayback(LineSocket scpi, string name, CancellationToken cancellation)
    {
        Require(scpi.Query(Gps + ":PMOD?") == "RUN", "仪表未进入 RUN 播放模式。");
        var deadline = Stopwatch.StartNew();
        TimeSpan? previous = null;
        while (deadline.Elapsed < TimeSpan.FromSeconds(12))
        {
            var status = ReadStatus(scpi);
            Require(!status.Rf, "准备场景时检测到 RF 已开启。");
            if (ReadyForRf(status, name))
            {
                if (previous.HasValue && status.Elapsed > previous.Value)
                    return;
                previous = status.Elapsed;
            }
            WaitForStartup(700, cancellation);
        }
        throw new IOException(name == PreferredScenario
            ? "未确认 KONA12H 的 12 小时播放计时开始推进。"
            : "未确认所选 GPS 场景开始播放。");
    }

    private static void WaitForStartup(int milliseconds, CancellationToken cancellation)
    {
        if (cancellation.WaitHandle.WaitOne(milliseconds))
            cancellation.ThrowIfCancellationRequested();
    }

    private Exception OutputFailure(Exception error)
    {
        try
        {
            using (var scpi = Connect(checkOption: false))
            {
                lock (outputGate)
                    DisableRf(scpi);
            }
        }
        catch
        {
            return new IOException(error.Message + " 当前 RF 状态无法确认，请查看仪表面板。", error);
        }
        return new IOException(error.Message + " 已确认 RF 关闭。", error);
    }

    private LineSocket Connect(CancellationToken cancellation = default(CancellationToken), bool checkOption = true)
    {
        cancellation.ThrowIfCancellationRequested();
        var scpi = new LineSocket(address, scpiPort);
        try
        {
            using (cancellation.Register(scpi.Abort))
            {
                var identity = scpi.Query("*IDN?").Split(',');
                Require(identity.Length >= 2 && identity[1].Trim() == "E4438C", "连接目标不是 E4438C。");
                scpi.Firmware = identity.Length >= 4 ? identity[3].Trim() : "";
                if (checkOption)
                {
                    scpi.Options = scpi.Query("*OPT?").Split(',').Select(option => option.Trim()).ToArray();
                    Require(scpi.Options.Contains("409"),
                        "仪表未报告 Option 409，无法使用实时 MS-GPS。固件 " + scpi.Firmware + "。");
                }
            }
            return scpi;
        }
        catch
        {
            scpi.Dispose();
            throw;
        }
    }

    private static string ReadScenario(LineSocket scpi, int? timeout = null)
    {
        return scpi.Query(Scenario + "?", timeout).Trim('"');
    }

    private static bool ReadSwitch(LineSocket scpi, string command)
    {
        var reply = scpi.Query(command);
        Require(reply == "0" || reply == "1", "仪表返回了无法识别的开关状态。");
        return reply == "1";
    }

    private static void DisableRf(LineSocket scpi)
    {
        scpi.Send(":OUTP OFF");
        Require(!ReadSwitch(scpi, ":OUTP?"), "仪表未确认 RF 关闭。");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new IOException(message);
    }

    private static string ExpectFtp(LineSocket ftp, params int[] codes)
    {
        var response = ftp.ReadLine();
        int code;
        if (response == null || response.Length < 3 || !int.TryParse(response.Substring(0, 3), out code))
            throw new IOException("仪表的 FTP 服务提前断开。");
        if (response.Length >= 4 && response[3] == '-')
        {
            var end = response.Substring(0, 3) + " ";
            do
            {
                response = ftp.ReadLine();
                if (response == null)
                    throw new IOException("仪表的 FTP 回复不完整。");
            } while (!response.StartsWith(end, StringComparison.Ordinal));
        }
        if (!codes.Contains(code))
            throw new IOException("仪表 FTP 回复 " + response);
        return response;
    }

    private sealed class LineSocket : IDisposable
    {
        private readonly TcpClient client = new TcpClient();
        private readonly StreamReader input;
        private readonly NetworkStream stream;
        public string Firmware;
        public string[] Options;

        public LineSocket(string address, int port, int timeout = 4500)
        {
            try
            {
                var connect = client.ConnectAsync(address, port);
                if (!connect.Wait(3000))
                    throw new IOException("连接 " + address + ":" + port + " 超时。");
                client.NoDelay = true;
                client.ReceiveTimeout = timeout;
                client.SendTimeout = timeout;
                stream = client.GetStream();
                input = new StreamReader(stream, Encoding.ASCII);
            }
            catch (Exception error)
            {
                client.Close();
                throw new IOException("无法连接 " + address + ":" + port + "。请检查网线和仪表 IP。", error);
            }
        }

        public NetworkStream Stream { get { return stream; } }

        public void Abort()
        {
            client.Close();
        }

        public void Send(string command)
        {
            var line = Encoding.ASCII.GetBytes(command + (command.StartsWith("*") || command.StartsWith(":") ? "\n" : "\r\n"));
            stream.Write(line, 0, line.Length);
        }

        public string ReadLine()
        {
            return input.ReadLine();
        }

        public string Query(string command, int? timeout = null)
        {
            var originalTimeout = stream.ReadTimeout;
            if (timeout.HasValue)
                stream.ReadTimeout = timeout.Value;
            try
            {
                Send(command);
                var response = ReadLine();
                if (response == null)
                    throw new IOException("连接已断开。");
                return response.Trim();
            }
            catch (IOException error)
            {
                throw new IOException("读取仪表 " + command + " 失败。", error);
            }
            finally
            {
                if (timeout.HasValue)
                    stream.ReadTimeout = originalTimeout;
            }
        }

        public void Dispose()
        {
            input.Dispose();
            client.Close();
        }
    }
}
