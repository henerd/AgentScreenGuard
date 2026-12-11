using System;
using System.IO;
using System.Threading;

namespace AgentScreenGuard
{
    static class WatchdogTests
    {
        sealed class Fixture : IDisposable
        {
            internal readonly EventWaitHandle Stop = new EventWaitHandle(false, EventResetMode.ManualReset);
            internal readonly EventWaitHandle Fault = new EventWaitHandle(false, EventResetMode.ManualReset);
            internal readonly EventWaitHandle PeerPulse = new EventWaitHandle(false, EventResetMode.AutoReset);
            internal readonly EventWaitHandle OwnPulse = new EventWaitHandle(false, EventResetMode.AutoReset);
            internal readonly ManualResetEvent Locked = new ManualResetEvent(false);
            internal readonly Mutex Gate = new Mutex();
            internal Func<bool> KeepRunning = () => true, PeerAlive = () => true, Probe = () => true, Ui = () => true;
            internal Action Notify = delegate { };
            internal int Locks;
            Thread worker;

            internal void Start()
            {
                PeerPulse.Set();
                var watchdog = new InputWatchdog(Stop, Fault, PeerPulse, OwnPulse, Gate,
                    () => KeepRunning(), () => PeerAlive(), () => Probe(), () => Ui(),
                    delegate { Interlocked.Increment(ref Locks); Locked.Set(); return false; }, () => Notify(), 5, 90, 10);
                worker = new Thread(watchdog.Run) { IsBackground = true };
                worker.Start();
            }

            internal bool Join() { return worker.Join(2000); }
            public void Dispose()
            {
                Stop.Set();
                if (worker != null && !worker.Join(2000)) throw new Exception("감시 검사 스레드 정리 실패");
                Stop.Dispose(); Fault.Dispose(); PeerPulse.Dispose(); OwnPulse.Dispose(); Locked.Dispose(); Gate.Dispose();
            }
        }

        internal static void Run(Action<string, bool> check)
        {
            using (var test = new Fixture())
            {
                test.Start();
                check("정상 보호 감시가 상태 신호를 보냄", test.OwnPulse.WaitOne(500) && !test.Fault.WaitOne(0) && test.Locks == 0);
                test.Stop.Set();
                check("정상 종료에서 Windows 잠금 요청 없음", test.Join() && test.Locks == 0);
            }
            using (var test = new Fixture())
            {
                test.PeerAlive = () => false; test.Start();
                check("보조 프로세스 소실 시 오류와 잠금 요청", test.Locked.WaitOne(1000) && test.Fault.WaitOne(0));
                test.PeerAlive = () => true; test.PeerPulse.Set();
                check("원인 복구 뒤에도 오류 상태는 자동 해제하지 않음", test.Fault.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Probe = () => false; test.Start();
                check("훅 응답 확인 실패 시 잠금 요청", test.Locked.WaitOne(1000) && test.Fault.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Ui = () => false; test.Start();
                check("화면 처리 정지 시 잠금 요청", test.Locked.WaitOne(1000) && test.Fault.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Probe = delegate { throw new IOException("검증용 감시 오류"); }; test.Start();
                check("감시 예외가 나도 잠금 시도", test.Locked.WaitOne(1000) && test.Fault.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Probe = () => false;
                test.Notify = delegate { throw new ObjectDisposedException("검증용 UI"); }; test.Start();
                check("오류 UI 통보 실패가 잠금을 막지 않음", test.Locked.WaitOne(1000));
            }
            using (var test = new Fixture())
            {
                test.KeepRunning = () => false; test.Start();
                check("본체 비상정지 시 보조 감시는 잠금 없이 종료", test.Join() && test.Locks == 0 && !test.Fault.WaitOne(0));
                check("보조 감시 종료가 본체 해제 신호를 위조하지 않음", !test.Stop.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Stop.Set(); test.PeerAlive = () => false; test.Start();
                check("이미 해제된 잠금에 지연된 감시가 개입하지 않음", test.Join() && test.Locks == 0);
            }
            using (var test = new Fixture())
            {
                test.Start();
                check("상대 생존 응답 만료 시 잠금 요청", test.Locked.WaitOne(1000) && test.Fault.WaitOne(0));
                Thread.Sleep(50);
                check("Windows 잠금 시작 실패 시 보호 유지 및 재시도", Volatile.Read(ref test.Locks) >= 2 && test.Fault.WaitOne(0) && !test.Stop.WaitOne(0));
            }
            using (var test = new Fixture())
            {
                test.Gate.WaitOne();
                try
                {
                    test.Probe = () => false; test.Start();
                    check("해제 동기화 검사 오류 재현", test.Fault.WaitOne(1000));
                    test.Stop.Set();
                }
                finally { test.Gate.ReleaseMutex(); }
                check("PIN 해제 직후 늦은 Windows 잠금 방지", test.Join() && test.Locks == 0);
            }
        }
    }
}
