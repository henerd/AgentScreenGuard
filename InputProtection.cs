using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

namespace AgentScreenGuard
{
    sealed class InputFilter : IDisposable
    {
        readonly Thread thread;
        readonly ManualResetEvent ready = new ManualResetEvent(false);
        readonly IntPtr target;
        readonly int session;
        readonly ManualResetEvent keyboardSeen = new ManualResetEvent(false), mouseSeen = new ManualResetEvent(false);
        readonly ManualResetEvent pumpSeen = new ManualResetEvent(false);
        readonly UIntPtr probeMarker = InputProbe.CreateMarker();
        readonly InputKeyState keyState = new InputKeyState();
        readonly HashSet<int> mouseButtonsHeldBeforeCover = new HashSet<int>();
        Native.HookProc keyboardProc, mouseProc;
        IntPtr keyboard, mouse;
        uint threadId;
        Exception failure;
        EventWaitHandle fault;
        long lastProbe;
        int disposed;
        internal string ProbeFailure;
        long observedMouseMarker;
        int observedWheelCallbacks;

        internal InputFilter(IntPtr target, int session = 0)
        {
            this.target = target;
            this.session = session;
            thread = new Thread(Run) { IsBackground = true, Name = "현장 입력 차단", Priority = ThreadPriority.AboveNormal };
            thread.Start();
            if (!ready.WaitOne(5000)) { Dispose(); throw new TimeoutException("입력 차단 스레드가 응답하지 않습니다."); }
            if (failure != null) { Dispose(); throw failure; }
        }

        internal void Arm(EventWaitHandle sharedFault)
        {
            Interlocked.Exchange(ref lastProbe, Stopwatch.GetTimestamp());
            fault = sharedFault;
        }

        internal bool Faulted
        {
            get
            {
                var shared = fault;
                if (shared == null) return false;
                // A resumed/stalled process must not accept another PIN before its watchdog runs.
                if ((Stopwatch.GetTimestamp() - Interlocked.Read(ref lastProbe)) / (double)Stopwatch.Frequency > 3)
                    shared.Set();
                return shared.WaitOne(0);
            }
        }

        internal bool Probe(WaitHandle stop)
        {
            keyboardSeen.Reset(); mouseSeen.Reset();
            Interlocked.Exchange(ref observedMouseMarker, 0);
            Interlocked.Exchange(ref observedWheelCallbacks, 0);
            var inputs = new[] {
                new InputNative.Input { Type = 1, Data = new InputNative.InputData { Keyboard = new InputNative.KeyboardInput { Key = 0x87, Flags = 2, Extra = probeMarker } } },
                new InputNative.Input { Type = 0, Data = new InputNative.InputData { Mouse = new InputNative.MouseInput { Flags = InputProbe.WheelFlag, Data = InputProbe.WheelDelta, Extra = probeMarker } } }
            };
            // Marked F24 release + a documented wheel detent, consumed by the active guard layer.
            // A zero-delta wheel/move may be discarded before it reaches a low-level hook.
            uint sent = InputNative.SendInput(2, inputs, Marshal.SizeOf(typeof(InputNative.Input)));
            if (sent != 2) { ProbeFailure = "SendInput=" + sent + ", error=" + Marshal.GetLastWin32Error(); return false; }
            var deadline = Stopwatch.StartNew();
            foreach (var seen in new[] { keyboardSeen, mouseSeen })
            {
                int remaining = Math.Max(0, 400 - (int)deadline.ElapsedMilliseconds);
                if (WaitHandle.WaitAny(new WaitHandle[] { seen, stop }, remaining) != 0)
                {
                    ProbeFailure = "keyboard=" + keyboardSeen.WaitOne(0) + ", mouse=" + mouseSeen.WaitOne(0) +
                        "; wheelCallbacks=" + Volatile.Read(ref observedWheelCallbacks) +
                        ", mouseMarker=" + unchecked((ulong)Interlocked.Read(ref observedMouseMarker)).ToString("X16") +
                        ", expected=" + probeMarker.ToUInt64().ToString("X8");
                    return false;
                }
            }
            Interlocked.Exchange(ref lastProbe, Stopwatch.GetTimestamp());
            return true;
        }

        internal bool Ping(WaitHandle stop)
        {
            pumpSeen.Reset();
            if (!Native.PostThreadMessage(threadId, 0x8006, IntPtr.Zero, IntPtr.Zero) ||
                WaitHandle.WaitAny(new WaitHandle[] { pumpSeen, stop }, 400) != 0) return false;
            Interlocked.Exchange(ref lastProbe, Stopwatch.GetTimestamp());
            return true;
        }

        bool IsProbe(IntPtr data, int offset, ManualResetEvent seen)
        {
            ulong marker = unchecked((ulong)Marshal.ReadIntPtr(data, offset).ToInt64());
            if (!InputProbe.Recognized(marker)) return false;
            if (InputProbe.Matches(marker, probeMarker)) seen.Set();
            return true;
        }

