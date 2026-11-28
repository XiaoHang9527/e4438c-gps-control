using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Cache;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

[assembly: AssemblyProduct("E4438C GPS Control")]
[assembly: AssemblyTitle("E4438C GPS 场景控制")]
[assembly: AssemblyVersion("7.0.0.0")]
[assembly: AssemblyFileVersion("7.0.0.0")]

internal sealed class GpsRelease
{
    public readonly Version Version;
    public readonly Uri Feed;
    public readonly Uri Download;
    public readonly string Sha256;
    public readonly long Size;
    public readonly string SignerSha256;

    public GpsRelease(Version version, Uri feed, Uri download, string sha256, long size, string signerSha256)
    {
        Version = version;
        Feed = feed;
        Download = download;
        Sha256 = sha256;
        Size = size;
        SignerSha256 = signerSha256;
    }

    public string FileName { get { return "E4438C_GPS_v" + GpsUpdates.VersionLabel(Version) + ".exe"; } }
}

internal static class GpsUpdates
{
    private const string Product = "E4438C GPS Control";
    private const int ManifestLimit = 64 * 1024;
    private const int ExecutableLimit = 32 * 1024 * 1024;
    private const SecurityProtocolType Tls12 = (SecurityProtocolType)3072;
    private const uint GenericWrite = 0x40000000;
    private const uint CreateAlways = 2;
    private const uint NormalFileAttributes = 0x80;
    private const int InvalidFunction = 1;
    private const int NotSupported = 50;
    private const int InvalidName = 123;
    private static readonly Regex DigestPattern = new Regex(@"\A[0-9a-fA-F]{64}\z");
    private static readonly Lazy<GpsPublisher> InstalledPublisher =
        new Lazy<GpsPublisher>(() => GpsAuthenticode.Verify(typeof(GpsUpdates).Assembly.Location));

    public static Version CurrentVersion { get { return typeof(GpsUpdates).Assembly.GetName().Version; } }

    static GpsUpdates()
    {
        // The legacy framework target cannot rely on the OS-default protocol switch.
        ServicePointManager.SecurityProtocol = Tls12;
    }

    public static string VersionLabel(Version version)
    {
        if (version.Revision != 0)
            return version.ToString(4);
        if (version.Minor != 0 || version.Build != 0)
            return version.ToString(3);
        return version.Major.ToString(CultureInfo.InvariantCulture);
    }

