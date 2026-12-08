using System.Runtime.InteropServices;

namespace WinLayoutKeeper;

/// <summary>
/// 연결된 화면이 노트북 내장 화면인지 외부 모니터인지 구분한다 (QueryDisplayConfig의 연결 방식 정보 사용).
/// </summary>
internal static class DisplayInfo
{
    private const uint QDC_ONLY_ACTIVE_PATHS = 2;

    // DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY 중 노트북 내장 패널에 해당하는 값
    private const uint TECH_INTERNAL = 0x80000000;
    private const uint TECH_DISPLAYPORT_EMBEDDED = 11; // eDP
    private const uint TECH_UDI_EMBEDDED = 13;
    private const uint TECH_LVDS = 6;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID { public uint Low; public int High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_SOURCE_INFO { public LUID adapterId; public uint id; public uint modeInfoIdx; public uint statusFlags; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RATIONAL { public uint Numerator; public uint Denominator; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public RATIONAL refreshRate;
        public uint scanLineOrdering;
        public int targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PATH_INFO { public PATH_SOURCE_INFO sourceInfo; public PATH_TARGET_INFO targetInfo; public uint flags; }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MODE_INFO { public uint infoType; }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPaths, out uint numModes);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(uint flags, ref uint numPaths, [Out] PATH_INFO[] paths,
        ref uint numModes, [Out] MODE_INFO[] modes, IntPtr topologyId);

    private static bool IsInternal(uint tech) =>
        tech == TECH_INTERNAL || tech == TECH_DISPLAYPORT_EMBEDDED || tech == TECH_UDI_EMBEDDED || tech == TECH_LVDS;

    /// <summary>
    /// 켜져 있는 화면 중 내장/외부 개수. 조회에 실패하면 null.
    /// </summary>
    public static (int internalCount, int externalCount)? GetCounts()
    {
        for (int attempt = 0; attempt < 3; attempt++) // 조회 사이에 구성이 바뀌면 다시 시도
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint np, out uint nm) != 0) return null;
            var paths = new PATH_INFO[np];
            var modes = new MODE_INFO[nm];
            int rc = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (rc == 122) continue; // ERROR_INSUFFICIENT_BUFFER
            if (rc != 0) return null;

            int inner = 0, outer = 0;
            for (int i = 0; i < np; i++)
            {
                if (IsInternal(paths[i].targetInfo.outputTechnology)) inner++;
                else outer++;
            }
            return (inner, outer);
        }
        return null;
    }

    /// <summary>
    /// 외부 모니터가 1대라도 켜져 있는지. 조회에 실패하면 예전 기준(화면 2개 이상)으로 판단한다.
    /// </summary>
    public static bool HasExternalMonitor(int screenCount)
    {
        var c = GetCounts();
        return c is { } v ? v.externalCount > 0 : screenCount >= 2;
    }
}
