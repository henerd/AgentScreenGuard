using System;

namespace AgentScreenGuard
{
    static class InputProbe
    {
        // Keep the entire tag in the low DWORD so 32-bit transports can preserve it.
        // This is an internal health marker, never an authentication token or PIN.
        internal static UIntPtr CreateMarker()
        { return new UIntPtr(0x53470000U | ((uint)Guid.NewGuid().GetHashCode() & 0xFFFFU)); }

        internal static bool Recognized(ulong value)
        { return ((uint)value & 0xFFFF0000U) == 0x53470000U; }

        internal static bool Matches(ulong value, UIntPtr expected)
        { return Recognized(value) && (uint)value == (uint)expected.ToUInt64(); }

        internal const uint WheelFlag = 0x0800;
        internal const uint WheelDelta = 120;
    }
}