    public static Uri ParseFeed(string value)
    {
        Uri uri;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out uri) || !IsHttps(uri))
            throw new ArgumentException("请输入有效的 HTTPS 更新清单地址。");
        return uri;
    }

    public static GpsRelease Check(Uri feed, CancellationToken cancellation)
    {
        using (var json = new MemoryStream())
        {
            Fetch(feed, feed, json, ManifestLimit, 20000, cancellation);
            json.Position = 0;
            Manifest manifest;
            try
            {
                manifest = (Manifest)new DataContractJsonSerializer(typeof(Manifest)).ReadObject(json);
            }
            catch (SerializationException error)
            {
                throw new IOException("更新清单格式无效。", error);
            }
            Version version;
            Uri download;
            if (manifest == null || manifest.Product != Product ||
                !Version.TryParse(manifest.Version, out version) ||
                string.IsNullOrEmpty(manifest.Download) || !Uri.TryCreate(feed, manifest.Download, out download) ||
                !DigestPattern.IsMatch(manifest.Sha256 ?? "") ||
                (manifest.SignerSha256 != null && !DigestPattern.IsMatch(manifest.SignerSha256)) ||
                manifest.Size <= 0 || manifest.Size > ExecutableLimit)
                throw new IOException("更新清单的产品、版本、下载地址、大小或 SHA-256 无效。");
            RequireTrusted(feed, download);
            version = new Version(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));
            return new GpsRelease(version, feed, download, manifest.Sha256, manifest.Size, manifest.SignerSha256);
        }
    }

    public static GpsDownload Download(GpsRelease release, string directory, CancellationToken cancellation)
    {
        EnsureNewer(release);
        var destination = Path.Combine(directory, release.FileName);
        if (File.Exists(destination))
        {
            return new GpsDownload(destination, Verify(destination, release));
        }
        var pending = Path.Combine(directory, ".e4438c-download-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                Fetch(release.Feed, release.Download, file, release.Size, 120000, cancellation);
            var publisher = Verify(pending, release);
            cancellation.ThrowIfCancellationRequested();
            MarkInternetDownload(pending);
            try
            {
                File.Move(pending, destination);
            }
            catch (IOException)
            {
                if (!File.Exists(destination))
                    throw;
                publisher = Verify(destination, release);
            }
            return new GpsDownload(destination, publisher);
        }
        finally
        {
            File.Delete(pending);
        }
    }

    private static void MarkInternetDownload(string path)
    {
        // Preserve the origin of the executable for Windows' launch and reputation checks.
        var handle = CreateFile(path + ":Zone.Identifier", GenericWrite, 0, IntPtr.Zero, CreateAlways,
            NormalFileAttributes, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            // Some removable filesystems, including FAT, have no named streams.
            if (error == InvalidFunction || error == NotSupported || error == InvalidName)
                return;
            throw new IOException("无法记录更新文件的下载来源。", new Win32Exception(error));
        }
        using (var stream = new FileStream(handle, FileAccess.Write))
        {
            var zone = Encoding.ASCII.GetBytes("[ZoneTransfer]\r\nZoneId=3\r\n");
            stream.Write(zone, 0, zone.Length);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    public static FileStream OpenForLaunch(GpsRelease release, string path, CancellationToken cancellation)
    {
        EnsureNewer(release);
        var file = File.OpenRead(path);
        try
        {
            Verify(file, path, release);
            cancellation.ThrowIfCancellationRequested();
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public static void LaunchVerified(FileStream file)
    {
        var start = new ProcessStartInfo(file.Name)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(file.Name)
        };
        using (var process = Process.Start(start))
        {
            if (process == null)
                throw new IOException("Windows 未确认新版启动。");
        }
    }

    private static void EnsureNewer(GpsRelease release)
    {
        if (release.Version.CompareTo(CurrentVersion) <= 0)
            throw new InvalidOperationException("只能安装高于当前版本的更新。");
    }

    private static GpsPublisher Verify(string path, GpsRelease release)
    {
        using (var file = File.OpenRead(path))
            return Verify(file, path, release);
    }

    private static GpsPublisher Verify(FileStream file, string path, GpsRelease release)
    {
        using (var sha = SHA256.Create())
        {
            if (file.Length != release.Size || !string.Equals(
                BitConverter.ToString(sha.ComputeHash(file)).Replace("-", ""), release.Sha256, StringComparison.OrdinalIgnoreCase))
                throw new IOException("文件大小或 SHA-256 与更新清单不符。已有文件可先移到其他位置，再尝试下载。");
        }
        AssemblyName assembly;
        try
        {
            assembly = AssemblyName.GetAssemblyName(path);
        }
        catch (BadImageFormatException error)
        {
            throw new IOException("下载内容不是有效的 E4438C 控制程序。", error);
        }
        if (assembly.Version != release.Version || assembly.Name != Path.GetFileNameWithoutExtension(release.FileName) ||
            FileVersionInfo.GetVersionInfo(path).ProductName != Product)
            throw new IOException("下载文件的产品或内置版本与更新清单不符。");
        var installed = InstalledPublisher.Value;
        var downloaded = GpsAuthenticode.Verify(path);
        if (installed != null && (downloaded == null ||
            !string.Equals(downloaded.Sha256, installed.Sha256, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("新版需使用与当前已签名程序相同的发布证书。");
        if (release.SignerSha256 != null && (downloaded == null ||
            !string.Equals(downloaded.Sha256, release.SignerSha256, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("新版的签名证书与更新清单不符。");
        return downloaded;
    }

    private static void Fetch(Uri feed, Uri uri, Stream destination, long limit, int timeout, CancellationToken cancellation)
    {
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation))
        {
            deadline.CancelAfter(timeout);
            try
            {
                for (var redirects = 0; redirects <= 5; redirects++)
                {
                    deadline.Token.ThrowIfCancellationRequested();
                    RequireTrusted(feed, uri);
                    var request = (HttpWebRequest)WebRequest.Create(uri);
                    request.AllowAutoRedirect = false;
                    request.CachePolicy = new RequestCachePolicy(RequestCacheLevel.NoCacheNoStore);
                    request.UserAgent = "E4438C-GPS-Control/" + CurrentVersion.ToString();
                    request.Timeout = timeout;
                    request.ReadWriteTimeout = 15000;
                    using (deadline.Token.Register(request.Abort))
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        var code = (int)response.StatusCode;
                        if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                        {
                            Uri next;
                            if (!Uri.TryCreate(uri, response.Headers["Location"], out next))
                                throw new IOException("更新服务器返回的跳转地址无效。");
                            uri = next;
                            continue;
                        }
                        if (code != 200)
                            throw new IOException("更新服务器返回 HTTP " + code + "。");
                        if (response.ContentLength > limit)
                            throw new IOException("更新服务器返回的文件超过允许的大小。");
                        using (var content = response.GetResponseStream())
                            CopyLimited(content, destination, limit, deadline.Token);
                        return;
                    }
                }
                throw new IOException("更新地址跳转次数过多。");
            }
            catch (Exception error)
            {
                cancellation.ThrowIfCancellationRequested();
                if (deadline.IsCancellationRequested)
                    throw new IOException("更新服务器响应超时。", error);
                var webError = error as WebException;
                if (webError != null)
                {
                    using (webError.Response)
                        throw new IOException("无法访问更新服务器。 " + webError.Message, error);
                }
                throw;
            }
        }
    }

    private static void CopyLimited(Stream source, Stream destination, long limit, CancellationToken cancellation)
    {
        var buffer = new byte[81920];
        var count = 0L;
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            cancellation.ThrowIfCancellationRequested();
            count += read;
            if (count > limit)
                throw new IOException("更新服务器返回的文件超过允许的大小。");
            destination.Write(buffer, 0, read);
        }
        cancellation.ThrowIfCancellationRequested();
    }

    private static bool IsHttps(Uri uri)
    {
        return uri != null && uri.IsAbsoluteUri && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IdnHost.Length != 0 && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);
    }

    private static void RequireTrusted(Uri feed, Uri uri)
    {
        if (IsHttps(feed) && IsHttps(uri))
        {
            if (string.Equals(feed.IdnHost, uri.IdnHost, StringComparison.OrdinalIgnoreCase) && feed.Port == uri.Port)
                return;
            if (feed.IdnHost == "github.com" && feed.IsDefaultPort && uri.IsDefaultPort &&
                (uri.IdnHost == "release-assets.githubusercontent.com" || uri.IdnHost == "objects.githubusercontent.com"))
                return;
        }
        throw new IOException("更新文件必须来自同一 HTTPS 发布站点或 GitHub 官方下载域名。");
    }

    [DataContract]
    private sealed class Manifest
    {
        [DataMember(Name = "product", IsRequired = true)]
        public string Product { get; set; }
        [DataMember(Name = "version", IsRequired = true)]
        public string Version { get; set; }
        [DataMember(Name = "download", IsRequired = true)]
        public string Download { get; set; }
        [DataMember(Name = "sha256", IsRequired = true)]
        public string Sha256 { get; set; }
        [DataMember(Name = "size", IsRequired = true)]
        public long Size { get; set; }
        [DataMember(Name = "signerSha256")]
        public string SignerSha256 { get; set; }
    }
}

internal sealed class GpsDownload
{
    public readonly string Path;
    public readonly GpsPublisher Publisher;

    public GpsDownload(string path, GpsPublisher publisher)
    {
        Path = path;
        Publisher = publisher;
    }
}

internal sealed class GpsPublisher
{
    public readonly string Name;
    public readonly string Sha256;

    public GpsPublisher(string name, string sha256)
    {
        Name = name;
        Sha256 = sha256;
    }
}

internal static class GpsAuthenticode
{
    private static readonly Guid VerifyAuthenticode = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
    private const int NoSignature = unchecked((int)0x800B0100);

    public static GpsPublisher Verify(string path)
    {
        var action = VerifyAuthenticode;
        var file = new TrustFile
        {
            Size = (uint)Marshal.SizeOf(typeof(TrustFile)),
            Path = Marshal.StringToCoTaskMemUni(path)
        };
        var data = new TrustData
        {
            Size = (uint)Marshal.SizeOf(typeof(TrustData)),
            UIChoice = 2,     // WTD_UI_NONE
            UnionChoice = 1, // WTD_CHOICE_FILE
            StateAction = 1, // WTD_STATEACTION_VERIFY
            ProviderFlags = 0x80 | 0x2000 // Check certificate revocation except root, disallow MD2/MD4.
        };
        try
        {
            data.File = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(TrustFile)));
            Marshal.StructureToPtr(file, data.File, false);
            var result = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            if (result == NoSignature)
                return null;
            if (result != 0)
                throw new IOException("Windows 无法验证此程序的 Authenticode 签名（0x" + result.ToString("X8") + "）。");
            var provider = WTHelperProvDataFromStateData(data.State);
            var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
            var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
            if (leaf == IntPtr.Zero)
                throw new IOException("无法读取 Windows 已验证的签名发布者。");
            var certificate = (ProviderCertificate)Marshal.PtrToStructure(leaf, typeof(ProviderCertificate));
            using (var cert = new X509Certificate2(certificate.Context))
            using (var sha = SHA256.Create())
                return new GpsPublisher(cert.GetNameInfo(X509NameType.SimpleName, false),
                    BitConverter.ToString(sha.ComputeHash(cert.RawData)).Replace("-", ""));
        }
        finally
        {
            if (data.State != IntPtr.Zero)
            {
                data.StateAction = 2; // WTD_STATEACTION_CLOSE
                WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
            Marshal.FreeHGlobal(data.File);
            Marshal.FreeCoTaskMem(file.Path);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        public uint Size;
        public IntPtr Path;
        public IntPtr Handle;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        public uint Size;
        public IntPtr PolicyCallback;
        public IntPtr Client;
        public uint UIChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr File;
        public uint StateAction;
        public IntPtr State;
        public IntPtr UrlReference;
        public uint ProviderFlags;
        public uint UIContext;
        public IntPtr SignatureSettings;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProviderCertificate
    {
        public uint Size;
        public IntPtr Context;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint index,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterIndex);
    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint index);
}
