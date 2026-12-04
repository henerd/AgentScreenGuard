using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    sealed class EmergencySettings
    {
        public int Schema = 2, Port = 28643, PairAttempts;
        public bool Enabled;
        public string ExecutablePath, Address, SubnetMask, PairHash, SessionHash;
        public long PairExpiresUtcTicks;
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
                try
                {
                    var settings = new JavaScriptSerializer().Deserialize<EmergencySettings>(Encoding.UTF8.GetString(plain));
                    if (settings == null || String.IsNullOrEmpty(settings.Address)) return new EmergencySettings();
                    return settings;
                }
                finally { Array.Clear(plain, 0, plain.Length); }
            }
            catch (CryptographicException) { throw new InvalidDataException("비상정지 설정을 읽을 수 없습니다. 다시 연결하세요."); }
        }

        internal EmergencySettings Update(Action<EmergencySettings> change)
        {
            string key = PhoneAuthentication.Hash(Path.GetFullPath(Root)).Replace('/', '_').Replace('+', '-');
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

    static class EmergencyController
    {
        const string MutexName = "Local\\AgentScreenGuard.Emergency.Agent";
        const string StopEventName = "Local\\AgentScreenGuard.Emergency.Stop";
        internal static readonly EmergencyStore Store = new EmergencyStore();
        static string TargetPath { get { return Path.Combine(Store.Root, "emergency-target.json"); } }

        internal static void RegisterTarget()
        {
            using (var process = Process.GetCurrentProcess())
            {
                var target = new EmergencyTarget { ProcessId = process.Id, SessionId = process.SessionId, StartUtcTicks = process.StartTime.ToUniversalTime().Ticks, ExecutablePath = Application.ExecutablePath };
                EmergencyStore.WriteAtomic(TargetPath, Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(target)));
                if (Store.Read().Enabled) Store.Update(delegate(EmergencySettings settings) { settings.ExecutablePath = target.ExecutablePath; });
            }
        }

        internal static string TargetExecutablePath()
        {
            try
            {
                if (!File.Exists(TargetPath)) return Application.ExecutablePath;
                var target = new JavaScriptSerializer().Deserialize<EmergencyTarget>(File.ReadAllText(TargetPath));
                using (var process = Process.GetProcessById(target.ProcessId))
                    if (process.StartTime.ToUniversalTime().Ticks == target.StartUtcTicks && String.Equals(process.MainModule.FileName, target.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return target.ExecutablePath;
            }
            catch (Exception) { }
            return Application.ExecutablePath;
        }

        internal static bool StopTarget(EmergencyTarget target, string expectedPath)
        {
            if (target == null || String.IsNullOrEmpty(expectedPath) || !String.Equals(Path.GetFullPath(target.ExecutablePath), Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)) return false;
            try
            {
                using (var process = Process.GetProcessById(target.ProcessId))
                using (var self = Process.GetCurrentProcess())
                {
                    if (process.Id == self.Id || process.SessionId != target.SessionId || process.SessionId != self.SessionId
                        || process.StartTime.ToUniversalTime().Ticks != target.StartUtcTicks
                        || !String.Equals(process.MainModule.FileName, Path.GetFullPath(expectedPath), StringComparison.OrdinalIgnoreCase)) return false;
                    process.Kill();
                    if (!process.WaitForExit(5000)) throw new IOException("Screen Guard 종료를 확인하지 못했습니다.");
                    return true;
                }
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        internal static string Control(bool stop)
        {
            var settings = Store.Read();
            var target = File.Exists(TargetPath) ? new JavaScriptSerializer().Deserialize<EmergencyTarget>(File.ReadAllText(TargetPath)) : null;
            if (stop) return StopTarget(target, settings.ExecutablePath) ? "Screen Guard를 종료했어." : "Screen Guard가 이미 종료돼 있어.";
            try
            {
                if (target == null) return "Screen Guard 종료됨";
                using (var process = Process.GetProcessById(target.ProcessId))
                    return process.StartTime.ToUniversalTime().Ticks == target.StartUtcTicks && String.Equals(process.MainModule.FileName, settings.ExecutablePath, StringComparison.OrdinalIgnoreCase)
                        ? "Screen Guard 실행 중" : "Screen Guard 종료됨";
            }
            catch (ArgumentException) { return "Screen Guard 종료됨"; }
        }

        internal static bool AgentRunning()
        {
            try { using (Mutex.OpenExisting(MutexName)) return true; }
            catch (WaitHandleCannotBeOpenedException) { return false; }
        }

        internal static void StartIfEnabled()
        {
            if (!Store.Read().Enabled) return;
            string helper = Path.Combine(Store.Root, "emergency-control.exe");
            if (AgentRunning())
            {
                if (File.Exists(helper) && FileVersionInfo.GetVersionInfo(helper).ProductVersion == AppInfo.Version) return;
                StopAgent();
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (AgentRunning() && DateTime.UtcNow < deadline) Thread.Sleep(100);
                if (AgentRunning()) throw new IOException("이전 비상정지 프로세스를 종료하지 못했습니다.");
            }
            File.Copy(Application.ExecutablePath, helper, true);
            Process.Start(new ProcessStartInfo(helper, "--emergency-agent") { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Store.Root });
        }

        internal static void StopAgent()
        {
            try { using (var stop = EventWaitHandle.OpenExisting(StopEventName)) stop.Set(); }
            catch (WaitHandleCannotBeOpenedException) { }
        }

        internal static void RestartAgent()
        {
            StopAgent();
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (AgentRunning() && DateTime.UtcNow < deadline) Thread.Sleep(100);
            if (AgentRunning()) throw new IOException("비상정지 프로세스를 다시 시작하지 못했습니다.");
            StartIfEnabled();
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
                    try { new PhoneEmergencyServer(Store, Control).Run(cancellation.Token).GetAwaiter().GetResult(); }
                    catch (Exception) { Store.Status("비상정지 연결 실패. Wi-Fi 주소와 포트를 확인하세요."); }
                    finally { registration.Unregister(null); }
                }
            }
        }

        internal static void ShowSettings() { using (var dialog = new EmergencyDialog()) dialog.ShowDialog(); }
    }
}
