using System.Runtime.InteropServices;
using System.Text;

namespace DiskLens;

internal static unsafe class Native
{
    public const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    public const uint FILE_ATTRIBUTE_REPARSE_POINT = 0x400;
    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);

    // Pack=4: FILETIME is two DWORDs, so no 8-byte alignment padding inside the struct.
    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    public struct WIN32_FIND_DATAW
    {
        public uint dwFileAttributes;
        public long ftCreationTime;
        public long ftLastAccessTime;
        public long ftLastWriteTime;
        public uint nFileSizeHigh;
        public uint nFileSizeLow;
        public uint dwReserved0;
        public uint dwReserved1;
        public fixed char cFileName[260];
        public fixed char cAlternateFileName[14];
    }

    public const int FindExInfoBasic = 1;
    public const int FindExSearchNameMatch = 0;
    public const int FIND_FIRST_EX_LARGE_FETCH = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern IntPtr FindFirstFileExW(char* lpFileName, int fInfoLevelId, WIN32_FIND_DATAW* lpFindFileData,
        int fSearchOp, IntPtr lpSearchFilter, int dwAdditionalFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    public static extern int FindNextFileW(IntPtr hFindFile, WIN32_FIND_DATAW* lpFindFileData);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    public static extern int FindClose(IntPtr hFindFile);

    // ---- processes ----
    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int flags, char* buf, ref int size);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr h);

    public static string? ProcessImagePath(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            char* buf = stackalloc char[1024];
            int size = 1024;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) ? new string(buf, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }

    // ---- shell file type names ----
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SHFILEINFOW
    {
        public IntPtr hIcon; public int iIcon; public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SHGetFileInfoW(string path, uint attrs, ref SHFILEINFOW info, uint cb, uint flags);

    public static string TypeName(string ext)
    {
        const uint SHGFI_TYPENAME = 0x400, SHGFI_USEFILEATTRIBUTES = 0x10;
        var info = new SHFILEINFOW();
        SHGetFileInfoW(string.IsNullOrEmpty(ext) ? "file" : "x." + ext, 0x80, ref info, (uint)Marshal.SizeOf<SHFILEINFOW>(), SHGFI_TYPENAME | SHGFI_USEFILEATTRIBUTES);
        return info.szTypeName ?? "";
    }

    // ---- Restart Manager: which processes hold these files open ----
    [StructLayout(LayoutKind.Sequential)]
    struct RM_UNIQUE_PROCESS { public int dwProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME ProcessStartTime; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct RM_PROCESS_INFO
    {
        public RM_UNIQUE_PROCESS Process;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strAppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string strServiceShortName;
        public int ApplicationType; public uint AppStatus; public uint TSSessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool bRestartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmStartSession(out uint handle, int flags, StringBuilder key);
    [DllImport("rstrtmgr.dll")]
    static extern int RmEndSession(uint handle);
    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    static extern int RmRegisterResources(uint handle, uint nFiles, string[] files, uint nApps, IntPtr apps, uint nServices, string[]? services);
    [DllImport("rstrtmgr.dll")]
    static extern int RmGetList(uint handle, out uint needed, ref uint count, [In, Out] RM_PROCESS_INFO[]? info, ref uint rebootReasons);

    /// <summary>Returns "AppName (pid N)" for every process that has one of the files open.</summary>
    public static List<string> ProcessesLocking(IReadOnlyList<string> files)
    {
        var result = new List<string>();
        if (files.Count == 0) return result;
        if (RmStartSession(out uint h, 0, new StringBuilder(64)) != 0) return result;
        try
        {
            if (RmRegisterResources(h, (uint)files.Count, files.ToArray(), 0, IntPtr.Zero, 0, null) != 0) return result;
            uint count = 0, reasons = 0;
            int rc = RmGetList(h, out uint needed, ref count, null, ref reasons);
            if (rc == 234 /*ERROR_MORE_DATA*/ && needed > 0)
            {
                var info = new RM_PROCESS_INFO[needed];
                count = needed;
                if (RmGetList(h, out needed, ref count, info, ref reasons) == 0)
                    for (int i = 0; i < count; i++)
                        result.Add($"{info[i].strAppName} (pid {info[i].Process.dwProcessId})");
            }
        }
        finally { RmEndSession(h); }
        return result;
    }
}
