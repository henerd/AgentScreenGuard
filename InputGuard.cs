using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    // Independent processes keep blocking if either one's hooks or managed runtime stop.
    // Faults latch until Windows locks; never accept a PIN on an unverified input path.
    sealed class InputGuard : IDisposable
    {
#if INPUT_TEST
        // Only the verification executable replaces OS locking; absent from shipped builds.
        internal static Func<bool> TestLockWindows = delegate { return true; };
#endif
        internal static bool LockDesktop()
        {
#if INPUT_TEST
            return TestLockWindows();
#else
            return Native.LockWorkStation();
#endif
        }
        readonly InputFilter filter;
        readonly IntPtr target;
        readonly int session;
        readonly Func<bool> lockWindows;
        readonly EventWaitHandle stop, fault, ready, active, parentPulse, childPulse;
        readonly Mutex gate;
#if INPUT_TEST
        readonly EventWaitHandle testDrop, testDropped;
#endif
        readonly Process parent;
        readonly bool companion;
        Process child;
        Thread monitor;
        int disposed, started;
        internal string Id { get; private set; }
        internal bool Faulted { get { return fault.WaitOne(0); } }
        internal int CompanionProcessId { get { return child.Id; } }

        static string Name(string id, string suffix) { return "Local\\AgentScreenGuard.Input." + id + "." + suffix; }

        internal InputGuard(InputFilter filter, IntPtr target, int session, Func<bool> lockWindows = null)
            : this(Guid.NewGuid().ToString("N"), filter, target, session, false, null, lockWindows)
        {
            try
            {
                // Verify the local barrier while it is still the newest hook.
                if (!filter.Probe(stop)) throw new InvalidOperationException("본체 입력 보호를 확인하지 못했습니다.");
                using (var current = Process.GetCurrentProcess())
                    child = Process.Start(new ProcessStartInfo(Application.ExecutablePath,
                        String.Format(System.Globalization.CultureInfo.InvariantCulture, "--input-guard {0} {1} {2} {3} {4}",
                            current.Id, current.StartTime.ToUniversalTime().Ticks, target.ToInt64(), session, Id))
                    { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden });
                if (!ready.WaitOne(5000) || child.HasExited || fault.WaitOne(0) || !filter.Ping(stop))
                    throw new InvalidOperationException("독립 입력 보호를 확인하지 못했습니다.");
            }
            catch { Dispose(); throw; }
        }

        InputGuard(string id, InputFilter filter, IntPtr target, int session, bool companion, Process parent, Func<bool> lockWindows)
        {
            Id = id; this.filter = filter; this.target = target; this.session = session;
            this.companion = companion; this.parent = parent;
            this.lockWindows = lockWindows ?? LockDesktop;
            if (companion)
            {
                stop = EventWaitHandle.OpenExisting(Name(id, "stop"));
                fault = EventWaitHandle.OpenExisting(Name(id, "fault"));
                ready = EventWaitHandle.OpenExisting(Name(id, "ready"));
                active = EventWaitHandle.OpenExisting(Name(id, "active"));
                parentPulse = EventWaitHandle.OpenExisting(Name(id, "parent"));
                childPulse = EventWaitHandle.OpenExisting(Name(id, "child"));
                gate = Mutex.OpenExisting(Name(id, "gate"));
#if INPUT_TEST
                testDrop = EventWaitHandle.OpenExisting(Name(id, "test-drop"));
                testDropped = EventWaitHandle.OpenExisting(Name(id, "test-dropped"));
#endif
            }
            else
            {
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "stop"));
                fault = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "fault"));
                ready = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "ready"));
                active = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "active"));
                parentPulse = new EventWaitHandle(false, EventResetMode.AutoReset, Name(id, "parent"));
                childPulse = new EventWaitHandle(false, EventResetMode.AutoReset, Name(id, "child"));
                gate = new Mutex(false, Name(id, "gate"));
#if INPUT_TEST
                testDrop = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "test-drop"));
                testDropped = new EventWaitHandle(false, EventResetMode.ManualReset, Name(id, "test-dropped"));
