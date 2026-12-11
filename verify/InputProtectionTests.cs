using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    static class InputProtectionTests
    {
        static readonly string Log = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "input-safety-verification.log");
        static int lockRequests;
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();

        static void Check(string name, bool passed)
        {
            File.AppendAllText(Log, name + ": " + (passed ? "PASS" : "FAIL") + "\r\n");
            if (!passed) throw new Exception(name);
        }

        static object Field(object instance, string name)
        { return instance.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(instance); }

        static void PumpUntil(Func<bool> done, int timeout = 6000)
        {
            var clock = Stopwatch.StartNew();
            do
            {
                Application.DoEvents();
                if (done()) return;
                Thread.Sleep(10);
            } while (clock.ElapsedMilliseconds < timeout);
            throw new TimeoutException("검사 조건 대기 시간 초과");
        }

        static void PumpFor(int duration)
        {
            var clock = Stopwatch.StartNew();
            PumpUntil(() => clock.ElapsedMilliseconds >= duration, duration + 2000);
        }

        static void SendKeys(string text, bool physical = true)
        {
            var extra = physical ? new UIntPtr((ulong)InputNative.PhysicalTestMarker) : UIntPtr.Zero;
            foreach (char character in text)
            {
                ushort key = character == '\n' ? (ushort)13 : character == '\b' ? (ushort)8 : (ushort)character;
                var inputs = new[] {
                    new InputNative.Input { Type = 1, Data = new InputNative.InputData { Keyboard = new InputNative.KeyboardInput { Key = key, Extra = extra } } },
                    new InputNative.Input { Type = 1, Data = new InputNative.InputData { Keyboard = new InputNative.KeyboardInput { Key = key, Flags = 2, Extra = extra } } }
                };
                if (InputNative.SendInput(2, inputs, Marshal.SizeOf(typeof(InputNative.Input))) != 2) throw new Exception("SendInput 실패");
            }
        }

        static void RemoveHook(InputFilter filter, string name)
        {
            var field = typeof(InputFilter).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
            var handle = (IntPtr)field.GetValue(filter);
            Check(name + " 훅 소실 재현", handle != IntPtr.Zero && Native.UnhookWindowsHookEx(handle));
            field.SetValue(filter, IntPtr.Zero);
        }

        static Curtain Primary { get { return Application.OpenForms.Cast<Form>().OfType<Curtain>().Single(c => c.ShowsInterface); } }

        internal static void Run()
        {
            File.WriteAllText(Log, "");
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            InputGuard.TestLockWindows = delegate { Interlocked.Increment(ref lockRequests); return true; };
            var pinBefore = File.Exists(PinStore.FilePath) ? File.ReadAllBytes(PinStore.FilePath) : null;
            try
            {
                using (var fixture = new TrayDialog { Text = "Screen Guard · PIN 누출 회귀 검증", Width = 520, Height = 190 })
                using (var commands = new CommandWindow())
                using (var stop = new ManualResetEvent(false))
                {
                    var text = new TextBox { Dock = DockStyle.Top, Multiline = true, Height = 90 };
                    fixture.Controls.Add(text);
                    fixture.Show(); fixture.Activate(); text.Focus();
                    PumpUntil(() => GetForegroundWindow() == fixture.Handle && text.Focused, 45000);
                    Check("검증 전경 앱 포커스", text.Focused);
                    int forwarded = 0;
                    commands.Key = delegate { forwarded++; };
                    using (var legacy = new InputFilter(commands.Handle))
                    {
                        bool probe = legacy.Probe(stop);
                        if (!probe) File.AppendAllText(Log, "PROBE: " + legacy.ProbeFailure + "\r\n");
                        Check("단일 훅 정상 응답", probe);
                        SendKeys("12"); PumpUntil(() => forwarded == 2);
                        Check("정상 차단 시 뒤쪽 텍스트 없음", text.Text == "");
                        RemoveHook(legacy, "keyboard");
                        SendKeys("56"); PumpUntil(() => text.Text == "56");
                        Check("기존 단일 훅 소실 시 입력 누출 재현", text.Text == "56");
                    }
                    text.Clear();

                    using (var app = new GuardContext(new PinStore("9437"), true))
                    {
                        app.RequestCover();
                        Check("독립 프로세스와 두 입력 차단 경로 시작", app.IsCovered && ((InputGuard)Field(app, "inputGuard")).CompanionProcessId != Process.GetCurrentProcess().Id);
                        SendKeys("943"); PumpUntil(() => Primary.Dots.Length == 3);
                        Check("실제 메시지 경로로 PIN 전달 및 뒤쪽 입력 차단", text.Text == "" && Primary.InputReady);
                        SendKeys("\b\b\b"); PumpUntil(() => Primary.Dots.Length == 0);
                        SendKeys("68", false); PumpUntil(() => text.Text == "68");
                        Check("AI 주입 입력은 계속 전달", Primary.Dots.Length == 0);
                        text.Clear();

                        var guard = (InputGuard)Field(app, "inputGuard");
                        int childId = guard.CompanionProcessId;
                        guard.DropCompanionHooksForTest();
                        SendKeys("12"); PumpFor(80);
                        Check("활성 훅 소실 직후 본체의 예비 차단이 누출 방지", text.Text == "");
                        PumpUntil(() => guard.Faulted && Volatile.Read(ref lockRequests) > 0);
                        PumpFor(80);
                        Check("훅 소실 감지 시 PIN 비활성 및 Windows 잠금 요청", app.IsCovered && !Primary.InputReady && !Primary.CaretVisible);
                        SendKeys("9437\n"); PumpFor(100);
                        Check("오류 상태에서 PIN 해제 및 뒤쪽 전달 금지", app.IsCovered && text.Text == "");
                        app.Uncover();
                        Check("정상 해제 후 보조 프로세스 정리", Exited(childId));
                        int locksBefore = Volatile.Read(ref lockRequests);
                        PumpFor(900);
                        Check("해제 뒤 늦은 Windows 잠금 요청 없음", Volatile.Read(ref lockRequests) == locksBefore);
                        SendKeys("34"); PumpUntil(() => text.Text == "34");
                        Check("의도적 해제 후 키보드 복원", text.Text == "34");
                        text.Clear();

                        app.RequestCover();
                        guard = (InputGuard)Field(app, "inputGuard");
                        using (var child = Process.GetProcessById(guard.CompanionProcessId)) { child.Kill(); child.WaitForExit(2000); }
                        SendKeys("56"); PumpFor(80);
                        Check("보조 프로세스 종료 직후 본체가 누출 차단", text.Text == "");
                        PumpUntil(() => guard.Faulted && Volatile.Read(ref lockRequests) > locksBefore);
                        Check("보조 프로세스 종료 감지 및 Windows 잠금 요청", guard.Faulted);
                        app.Uncover();

                        var command = (CommandWindow)Field(app, "commands");
                        int previous = command.InputSession;
                        app.RequestCover();
                        Native.PostMessage(command.Handle, 0x8001, new IntPtr(57), new IntPtr(previous));
                        PumpFor(100);
                        Check("이전 잠금의 지연된 PIN 메시지 폐기", Primary.Dots.Length == 0);
                        SendKeys("9437\n"); PumpUntil(() => !app.IsCovered);
                        Check("정상 PIN 해제와 Enter 누출 방지", text.Text == "");

                        app.RequestCover();
                        guard = (InputGuard)Field(app, "inputGuard");
                        locksBefore = Volatile.Read(ref lockRequests);
                        Thread.Sleep(2200); // Deliberately stop the UI dispatcher, leaving both blocking threads alive.
                        PumpUntil(() => guard.Faulted && Volatile.Read(ref lockRequests) > locksBefore);
                        Check("UI 정지 중에도 독립 감시가 Windows 잠금 요청", guard.Faulted && text.Text == "");
                        app.Uncover();
                    }
                    CheckParentExit();
                }
                Check("운영 PIN 파일 유지", pinBefore == null ? !File.Exists(PinStore.FilePath) : pinBefore.SequenceEqual(File.ReadAllBytes(PinStore.FilePath)));
            }
            catch (Exception error) { File.AppendAllText(Log, "FAIL: " + error + "\r\n"); Environment.ExitCode = 1; }
        }

        static bool Exited(int id)
        {
            try { using (var process = Process.GetProcessById(id)) return process.HasExited; }
            catch (ArgumentException) { return true; }
        }

        static void CheckParentExit()
        {
            string folder = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "test-data");
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "input-child-" + Guid.NewGuid().ToString("N") + ".txt");
            using (var fixture = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--input-lifecycle-fixture \"" + path + "\"")
            { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden }))
            {
                try
                {
                    PumpUntil(() => File.Exists(path), 10000);
                    int id = Int32.Parse(File.ReadAllText(path));
                    fixture.Kill(); fixture.WaitForExit(2000);
                    PumpUntil(() => Exited(id));
                    Check("휴대폰 비상정지 방식의 본체 강제 종료 후 입력 차단 해제", Exited(id));
                }
                finally { if (!fixture.HasExited) { fixture.Kill(); fixture.WaitForExit(2000); } if (File.Exists(path)) File.Delete(path); }
            }
        }

        internal static void RunLifecycleFixture(string path)
        {
            Application.EnableVisualStyles();
            using (var app = new GuardContext(new PinStore("9437"), true))
            {
                app.RequestCover();
                File.WriteAllText(path, ((InputGuard)Field(app, "inputGuard")).CompanionProcessId.ToString());
                Application.Run(app);
            }
        }
    }
}
