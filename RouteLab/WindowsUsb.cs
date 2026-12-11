using System.Globalization;
using System.Runtime.InteropServices;

namespace RouteLab;

internal static class WindowsUsb
{
    const uint Present = 0x100;
    const uint Enumerator = 1;
    const uint BufferSmall = 0x1a;
    const uint Continuous = 0x80000000;
    const uint DisplayRequired = 2;
    const uint SystemRequired = 1;
    const string ApplePrefix = @"USB\VID_05AC&PID_";

    // The mobile product-ID range is shared by iPhone and other Apple mobile devices.
    // The bridge checks the product type before opening a location session.
    public static bool? MobileDevicePresent()
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_ID_List_SizeW(out var size, "USB", Present | Enumerator) != 0) return null;
            var ids = new char[size];
            var result = CM_Get_Device_ID_ListW("USB", ids, size, Present | Enumerator);
            if (result == BufferSmall) continue;
            if (result != 0) return null;
            return new string(ids).Split('\0', StringSplitOptions.RemoveEmptyEntries).Any(IsAppleMobile);
        }
        return null;
    }

    static bool IsAppleMobile(string id) =>
        id.StartsWith(ApplePrefix, StringComparison.OrdinalIgnoreCase) && id.Length >= ApplePrefix.Length + 4 &&
        ushort.TryParse(id.AsSpan(ApplePrefix.Length, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var product) &&
        product is >= 0x1290 and <= 0x12af;

    public static bool KeepAwake(bool enabled) =>
        SetThreadExecutionState(enabled ? Continuous | DisplayRequired | SystemRequired : Continuous) != 0;

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("kernel32.dll")]
    static extern uint SetThreadExecutionState(uint state);
}