#endif
            }
        }

        internal void Start()
        {
            if (Interlocked.Exchange(ref started, 1) != 0) throw new InvalidOperationException("입력 보호 감시는 한 번만 시작할 수 있습니다.");
            filter.Arm(fault);
            active.Set();
            monitor = new Thread(Monitor) { IsBackground = true, Name = "입력 보호 감시" };
            monitor.Start();
        }

        internal void RequireWindowsLock()
        {
            try { if (Volatile.Read(ref disposed) == 0) fault.Set(); }
            catch (ObjectDisposedException) { /* A concurrent normal release already ended this guard. */ }
        }

        void Monitor()
        {
            new InputWatchdog(stop, fault, companion ? parentPulse : childPulse, companion ? childPulse : parentPulse, gate,
                () => !companion || !parent.HasExited,
                () => companion ? !parent.HasExited : !child.HasExited,
                // The companion is the active/newest barrier; the local one is a verified dormant fallback.
                // Chain-calling a stalled peer from a hook would correlate both layers' timeouts.
                () => companion ? ProbeActiveFilter() : filter.Ping(stop),
                delegate
                {
                    if (companion) return true;
                    UIntPtr result;
                    return InputNative.SendMessageTimeout(target, 0, UIntPtr.Zero, IntPtr.Zero, 2, 1000, out result) != IntPtr.Zero;
                }, lockWindows, () => Native.PostMessage(target, 0x8004, IntPtr.Zero, new IntPtr(session))).Run();
        }

        bool ProbeActiveFilter()
        {
#if INPUT_TEST
            if (testDrop.WaitOne(0) && !testDropped.WaitOne(0)) { filter.DropHooksForTest(); testDropped.Set(); }
#endif
            return filter.Probe(stop);
        }
#if INPUT_TEST
        internal void DropCompanionHooksForTest()
        {
            testDrop.Set();
            if (!testDropped.WaitOne(1000)) throw new TimeoutException("검증용 훅 소실 요청 시간 초과");
        }
#endif

        internal static void RunCompanion(string[] args, Func<bool> lockWindows = null)
        {
            try
            {
                int pid, session; long ticks, handle; Guid id;
                if (args.Length != 6 || !Int32.TryParse(args[1], out pid) || !Int64.TryParse(args[2], out ticks) ||
                    !Int64.TryParse(args[3], out handle) || !Int32.TryParse(args[4], out session) || !Guid.TryParseExact(args[5], "N", out id)) return;
                using (var parent = Process.GetProcessById(pid))
                {
                    uint windowPid;
                    InputNative.GetWindowThreadProcessId(new IntPtr(handle), out windowPid);
                    if (parent.HasExited || parent.StartTime.ToUniversalTime().Ticks != ticks || windowPid != pid ||
                        parent.SessionId != Process.GetCurrentProcess().SessionId ||
                        !String.Equals(parent.MainModule.FileName, Application.ExecutablePath, StringComparison.OrdinalIgnoreCase)) return;
                    using (var filter = new InputFilter(new IntPtr(handle), session))
                    using (var guard = new InputGuard(id.ToString("N"), filter, new IntPtr(handle), session, true, parent, lockWindows))
                    {
                        if (!filter.Probe(guard.stop)) { guard.fault.Set(); return; }
                        guard.ready.Set();
                        var startup = Stopwatch.StartNew();
                        while (!guard.active.WaitOne(80))
                            if (guard.stop.WaitOne(0) || parent.HasExited || startup.ElapsedMilliseconds > 15000) return;
                        filter.Arm(guard.fault);
                        guard.Monitor();
                    }
                }
            }
            catch (Exception) { Environment.ExitCode = 1; }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            bool held = false;
            try
            {
                try { held = gate.WaitOne(1000); } catch (AbandonedMutexException) { held = true; }
                // Only the owner may authorize release. An exiting companion must not stop its owner's watchdog.
                if (!companion) stop.Set();
            }
            finally { if (held) gate.ReleaseMutex(); }
            if (monitor != null) monitor.Join(2500);
            if (child != null)
            {
                if (!child.WaitForExit(2500)) { child.Kill(); child.WaitForExit(1000); }
                child.Dispose();
            }
            filter.Dispose();
            // A third-party hook may still be holding a worker inside SendInput.
            if (!filter.Stopped || monitor != null && monitor.IsAlive) return;
            stop.Dispose(); fault.Dispose(); ready.Dispose(); active.Dispose(); parentPulse.Dispose(); childPulse.Dispose(); gate.Dispose();
#if INPUT_TEST
            testDrop.Dispose(); testDropped.Dispose();
#endif
        }
    }

    static class InputNative
    {
#if INPUT_TEST
        internal const long PhysicalTestMarker = 0x534754455354;
#endif
        [StructLayout(LayoutKind.Sequential)]
        internal struct Input { internal uint Type; internal InputData Data; }
        [StructLayout(LayoutKind.Explicit)]
        internal struct InputData { [FieldOffset(0)] internal KeyboardInput Keyboard; [FieldOffset(0)] internal MouseInput Mouse; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct KeyboardInput { internal ushort Key, Scan; internal uint Flags, Time; internal UIntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)]
        internal struct MouseInput { internal int X, Y; internal uint Data, Flags, Time; internal UIntPtr Extra; }
        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, Input[] input, int size);
        [DllImport("user32.dll", SetLastError = true)] internal static extern IntPtr SendMessageTimeout(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, uint flags, uint timeout, out UIntPtr result);
        [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    }
}
