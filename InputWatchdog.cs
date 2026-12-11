using System;
using System.Diagnostics;
using System.Threading;

namespace AgentScreenGuard
{
    // The monitor's failure policy has no desktop APIs, so faults can be tested without sending input.
    sealed class InputWatchdog
    {
        readonly EventWaitHandle stop, fault, peerPulse, ownPulse;
        readonly Mutex gate;
        readonly Func<bool> keepRunning, peerAlive, probe, uiResponsive, lockWindows;
        readonly Action notifyFault;
        readonly int cadence, peerTimeout, retry;

        internal InputWatchdog(EventWaitHandle stop, EventWaitHandle fault, EventWaitHandle peerPulse, EventWaitHandle ownPulse,
            Mutex gate, Func<bool> keepRunning, Func<bool> peerAlive, Func<bool> probe, Func<bool> uiResponsive,
            Func<bool> lockWindows, Action notifyFault, int cadence = 80, int peerTimeout = 3000, int retry = 700)
        {
            this.stop = stop; this.fault = fault; this.peerPulse = peerPulse; this.ownPulse = ownPulse; this.gate = gate;
            this.keepRunning = keepRunning; this.peerAlive = peerAlive; this.probe = probe; this.uiResponsive = uiResponsive;
            this.lockWindows = lockWindows; this.notifyFault = notifyFault;
            this.cadence = cadence; this.peerTimeout = peerTimeout; this.retry = retry;
        }

        internal void Run()
        {
            var lastPeer = Stopwatch.StartNew();
            while (!stop.WaitOne(cadence))
            {
                try
                {
                    if (!keepRunning()) return; // The main process's deliberate/emergency exit releases the companion.
                    if (peerPulse.WaitOne(0)) lastPeer.Restart();
                    if (!peerAlive() || lastPeer.ElapsedMilliseconds > peerTimeout) fault.Set();
                    if (!fault.WaitOne(0) && !probe() && !stop.WaitOne(0)) fault.Set();
                    if (!fault.WaitOne(0) && !uiResponsive() && !stop.WaitOne(0)) fault.Set();
                }
                catch (Exception) { if (!stop.WaitOne(0)) fault.Set(); }
                if (stop.WaitOne(0)) return;
                if (!fault.WaitOne(0)) { ownPulse.Set(); continue; }
                try { notifyFault(); } catch (Exception) { /* A hung/disposed UI cannot prevent the lock attempt. */ }
                bool held = false;
                try
                {
                    try { held = gate.WaitOne(500); } catch (AbandonedMutexException) { held = true; }
                    // Serialize with normal PIN release: never lock after the owner signals stop.
                    if (held && !stop.WaitOne(0) && keepRunning()) lockWindows();
                }
                catch (Exception) { /* Retry; keep the fault and surviving input barriers latched. */ }
                finally { if (held) gate.ReleaseMutex(); }
                if (stop.WaitOne(retry)) return;
            }
        }
    }
}
