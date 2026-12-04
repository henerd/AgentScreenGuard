using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    sealed class EmergencySettings
    {
        public bool Enabled;
        public string Token, BotName, ExecutablePath, PairHash;
        public long OwnerId, PairExpiresUtcTicks, LastUpdateId;
        public int PairAttempts;
    }

    sealed class EmergencyTarget
    {
        public int ProcessId, SessionId;
        public long StartUtcTicks;
        public string ExecutablePath;
    }

    sealed class EmergencyStore
    {
        internal readonly string Root;
        internal EmergencyStore(string root = null) { Root = root ?? Path.GetDirectoryName(PinStore.FilePath); }
        string SettingsPath { get { return Path.Combine(Root, "emergency.dat"); } }

        internal EmergencySettings Read()
        {
            if (!File.Exists(SettingsPath)) return new EmergencySettings();
            try
            {
                byte[] encrypted;
                using (var file = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                using (var buffer = new MemoryStream()) { file.CopyTo(buffer); encrypted = buffer.ToArray(); }
                byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                try { return new JavaScriptSerializer().Deserialize<EmergencySettings>(Encoding.UTF8.GetString(plain)); }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            catch (CryptographicException) { throw new InvalidDataException("비상정지 설정을 읽을 수 없습니다. 다시 연결하세요."); }
        }

        internal EmergencySettings Update(Action<EmergencySettings> change)
        {
            string key;
            using (var hash = SHA256.Create()) key = BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(Root)))).Replace("-", "");
            using (var mutex = new Mutex(false, "Local\\ScreenGuard.Emergency.Settings." + key))
            {
                bool entered;
                try { entered = mutex.WaitOne(5000); }
                catch (AbandonedMutexException) { entered = true; }
                if (!entered) throw new IOException("비상정지 설정을 사용 중입니다. 다시 시도하세요.");
                try
                {
                    var settings = Read();
                    change(settings);
                    byte[] plain = Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(settings));
                    try { WriteAtomic(SettingsPath, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser)); }
                    finally { Array.Clear(plain, 0, plain.Length); }
                    return settings;
                }
                finally { mutex.ReleaseMutex(); }
            }
        }

        internal static void WriteAtomic(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temporary, bytes);
                if (File.Exists(path)) File.Replace(temporary, path, null);
                else File.Move(temporary, path);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }

        internal void Status(string text)
        {
            try { WriteAtomic(Path.Combine(Root, "emergency-status.json"), Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(new EmergencyStatus { UtcTicks = DateTime.UtcNow.Ticks, Text = text }))); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    sealed class EmergencyStatus { public long UtcTicks; public string Text; }

    sealed class TelegramReply<T> { public bool ok { get; set; } public T result { get; set; } }
    sealed class TelegramUser { public long id { get; set; } public bool is_bot { get; set; } public string username { get; set; } }
    sealed class TelegramChat { public long id { get; set; } public string type { get; set; } }
    sealed class TelegramMessage { public long date { get; set; } public string text { get; set; } public TelegramUser from { get; set; } public TelegramChat chat { get; set; } }
    sealed class TelegramUpdate { public long update_id { get; set; } public TelegramMessage message { get; set; } }
    sealed class TelegramWebhook { public string url { get; set; } }

    sealed class EmergencyTelegram : IDisposable
    {
        readonly HttpClient client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        readonly string token;
        internal EmergencyTelegram(string botToken) { token = botToken; ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12; }

        internal async Task<T> Call<T>(string method, object payload, CancellationToken cancellation)
        {
            string json = new JavaScriptSerializer().Serialize(payload);
            using (var body = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await client.PostAsync("https://api.telegram.org/bot" + token + "/" + method, body, cancellation))
            {
                if (!response.IsSuccessStatusCode) throw new InvalidOperationException("Telegram 연결 오류 (HTTP " + (int)response.StatusCode + ")");
                var reply = new JavaScriptSerializer().Deserialize<TelegramReply<T>>(await response.Content.ReadAsStringAsync());
                if (reply == null || !reply.ok) throw new InvalidOperationException("Telegram 요청을 처리하지 못했습니다.");
                return reply.result;
            }
        }

        internal Task<TelegramMessage> Send(long ownerId, string text, CancellationToken cancellation)
        {
            return Call<TelegramMessage>("sendMessage", new { chat_id = ownerId, text = text, reply_markup = new { keyboard = new[] { new[] { "⛔ 비상 정지" }, new[] { "상태 확인" } }, resize_keyboard = true, is_persistent = true } }, cancellation);
        }
        public void Dispose() { client.Dispose(); }
    }

    static class EmergencyCommands
    {
        internal static string Hash(string code)
        {
            using (var hash = SHA256.Create()) return Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(code)));
        }

        internal static string Accept(TelegramMessage message, EmergencySettings settings, long earliestUnix, DateTime now)
        {
            long nowUnix = (long)(now - new DateTime(1970, 1, 1)).TotalSeconds;
            if (!settings.Enabled || message == null || message.chat == null || message.from == null || message.from.is_bot
                || message.chat.type != "private" || message.chat.id != message.from.id || message.date < Math.Max(earliestUnix, nowUnix - 90)
                || message.date > nowUnix + 30) return null;
            string text = (message.text ?? "").Trim();
            if (settings.OwnerId == 0)
            {
                if (String.IsNullOrEmpty(settings.PairHash) || now.Ticks > settings.PairExpiresUtcTicks || settings.PairAttempts >= 5 || !text.StartsWith("/pair ", StringComparison.Ordinal)) return null;
                settings.PairAttempts++;
                string candidate = Hash(text.Substring(6).Trim());
                int difference = candidate.Length ^ settings.PairHash.Length;
                for (int i = 0; i < Math.Min(candidate.Length, settings.PairHash.Length); i++) difference |= candidate[i] ^ settings.PairHash[i];
                if (difference != 0) return null;
                settings.OwnerId = message.from.id;
                settings.PairHash = null;
                return "paired";
            }
            if (message.from.id != settings.OwnerId) return null;
            if (text == "/stop" || text == "⛔ 비상 정지") return "stop";
            if (text == "/status" || text == "/start" || text == "상태 확인") return "status";
            return null;
        }
    }

    static class EmergencyController
    {
        const string MutexName = "Local\\AgentScreenGuard.Emergency.Agent";
        const string StopEventName = "Local\\AgentScreenGuard.Emergency.Stop";
        static readonly EmergencyStore Store = new EmergencyStore();
        static string TargetPath { get { return Path.Combine(Store.Root, "emergency-target.json"); } }

        internal static void RegisterTarget()
        {
            using (var process = Process.GetCurrentProcess())
            {
                var target = new EmergencyTarget { ProcessId = process.Id, SessionId = process.SessionId, StartUtcTicks = process.StartTime.ToUniversalTime().Ticks, ExecutablePath = Application.ExecutablePath };
                EmergencyStore.WriteAtomic(TargetPath, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(target)));
            }
        }

        internal static bool StopTarget(EmergencyTarget target, string expectedPath)
        {
            if (target == null || String.IsNullOrEmpty(expectedPath) || !String.Equals(Path.GetFullPath(target.ExecutablePath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using (var process = Process.GetProcessById(target.ProcessId))
                {
                    if (process.Id == Process.GetCurrentProcess().Id || process.SessionId != target.SessionId || process.SessionId != Process.GetCurrentProcess().SessionId
                        || process.StartTime.ToUniversalTime().Ticks != target.StartUtcTicks
                        || !String.Equals(process.MainModule.FileName, Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)) return false;
                    process.Kill();
                    if (!process.WaitForExit(5000)) throw new IOException("Screen Guard 종료를 확인하지 못했습니다.");
                    return true;
                }
            }
            catch (ArgumentException) { return false; }
        }

        static EmergencyTarget ReadTarget()
        {
            return File.Exists(TargetPath) ? new JavaScriptSerializer().Deserialize<EmergencyTarget>(File.ReadAllText(TargetPath)) : null;
        }

        static string TargetStatus(EmergencySettings settings, bool stop)
        {
            var target = ReadTarget();
            if (stop) return StopTarget(target, settings.ExecutablePath) ? "Screen Guard를 강제 종료했습니다. 화면 가림과 입력 차단이 해제됩니다." : "종료할 Screen Guard가 없습니다.";
            try
            {
                if (target == null) return "Screen Guard가 종료된 상태입니다.";
                using (var process = Process.GetProcessById(target.ProcessId))
                    return process.StartTime.ToUniversalTime().Ticks == target.StartUtcTicks && String.Equals(process.MainModule.FileName, settings.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                        ? "Screen Guard 실행 중입니다. 아래 비상 정지 버튼으로 종료할 수 있습니다." : "Screen Guard가 종료된 상태입니다.";
            }
            catch (ArgumentException) { return "Screen Guard가 종료된 상태입니다."; }
        }

        internal static void StartIfEnabled()
        {
            if (!Store.Read().Enabled) return;
            string helper = Path.Combine(Store.Root, "emergency-control.exe");
            if (AgentRunning())
            {
                bool stopping = false;
                try { using (var stop = EventWaitHandle.OpenExisting(StopEventName)) stopping = stop.WaitOne(0); }
                catch (WaitHandleCannotBeOpenedException) { }
                if (!stopping && File.Exists(helper) && FileVersionInfo.GetVersionInfo(helper).ProductVersion == AppInfo.Version) return;
                StopAgent();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (AgentRunning() && DateTime.UtcNow < deadline) Thread.Sleep(100);
                if (AgentRunning()) throw new IOException("이전 비상정지 제어 프로세스를 종료하지 못했습니다.");
            }
            File.Copy(Application.ExecutablePath, helper, true);
            Process.Start(new ProcessStartInfo(helper, "--emergency-agent") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Store.Root });
        }

        internal static bool AgentRunning()
        {
            try { using (Mutex.OpenExisting(MutexName)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }

        internal static void StopAgent()
        {
            try { using (var stop = EventWaitHandle.OpenExisting(StopEventName)) stop.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }

        internal static void RunAgent()
        {
            bool created;
            using (var mutex = new Mutex(true, MutexName, out created))
            {
                if (!created) return;
                using (var stop = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName))
                using (var cancellation = new CancellationTokenSource())
                {
                    var registration = ThreadPool.RegisterWaitForSingleObject(stop, delegate { cancellation.Cancel(); }, null, Timeout.Infinite, true);
                    try { Poll(cancellation.Token).GetAwaiter().GetResult(); }
                    finally { registration.Unregister(null); }
                }
            }
        }

        static async Task Poll(CancellationToken cancellation)
        {
            long earliest = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds;
            while (!cancellation.IsCancellationRequested)
            {
                try
                {
                    var settings = Store.Read();
                    if (!settings.Enabled || String.IsNullOrEmpty(settings.Token)) return;
                    string polledToken = settings.Token;
                    using (var telegram = new EmergencyTelegram(polledToken))
                    {
                        var updates = await telegram.Call<TelegramUpdate[]>("getUpdates", new { offset = settings.LastUpdateId + 1, timeout = 15, limit = 20, allowed_updates = new[] { "message" } }, cancellation);
                        Store.Status(settings.OwnerId == 0 ? "휴대폰 연결 대기 중" : "텔레그램 비상정지 연결 중");
                        foreach (var update in updates)
                        {
                            string action = null;
                            settings = Store.Update(delegate(EmergencySettings current)
                            {
                                if (!current.Enabled || current.Token != polledToken || update.update_id <= current.LastUpdateId) return;
                                current.LastUpdateId = update.update_id;
                                action = EmergencyCommands.Accept(update.message, current, earliest, DateTime.UtcNow);
                            });
                            if (action == null) continue;
                            string reply;
                            try { reply = action == "paired" ? "휴대폰 연결 완료. 아래 비상 정지 버튼 또는 /stop으로 Screen Guard를 종료하세요." : TargetStatus(settings, action == "stop"); }
                            catch (Exception) { reply = "Screen Guard 상태 확인 또는 종료에 실패했습니다. PC에서 프로그램을 확인하세요."; }
                            await telegram.Send(settings.OwnerId, reply, cancellation);
                        }
                    }
                }
                catch (OperationCanceledException) { if (cancellation.IsCancellationRequested) return; }
                catch (Exception) { Store.Status("텔레그램 연결 실패. 인터넷과 봇 토큰을 확인하세요."); }
                try { await Task.Delay(2000, cancellation); }
                catch (OperationCanceledException) { return; }
            }
        }

        internal static void ShowSettings()
        {
            using (var dialog = new EmergencyDialog()) dialog.ShowDialog();
        }
    }

    sealed class EmergencyDialog : TrayDialog
    {
        readonly EmergencyStore store = new EmergencyStore();
        readonly TextBox token;
        readonly Label status, pairing;
        readonly Button connect, disconnect;
        readonly Button close;
        bool connecting;
        readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 1500 };

        internal EmergencyDialog()
        {
            Text = "Screen Guard · 휴대폰 비상정지";
            Icon = AppInfo.Icon;
            ClientSize = new Size(610, 380);
            Font = new Font("맑은 고딕", 10);
            StartPosition = FormStartPosition.CenterScreen;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            Controls.Add(new Label { Text = "텔레그램에서 Screen Guard 종료", Location = new Point(24, 20), Size = new Size(560, 40), Font = new Font("맑은 고딕", 18) });
            Controls.Add(new Label { Text = "BotFather에서 /newbot으로 만든 전용 봇의 토큰을 입력하세요.\n휴대폰 연결 후 /stop 또는 비상 정지 버튼으로 종료합니다.", Location = new Point(24, 72), Size = new Size(560, 55) });
            token = new TextBox { Location = new Point(24, 138), Size = new Size(560, 30), UseSystemPasswordChar = true, MaxLength = 256 };
            connect = new Button { Text = "연결 시작 / 다시 연결", Location = new Point(24, 184), Size = new Size(230, 38) };
            disconnect = new Button { Text = "연결 해제", Location = new Point(270, 184), Size = new Size(130, 38) };
            close = new Button { Text = "닫기", Location = new Point(494, 318), Size = new Size(90, 38), DialogResult = DialogResult.Cancel };
            status = new Label { Location = new Point(24, 244), Size = new Size(560, 30) };
            pairing = new Label { Location = new Point(24, 279), Size = new Size(560, 38), AutoEllipsis = true };
            Controls.AddRange(new Control[] { token, connect, disconnect, status, pairing, close });
            CancelButton = close;
            connect.Click += delegate { Connect(); };
            disconnect.Click += delegate
            {
                try
                {
                    store.Update(delegate(EmergencySettings settings) { settings.Enabled = false; settings.Token = null; settings.OwnerId = 0; settings.PairHash = null; });
                    EmergencyController.StopAgent();
                    pairing.Text = "";
                    RefreshStatus();
                }
                catch (Exception) { status.Text = "연결을 해제하지 못했습니다. 다시 시도하세요."; }
            };
            timer.Tick += delegate { RefreshStatus(); };
            timer.Start();
            RefreshStatus();
        }

        async void Connect()
        {
            string value = token.Text.Trim();
            if (value.Length == 0)
            {
                try { value = store.Read().Token ?? ""; }
                catch (Exception) { status.Text = "저장된 토큰을 읽을 수 없습니다. 다시 입력하세요."; return; }
            }
            if (!Regex.IsMatch(value, @"^\d+:[A-Za-z0-9_-]{20,}$")) { status.Text = "BotFather 토큰을 입력하세요."; return; }
            connect.Enabled = disconnect.Enabled = false;
            close.Enabled = false;
            ControlBox = false;
            connecting = true;
            timer.Stop();
            try
            {
                using (var telegram = new EmergencyTelegram(value))
                {
                    var me = await telegram.Call<TelegramUser>("getMe", new { }, CancellationToken.None);
                    var webhook = await telegram.Call<TelegramWebhook>("getWebhookInfo", new { }, CancellationToken.None);
                    if (me.id <= 0 || String.IsNullOrEmpty(me.username) || !String.IsNullOrEmpty(webhook.url)) throw new InvalidOperationException("다른 서비스에서 사용하지 않는 전용 봇을 연결하세요.");
                    byte[] random = new byte[4];
                    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(random);
                    string code = (BitConverter.ToUInt32(random, 0) % 100000000).ToString("D8");
                    store.Update(delegate(EmergencySettings settings)
                    {
                        if (settings.Token != value) settings.LastUpdateId = 0;
                        settings.Enabled = true;
                        settings.Token = value;
                        settings.BotName = me.username;
                        settings.ExecutablePath = Application.ExecutablePath;
                        settings.OwnerId = 0;
                        settings.PairHash = EmergencyCommands.Hash(code);
                        settings.PairAttempts = 0;
                        settings.PairExpiresUtcTicks = DateTime.UtcNow.AddMinutes(10).Ticks;
                    });
                    EmergencyController.StartIfEnabled();
                    pairing.Text = "@" + me.username + " 채팅에 /pair " + code + " 보내기 (10분 이내)";
                    token.Clear();
                    status.Text = "휴대폰에서 연결 코드를 보내세요.";
                }
            }
            catch (Exception error) { status.Text = error is InvalidOperationException ? error.Message : "연결하지 못했습니다. 인터넷과 토큰을 확인하세요."; }
            finally { connecting = false; ControlBox = true; close.Enabled = true; connect.Enabled = disconnect.Enabled = true; timer.Start(); }
        }

        void RefreshStatus()
        {
            try
            {
                var settings = store.Read();
                if (!settings.Enabled) { status.Text = "휴대폰 비상정지가 연결되지 않았습니다."; return; }
                if (!EmergencyController.AgentRunning()) { status.Text = "비상정지 제어 프로세스가 실행되지 않았습니다. 다시 연결하세요."; return; }
                string statusPath = Path.Combine(store.Root, "emergency-status.json");
                if (File.Exists(statusPath))
                {
                    var agent = new JavaScriptSerializer().Deserialize<EmergencyStatus>(File.ReadAllText(statusPath));
                    if (DateTime.UtcNow.Ticks - agent.UtcTicks > TimeSpan.FromSeconds(45).Ticks) { status.Text = "제어 프로세스 응답이 없습니다."; return; }
                    if (agent.Text.StartsWith("텔레그램 연결 실패", StringComparison.Ordinal)) { status.Text = agent.Text; return; }
                }
                if (settings.OwnerId != 0) { status.Text = "@" + settings.BotName + " · 휴대폰 연결 완료"; pairing.Text = "봇 채팅에서 비상 정지 버튼 또는 /stop을 보내세요."; }
                else status.Text = settings.PairAttempts >= 5 || DateTime.UtcNow.Ticks > settings.PairExpiresUtcTicks ? "연결 코드가 만료되었습니다. 다시 연결하세요." : "휴대폰 연결 코드 입력 대기 중";
            }
            catch (Exception) { status.Text = "비상정지 설정을 읽을 수 없습니다."; }
        }

        protected override void Dispose(bool disposing) { if (disposing) timer.Dispose(); base.Dispose(disposing); }
        protected override void OnFormClosing(FormClosingEventArgs e) { if (connecting) e.Cancel = true; base.OnFormClosing(e); }
    }
}
