using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using QRCoder;

namespace AgentScreenGuard
{
    static class PhoneAuthentication
    {
        internal static string Hash(string value)
        {
            using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(value)));
        }
        internal static bool Equal(string first, string second)
        {
            if (first == null || second == null) return false;
            int difference = first.Length ^ second.Length;
            for (int i = 0; i < Math.Min(first.Length, second.Length); i++) difference |= first[i] ^ second[i];
            return difference == 0;
        }
        internal static string RandomToken()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        internal static string Pair(EmergencySettings settings, string code, DateTime now)
        {
            if (!settings.Enabled || String.IsNullOrEmpty(settings.PairHash) || settings.PairAttempts >= 5 || now.Ticks > settings.PairExpiresUtcTicks) return null;
            settings.PairAttempts++;
            if (code == null || code.Length != 8 || !code.All(Char.IsDigit) || !Equal(Hash(code), settings.PairHash)) return null;
            string token = RandomToken();
            settings.SessionHash = Hash(token);
            settings.PairHash = null;
            return token;
        }
        internal static bool Authorized(EmergencySettings settings, string token)
        {
            return settings.Enabled && !String.IsNullOrEmpty(token) && Equal(Hash(token), settings.SessionHash);
        }
    }

    static class PhoneCertificate
    {
        internal static X509Certificate2 Load(EmergencyStore store)
        {
            string path = Path.Combine(store.Root, "emergency-certificate.dat");
            byte[] pfx;
            if (File.Exists(path)) pfx = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
            else
            {
                using (var rsa = RSA.Create())
                {
                    rsa.KeySize = 2048;
                    var request = new CertificateRequest("CN=Screen Guard Emergency", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                    request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
                    using (var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(5)))
                        pfx = certificate.Export(X509ContentType.Pfx);
                }
                EmergencyStore.WriteAtomic(path, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            }
            try { return new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.UserKeySet); }
            finally { Array.Clear(pfx, 0, pfx.Length); }
        }
        internal static string Fingerprint(X509Certificate2 certificate)
        {
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(certificate.RawData)).Replace("-", "").ToLowerInvariant();
        }
    }

    static class PhoneNetwork
    {
        internal static bool Private(IPAddress address)
        {
            byte[] bytes = address.GetAddressBytes();
            return bytes.Length == 4 && (bytes[0] == 10 || bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31 || bytes[0] == 192 && bytes[1] == 168);
        }
        internal static UnicastIPAddressInformation Find()
        {
            foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces().OrderBy(adapter => adapter.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 0 : 1))
            {
                if (adapter.OperationalStatus != OperationalStatus.Up || !adapter.GetIPProperties().GatewayAddresses.Any(gateway => gateway.Address.AddressFamily == AddressFamily.InterNetwork && !gateway.Address.Equals(IPAddress.Any))) continue;
                foreach (var address in adapter.GetIPProperties().UnicastAddresses)
                    if (Private(address.Address)) return address;
            }
            throw new InvalidOperationException("PC를 휴대폰과 같은 Wi-Fi에 연결하세요.");
        }
        internal static bool SameSubnet(IPAddress peer, string address, string mask)
        {
            byte[] remote = peer.GetAddressBytes(), local = IPAddress.Parse(address).GetAddressBytes(), subnet = IPAddress.Parse(mask).GetAddressBytes();
            if (remote.Length != 4 || local.Length != 4 || subnet.Length != 4) return false;
            for (int i = 0; i < 4; i++) if ((remote[i] & subnet[i]) != (local[i] & subnet[i])) return false;
            return true;
        }
        internal static string Subnet(EmergencySettings settings)
        {
            byte[] address = IPAddress.Parse(settings.Address).GetAddressBytes(), mask = IPAddress.Parse(settings.SubnetMask).GetAddressBytes();
            int prefix = 0;
            for (int i = 0; i < 4; i++) { address[i] &= mask[i]; for (int bit = 7; bit >= 0; bit--) if ((mask[i] & (1 << bit)) != 0) prefix++; }
            return new IPAddress(address) + "/" + prefix;
        }
    }

    sealed class PhoneEmergencyServer
    {
        readonly EmergencyStore store;
        readonly Func<bool, string> control;
        internal int ListeningPort { get; private set; }
        internal PhoneEmergencyServer(EmergencyStore settings, Func<bool, string> action) { store = settings; control = action; }

        internal async Task Run(CancellationToken cancellation)
        {
            var settings = store.Read();
            if (!settings.Enabled) return;
            var listener = new TcpListener(IPAddress.Parse(settings.Address), settings.Port);
            using (var certificate = PhoneCertificate.Load(store))
            using (var slots = new SemaphoreSlim(4))
            using (cancellation.Register(delegate { listener.Stop(); }))
            {
                listener.Start(8);
                ListeningPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                var requests = new List<Task>();
                store.Status("휴대폰 연결 대기 · " + settings.Address + ":" + settings.Port);
                try
                {
                    while (!cancellation.IsCancellationRequested)
                    {
                        var client = await listener.AcceptTcpClientAsync();
                        if (!slots.Wait(0)) { client.Close(); continue; }
                        requests.RemoveAll(request => request.IsCompleted);
                        requests.Add(Task.Run(delegate
                        {
                            using (cancellation.Register(delegate { client.Close(); }))
                            try { Handle(client, certificate, settings); }
                            catch (Exception) { client.Close(); }
                            finally { slots.Release(); }
                        }));
                    }
                }
                catch (ObjectDisposedException) { if (!cancellation.IsCancellationRequested) throw; }
                catch (SocketException) { if (!cancellation.IsCancellationRequested) throw; }
                finally { listener.Stop(); }
                await Task.WhenAll(requests);
            }
        }

        void Handle(TcpClient client, X509Certificate2 certificate, EmergencySettings bound)
        {
            using (client)
            {
                var peer = ((IPEndPoint)client.Client.RemoteEndPoint).Address;
                if (!PhoneNetwork.SameSubnet(peer, bound.Address, bound.SubnetMask)) return;
                client.ReceiveTimeout = client.SendTimeout = 5000;
                using (var stream = new SslStream(client.GetStream(), false))
                {
                    stream.ReadTimeout = stream.WriteTimeout = 5000;
                    stream.AuthenticateAsServer(certificate, false, SslProtocols.Tls12, false);
                    string request = Line(stream);
                    string[] parts = request.Split(' ');
                    if (parts.Length != 3) return;
                    var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    int size = request.Length;
                    string line;
                    while ((line = Line(stream)).Length != 0)
                    {
                        size += line.Length;
                        if (size > 8192) throw new IOException("Request too large");
                        int colon = line.IndexOf(':');
                        if (colon > 0) headers[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                    }
                    int length = 0;
                    if (headers.ContainsKey("Content-Length") && (!Int32.TryParse(headers["Content-Length"], out length) || length < 0 || length > 2048)) return;
                    if (headers.ContainsKey("Transfer-Encoding")) return;
                    var body = new byte[length];
                    for (int read = 0; read < length; ) { int count = stream.Read(body, read, length - read); if (count == 0) return; read += count; }
                    var serializer = new JavaScriptSerializer();
                    if (parts[0] == "POST" && parts[1] == "/pair")
                    {
                        var payload = serializer.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(body));
                        string code = payload != null && payload.ContainsKey("code") ? payload["code"] : null;
                        string token = null;
                        store.Update(delegate(EmergencySettings current) { token = PhoneAuthentication.Pair(current, code, DateTime.UtcNow); });
                        Reply(stream, token == null ? 403 : 200, new { ok = token != null, token = token, message = token == null ? "연결 코드가 만료되었거나 올바르지 않아." : "PC 연결 완료" });
                        return;
                    }
                    string authorization;
                    headers.TryGetValue("Authorization", out authorization);
                    string bearer = authorization != null && authorization.StartsWith("Bearer ", StringComparison.Ordinal) ? authorization.Substring(7) : null;
                    if (!PhoneAuthentication.Authorized(store.Read(), bearer)) { Reply(stream, 401, new { ok = false, message = "PC에서 QR을 다시 스캔해 연결해 줘." }); return; }
                    bool stop = parts[0] == "POST" && parts[1] == "/stop";
                    if (!stop && !(parts[0] == "GET" && parts[1] == "/status")) { Reply(stream, 404, new { ok = false, message = "지원하지 않는 요청이야." }); return; }
                    try { Reply(stream, 200, new { ok = true, message = control(stop) }); }
                    catch (Exception) { Reply(stream, 500, new { ok = false, message = "종료 또는 상태 확인에 실패했어. PC를 확인해 줘." }); }
                }
            }
        }

        static string Line(Stream stream)
        {
            var bytes = new List<byte>();
            while (bytes.Count < 8192)
            {
                int value = stream.ReadByte();
                if (value < 0) throw new EndOfStreamException();
                if (value == 10) return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
                bytes.Add((byte)value);
            }
            throw new IOException("Header too large");
        }

        static void Reply(Stream stream, int code, object payload)
        {
            byte[] body = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(payload));
            byte[] headers = Encoding.ASCII.GetBytes("HTTP/1.1 " + code + " Result\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n");
            stream.Write(headers, 0, headers.Length);
            stream.Write(body, 0, body.Length);
            stream.Flush();
        }
    }

    static class EmbeddedLibraries
    {
        internal static void Initialize()
        {
            AppDomain.CurrentDomain.AssemblyResolve += delegate(object sender, ResolveEventArgs args)
            {
                if (!args.Name.StartsWith("QRCoder,", StringComparison.Ordinal)) return null;
                using (var resource = Assembly.GetExecutingAssembly().GetManifestResourceStream("ScreenGuard.QRCoder"))
                using (var buffer = new MemoryStream()) { resource.CopyTo(buffer); return Assembly.Load(buffer.ToArray()); }
            };
        }
    }

    static class PhonePairingQr
    {
        internal static Bitmap Create(EmergencySettings settings, string fingerprint, string code)
        {
            string payload = new JavaScriptSerializer().Serialize(new { v = 1, host = settings.Address, port = settings.Port, fingerprint = fingerprint, code = code, name = Environment.MachineName });
            using (var generator = new QRCodeGenerator())
            using (var data = generator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M))
            using (var renderer = new QRCode(data)) return renderer.GetGraphic(4);
        }
    }

    sealed class EmergencyDialog : TrayDialog
    {
        readonly Label status, address;
        readonly PictureBox qr;
        readonly EmergencyStore store = EmergencyController.Store;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1500 };

        internal EmergencyDialog()
        {
            Text = "Screen Guard · 휴대폰 비상정지";
            Icon = AppInfo.Icon;
            ClientSize = new Size(700, 500);
            Font = new Font("맑은 고딕", 10);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            Controls.Add(new Label { Text = "휴대폰에서 비상 정지", Location = new Point(24, 18), Size = new Size(650, 44), Font = new Font("맑은 고딕", 20) });
            Controls.Add(new Label { Text = "PC와 갤럭시를 같은 Wi-Fi에 연결해 줘.\n휴대폰 앱에서 QR을 스캔하면 PC와 연결돼.", Location = new Point(24, 78), Size = new Size(330, 60) });
            var pair = new Button { Text = "새 휴대폰 연결 · QR 만들기", Location = new Point(24, 160), Size = new Size(325, 44) };
            var firewall = new Button { Text = "Wi-Fi 연결 허용 (관리자)", Location = new Point(24, 220), Size = new Size(325, 44) };
            var disconnect = new Button { Text = "휴대폰 연결 해제", Location = new Point(24, 280), Size = new Size(325, 40) };
            qr = new PictureBox { Location = new Point(380, 78), Size = new Size(288, 288), BackColor = Color.White, SizeMode = PictureBoxSizeMode.Zoom };
            address = new Label { Location = new Point(24, 346), Size = new Size(650, 42) };
            status = new Label { Location = new Point(24, 399), Size = new Size(650, 44) };
            var close = new Button { Text = "닫기", Location = new Point(580, 450), Size = new Size(90, 34), DialogResult = DialogResult.Cancel };
            Controls.AddRange(new Control[] { pair, firewall, disconnect, qr, address, status, close });
            CancelButton = close;
            pair.Click += delegate { Pair(); };
            firewall.Click += delegate { EmergencyFirewall.RequestPermission(); };
            disconnect.Click += delegate
            {
                try
                {
                    store.Update(delegate(EmergencySettings settings) { settings.Enabled = false; settings.SessionHash = null; settings.PairHash = null; });
                    EmergencyController.StopAgent();
                    if (qr.Image != null) { qr.Image.Dispose(); qr.Image = null; }
                    RefreshStatus();
                }
                catch (Exception) { status.Text = "연결을 해제하지 못했어. 다시 눌러 줘."; }
            };
            timer.Tick += delegate { RefreshStatus(); };
            timer.Start();
            RefreshStatus();
        }

        void Pair()
        {
            try
            {
                var network = PhoneNetwork.Find();
                byte[] random = new byte[4];
                using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
                string code = (BitConverter.ToUInt32(random, 0) % 100000000).ToString("D8");
                var settings = store.Update(delegate(EmergencySettings current)
                {
                    current.Enabled = true;
                    current.Address = network.Address.ToString();
                    current.SubnetMask = network.IPv4Mask.ToString();
                    current.ExecutablePath = EmergencyController.TargetExecutablePath();
                    current.PairHash = PhoneAuthentication.Hash(code);
                    current.PairExpiresUtcTicks = DateTime.UtcNow.AddMinutes(10).Ticks;
                    current.PairAttempts = 0;
                    current.SessionHash = null;
                });
                string fingerprint;
                using (var certificate = PhoneCertificate.Load(store)) fingerprint = PhoneCertificate.Fingerprint(certificate);
                if (qr.Image != null) qr.Image.Dispose();
                qr.Image = PhonePairingQr.Create(settings, fingerprint, code);
                EmergencyController.RestartAgent();
                address.Text = settings.Address + ":" + settings.Port + " · QR은 10분 동안 유효해.";
                status.Text = "휴대폰 앱에서 QR을 스캔해 줘.";
            }
            catch (Exception error) { status.Text = error is InvalidOperationException ? error.Message : "연결 준비에 실패했어. PC의 Wi-Fi와 포트를 확인해 줘."; }
        }

        void RefreshStatus()
        {
            try
            {
                var settings = store.Read();
                if (!settings.Enabled) { status.Text = "휴대폰 연결이 꺼져 있어."; return; }
                if (!EmergencyController.AgentRunning()) { status.Text = "비상정지 프로세스가 꺼져 있어. QR을 다시 만들어 줘."; return; }
                if (!String.IsNullOrEmpty(settings.SessionHash)) status.Text = "휴대폰 연결 완료 · 앱에서 비상 정지를 누르면 종료돼.";
                else if (DateTime.UtcNow.Ticks > settings.PairExpiresUtcTicks || settings.PairAttempts >= 5) status.Text = "QR이 만료됐어. 새 휴대폰 연결 버튼으로 다시 만들어 줘.";
                else status.Text = "휴대폰 QR 스캔 대기 중 · 연결이 안 되면 Wi-Fi 연결을 허용해 줘.";
                address.Text = settings.Address + ":" + settings.Port;
            }
            catch (Exception) { status.Text = "휴대폰 연결 상태를 읽지 못했어."; }
        }

        protected override void Dispose(bool disposing) { if (disposing) { timer.Dispose(); if (qr.Image != null) qr.Image.Dispose(); } base.Dispose(disposing); }
    }
}
