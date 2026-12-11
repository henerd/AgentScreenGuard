using System;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    // Safe while the user works: no global hooks, SendInput, visible forms, focus changes or OS locking.
    static class InputStateTests
    {
        static readonly string Log = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "input-state-verification.log");
        static int checks;

        static void Check(string name, bool value)
        {
            File.AppendAllText(Log, name + ": " + (value ? "PASS" : "FAIL") + "\r\n");
            if (!value) throw new Exception(name);
            checks++;
        }

        internal static void Run()
        {
            File.WriteAllText(Log, "");
            try
            {
                var keys = new InputKeyState();
                Check("현장 숫자 첫 누름만 PIN 전달", keys.Route(57, 0x0100, false, false) == KeyDisposition.Pin && keys.Route(57, 0x0100, false, false) == KeyDisposition.Block);
                Check("새 현장 키의 해제도 뒤쪽 앱에서 차단", keys.Route(57, 0x0101, false, false) == KeyDisposition.Block);
                Check("놓은 숫자는 다시 PIN 입력 가능", keys.Route(57, 0x0100, false, false) == KeyDisposition.Pin);
                Check("Enter 누름은 제출하지 않음", keys.Route(13, 0x0100, false, false) == KeyDisposition.Block);
                Check("Enter를 놓을 때 한 번만 제출", keys.Route(13, 0x0101, false, false) == KeyDisposition.Pin && keys.Route(13, 0x0101, false, false) == KeyDisposition.Block);
                Check("누르지 않은 Enter 해제만으로 제출 금지", new InputKeyState().Route(13, 0x0101, false, false) == KeyDisposition.Block);
                Check("AI 주입 누름 및 해제 전달", keys.Route(52, 0x0100, true, false) == KeyDisposition.Pass && keys.Route(52, 0x0101, true, false) == KeyDisposition.Pass);

                foreach (int key in new[] { 48, 160, 161, 162, 163, 164, 165 })
                {
                    var held = new InputKeyState();
                    held.HeldBeforeCover.Add(key);
                    Check("잠그기 전 키 반복 차단 " + key, held.Route(key, 0x0104, false, false) == KeyDisposition.Block);
                    Check("기존 현장 키 해제는 Windows에 전달 " + key, held.Route(key, 0x0105, false, false) == KeyDisposition.Pass && !held.HeldBeforeCover.Contains(key));
                    held.HeldBeforeCover.Add(key);
                    Check("원격 해제가 기존 눌림 기록을 정리 " + key, held.Route(key, 0x0105, true, false) == KeyDisposition.Pass && !held.HeldBeforeCover.Contains(key));
                    Check("원격 해제 후 현장 첫 입력을 놓치지 않음 " + key, held.Route(key, 0x0100, false, false) == KeyDisposition.Pin);
                    Check("새 현장 키를 뒤쪽 앱으로 흘리지 않음 " + key, held.Route(key, 0x0101, false, false) == KeyDisposition.Block);
                }
                var unhealthy = new InputKeyState();
                Check("보호 오류 시 숫자 입력 및 해제 모두 차단", unhealthy.Route(57, 0x0100, false, true) == KeyDisposition.Block && unhealthy.Route(57, 0x0101, false, true) == KeyDisposition.Block);
                Check("보호 오류 시 Enter로 해제 금지", unhealthy.Route(13, 0x0100, false, true) == KeyDisposition.Block && unhealthy.Route(13, 0x0101, false, true) == KeyDisposition.Block);
                unhealthy.HeldBeforeCover.Add(164);
                Check("오류 중에도 기존 Alt 해제는 Windows에 전달", unhealthy.Route(164, 0x0105, false, true) == KeyDisposition.Pass);
                Check("오류 상태의 AI 주입 입력은 현장 PIN으로 처리하지 않음", unhealthy.Route(49, 0x0100, true, true) == KeyDisposition.Pass);

                Check("Win32 INPUT x64 구조 크기", IntPtr.Size == 8 && Marshal.SizeOf(typeof(InputNative.Input)) == 40);
                var marker = InputProbe.CreateMarker();
                Check("훅 확인 표시는 32비트 안에 저장", marker.ToUInt64() <= UInt32.MaxValue && InputProbe.Recognized(marker.ToUInt64()));
                Check("상위 32비트가 없어도 확인 표시 식별", InputProbe.Matches((uint)marker.ToUInt64(), marker));
                Check("마우스 경로의 상위 포인터 비트 변화에 독립", InputProbe.Matches(0x1234567800000000UL | marker.ToUInt64(), marker));
                Check("다른 확인 표시는 자기 응답으로 인정하지 않음", !InputProbe.Matches(marker.ToUInt64() ^ 1, marker));
                Check("일반 입력 표시를 훅 확인으로 오인하지 않음", !InputProbe.Recognized(0) && !InputProbe.Recognized(0x534754455354UL));
                Check("마우스 확인에 문서화된 휠 한 칸 사용", InputProbe.WheelFlag == 0x0800 && InputProbe.WheelDelta == 120);
                CheckMouseProbeCallback(marker);
                Check("Win32 INPUT union 위치", Marshal.OffsetOf(typeof(InputNative.Input), "Data").ToInt32() == 8);
                Check("키보드 INPUT extraInfo 위치", Marshal.OffsetOf(typeof(InputNative.KeyboardInput), "Extra").ToInt32() == 16);
                Check("마우스 INPUT extraInfo 위치", Marshal.OffsetOf(typeof(InputNative.MouseInput), "Extra").ToInt32() == 24);
                CheckCommandSessions();
                WatchdogTests.Run(Check);
                string production = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "..", "AgentScreenGuard.exe"));
                if (!File.Exists(production)) throw new FileNotFoundException("먼저 build.ps1을 실행하세요.", production);
                var assembly = Assembly.ReflectionOnlyLoadFrom(production);
                Check("배포 본체에 테스트용 Windows 잠금 대체 경로 없음", assembly.GetType("AgentScreenGuard.InputGuard").GetField("TestLockWindows", BindingFlags.Static | BindingFlags.NonPublic) == null);
                Check("배포 본체에 가상 현장 입력 표시 없음", assembly.GetType("AgentScreenGuard.InputNative").GetField("PhysicalTestMarker", BindingFlags.Static | BindingFlags.NonPublic) == null);
                Check("배포 본체에 훅 제거 테스트 경로 없음", assembly.GetType("AgentScreenGuard.InputGuard").GetMethod("DropCompanionHooksForTest", BindingFlags.Instance | BindingFlags.NonPublic) == null && assembly.GetType("AgentScreenGuard.InputFilter").GetMethod("DropHooksForTest", BindingFlags.Instance | BindingFlags.NonPublic) == null);
                File.AppendAllText(Log, "PASS: " + checks + " checks; no desktop input generated.\r\n");
            }
            catch (Exception error) { File.AppendAllText(Log, "FAIL: " + error + "\r\n"); Environment.ExitCode = 1; }
        }

        static void CheckCommandSessions()
        {
            using (var commands = new CommandWindow())
            {
                commands.InputSession = 42;
                int keys = 0, clicks = 0, faults = 0;
                commands.Key = delegate(int key) { if (key == 57) keys++; };
                commands.Click = delegate(System.Drawing.Point point) { if (point.X == -2000 && point.Y == 1200) clicks++; };
                commands.InputFault = delegate { faults++; };
                long pointValue = unchecked((uint)-2000) | (1200L << 32);
                foreach (int session in new[] { 41, 42 })
                {
                    Native.PostMessage(commands.Handle, 0x8001, new IntPtr(57), new IntPtr(session));
                    Native.PostMessage(commands.Handle, 0x8003, new IntPtr(pointValue), new IntPtr(session));
                    Native.PostMessage(commands.Handle, 0x8004, IntPtr.Zero, new IntPtr(session));
                }
                Application.DoEvents();
                Check("이전 잠금의 PIN 메시지 폐기", keys == 1);
                Check("이전 잠금의 클릭 폐기 및 음수 모니터 좌표 유지", clicks == 1);
                Check("이전 잠금의 오류 통보 폐기", faults == 1);
                commands.InputSession = 43;
                Native.PostMessage(commands.Handle, 0x8001, new IntPtr(57), new IntPtr(42));
                Application.DoEvents();
                Check("새 잠금에서도 이전 PIN 메시지 무효", keys == 1);
            }
        }

        static void CheckMouseProbeCallback(UIntPtr marker)
        {
            // Exercise the production callback parser without constructing a filter or installing a hook.
            var filter = (InputFilter)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(InputFilter));
            var seen = new ManualResetEvent(false);
            var data = Marshal.AllocHGlobal(32);
            var fields = BindingFlags.Instance | BindingFlags.NonPublic;
            typeof(InputFilter).GetField("mouseSeen", fields).SetValue(filter, seen);
            typeof(InputFilter).GetField("probeMarker", fields).SetValue(filter, marker);
            var callback = typeof(InputFilter).GetMethod("Mouse", fields);
            try
            {
                for (int i = 0; i < 32; i++) Marshal.WriteByte(data, i, 0);
                Marshal.WriteInt32(data, 8, 120 << 16);
                Marshal.WriteInt32(data, 12, 1);
                foreach (ulong extra in new[] { marker.ToUInt64(), 0x1234567800000000UL | marker.ToUInt64() })
                {
                    seen.Reset();
                    Marshal.WriteIntPtr(data, 24, new IntPtr(unchecked((long)extra)));
                    var result = (IntPtr)callback.Invoke(filter, new object[] { 0, new IntPtr(0x020A), data });
                    Check("마우스 콜백이 확인 응답 인식 및 소비 " + extra.ToString("X16"), result == new IntPtr(1) && seen.WaitOne(0));
                }
                seen.Reset();
                Marshal.WriteIntPtr(data, 24, new IntPtr(unchecked((long)(marker.ToUInt64() ^ 1))));
                Check("다른 마우스 확인 표시는 소비하되 자기 응답으로 인정하지 않음",
                    (IntPtr)callback.Invoke(filter, new object[] { 0, new IntPtr(0x020A), data }) == new IntPtr(1) && !seen.WaitOne(0));
            }
            finally { Marshal.FreeHGlobal(data); seen.Dispose(); }
        }
    }
}