        void Run()
        {
            try
            {
                threadId = Native.GetCurrentThreadId();
                Native.Message message;
                Native.PeekMessage(out message, IntPtr.Zero, 0, 0, 0);
                if (Volatile.Read(ref disposed) != 0) return;
                keyboardProc = Keyboard;
                mouseProc = Mouse;
                var module = Native.GetModuleHandle(null);
                keyboard = Native.SetWindowsHookEx(13, keyboardProc, module, 0);
                mouse = Native.SetWindowsHookEx(14, mouseProc, module, 0);
                if (keyboard == IntPtr.Zero || mouse == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "현장 입력 차단을 시작하지 못했습니다.");
                if (Volatile.Read(ref disposed) != 0) return;
                // Balance input already delivered to Windows before installing the hooks.
                // This snapshot never delays or cancels covering the screen.
                for (int key = 1; key < 255; key++)
                {
                    if (Native.GetAsyncKeyState(key) >= 0) continue;
                    if (key == 1 || key == 2 || key == 4 || key == 5 || key == 6)
                        mouseButtonsHeldBeforeCover.Add(key);
                    else keyState.HeldBeforeCover.Add(key);
                }
                ready.Set();
                while (Native.GetMessage(out message, IntPtr.Zero, 0, 0) > 0)
                {
                    if (message.message == 0x8006) { pumpSeen.Set(); continue; }
                    Native.TranslateMessage(ref message); Native.DispatchMessage(ref message);
                }
            }
            catch (Exception error) { failure = error; }
            finally
            {
                RemoveHooks();
                ready.Set();
            }
        }

        IntPtr Keyboard(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code < 0) return Native.CallNextHookEx(keyboard, code, wParam, lParam);
            int flags = Marshal.ReadInt32(lParam, 8);
            int key = Marshal.ReadInt32(lParam);
            int message = wParam.ToInt32();
            if ((flags & 0x10) != 0 && key == 0x87 && message == 0x0101 && IsProbe(lParam, 16, keyboardSeen))
            {
                // Do not synchronously enter the dormant peer: its timeout could remove this layer too.
                return new IntPtr(1);
            }
#if INPUT_TEST
            if (Marshal.ReadIntPtr(lParam, 16) == new IntPtr(InputNative.PhysicalTestMarker)) flags &= ~0x12;
#endif
            var route = keyState.Route(key, message, (flags & 0x10) != 0, Faulted);
            if (route == KeyDisposition.Pass) return IntPtr.Zero;
            if (route == KeyDisposition.Pin && !Native.PostMessage(target, 0x8001, new IntPtr(key), new IntPtr(session)))
            { var shared = fault; if (shared != null) shared.Set(); }
            return new IntPtr(1);
        }

        IntPtr Mouse(int code, IntPtr wParam, IntPtr lParam)
        {
            if (code < 0) return Native.CallNextHookEx(mouse, code, wParam, lParam);
            int flags = Marshal.ReadInt32(lParam, 12);
            if ((flags & 1) != 0 && wParam.ToInt32() == 0x020A)
            {
                ulong extra = unchecked((ulong)Marshal.ReadIntPtr(lParam, 24).ToInt64());
                // Transport metadata only; never record pointer positions, clicks, keys or PINs.
                Interlocked.Exchange(ref observedMouseMarker, unchecked((long)extra));
                Interlocked.Increment(ref observedWheelCallbacks);
                if (IsProbe(lParam, 24, mouseSeen)) return new IntPtr(1);
            }
            if ((flags & 1) != 0) return IntPtr.Zero;
            if (wParam.ToInt32() == 0x0200) return IntPtr.Zero;
            int releasedButton = 0;
            switch (wParam.ToInt32())
            {
                case 0x0202: releasedButton = 1; break;
                case 0x0205: releasedButton = 2; break;
                case 0x0208: releasedButton = 4; break;
                case 0x020C: releasedButton = (Marshal.ReadInt32(lParam, 8) >> 16) == 1 ? 5 : 6; break;
            }
            if (mouseButtonsHeldBeforeCover.Remove(releasedButton))
                return IntPtr.Zero;
            if (wParam.ToInt32() == 0x0202 && !Faulted)
            {
                long point = (uint)Marshal.ReadInt32(lParam) | ((long)Marshal.ReadInt32(lParam, 4) << 32);
                if (!Native.PostMessage(target, 0x8003, new IntPtr(point), new IntPtr(session)))
                { var shared = fault; if (shared != null) shared.Set(); }
            }
            return new IntPtr(1);
        }

        internal bool Stopped { get { return !thread.IsAlive; } }
#if INPUT_TEST
        internal void DropHooksForTest() { RemoveHooks(); }
#endif

        void RemoveHooks()
        {
            var keyHook = Interlocked.Exchange(ref keyboard, IntPtr.Zero);
            var mouseHook = Interlocked.Exchange(ref mouse, IntPtr.Zero);
            if (keyHook != IntPtr.Zero) Native.UnhookWindowsHookEx(keyHook);
            if (mouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(mouseHook);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            // A stalled hook thread must not delay a deliberate release.
            RemoveHooks();
            Native.PostThreadMessage(threadId, 0x0012, IntPtr.Zero, IntPtr.Zero);
            if (thread.Join(2000)) { ready.Dispose(); keyboardSeen.Dispose(); mouseSeen.Dispose(); pumpSeen.Dispose(); }
        }
    }

}
