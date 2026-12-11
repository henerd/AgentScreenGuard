using System.Collections.Generic;

namespace AgentScreenGuard
{
    enum KeyDisposition { Pass, Block, Pin }

    // No Win32 calls: the same physical/injected policy is used in both hook processes.
    sealed class InputKeyState
    {
        readonly HashSet<int> pressed = new HashSet<int>();
        internal readonly HashSet<int> HeldBeforeCover = new HashSet<int>();

        internal KeyDisposition Route(int key, int message, bool injected, bool faulted)
        {
            bool up = message == 0x0101 || message == 0x0105;
            bool down = message == 0x0100 || message == 0x0104;
            if (injected)
            {
                // Paengnyeon's fix: the initial snapshot also contains remotely held keys.
                if (up) HeldBeforeCover.Remove(key);
                return KeyDisposition.Pass;
            }
            if (HeldBeforeCover.Contains(key))
            {
                if (!up) return KeyDisposition.Block;
                HeldBeforeCover.Remove(key);
                return KeyDisposition.Pass;
            }
            if (down)
                return pressed.Add(key) && key != 13 && !faulted ? KeyDisposition.Pin : KeyDisposition.Block;
            if (up && pressed.Remove(key) && key == 13 && !faulted) return KeyDisposition.Pin;
            return KeyDisposition.Block;
        }
    }
}
