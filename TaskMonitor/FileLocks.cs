using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace TaskMonitor;

internal sealed record FileLocker(int Pid, long CreateTime, string Name, string Service, string Kind);

// 파일을 잡고 있는 프로그램 찾기: Windows 재시작 관리자(Restart Manager)에게 물어본다. 외부 연결은 없다.
internal static class FileLocks
{
    private const int ErrorMoreData = 234;
    internal const int MaxFiles = 2000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct RmProcessInfo
    {
        public uint ProcessId;
        public System.Runtime.InteropServices.ComTypes.FILETIME StartTime;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string AppName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string ServiceName;
        public int AppType;
        public uint AppStatus;
        public uint SessionId;
        [MarshalAs(UnmanagedType.Bool)] public bool Restartable;
    }

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, StringBuilder key);

    [DllImport("rstrtmgr.dll", CharSet = CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] fileNames, uint apps, IntPtr appInfo, uint services, string[]? serviceNames);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, [In, Out] RmProcessInfo[]? info, out uint reasons);

    [DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);

    public static List<FileLocker> Find(IReadOnlyList<string> paths)
    {
        var result = new List<FileLocker>();
        if (paths.Count == 0)
        {
            return result;
        }

        int rc = RmStartSession(out uint session, 0, new StringBuilder(33));
        if (rc != 0)
        {
            throw new Win32Exception(rc);
        }

        try
        {
            rc = RmRegisterResources(session, (uint)paths.Count, paths.ToArray(), 0, IntPtr.Zero, 0, null);
            if (rc != 0)
            {
                throw new Win32Exception(rc);
            }

            // 목록이 그사이 늘 수 있어 ERROR_MORE_DATA면 필요한 크기로 다시 부른다.
            uint needed = 0, count = 0;
            RmProcessInfo[]? info = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                rc = RmGetList(session, out needed, ref count, info, out _);
                if (rc != ErrorMoreData)
                {
                    break;
                }

                count = needed;
                info = new RmProcessInfo[needed];
            }

            if (rc != 0)
            {
                throw new Win32Exception(rc);
            }

            for (int i = 0; i < count && info is not null; i++)
            {
                var p = info[i];
                long created = ((long)(uint)p.StartTime.dwHighDateTime << 32) | (uint)p.StartTime.dwLowDateTime;
                result.Add(new FileLocker((int)p.ProcessId, created, p.AppName, p.ServiceName, KindName(p.AppType)));
            }
        }
        finally
        {
            RmEndSession(session);
        }

        return result;
    }

    // 폴더 안의 파일을 최대 MaxFiles개까지 모은다. 넘으면 capped가 true.
    public static List<string> FilesIn(string folder, out bool capped)
    {
        var files = new List<string>();
        capped = false;
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (string file in Directory.EnumerateFiles(folder, "*", options))
        {
            if (files.Count >= MaxFiles)
            {
                capped = true;
                break;
            }

            files.Add(file);
        }

        return files;
    }

    private static string KindName(int type) => type switch
    {
        1 => "창 프로그램",
        2 => "창 프로그램(하위)",
        3 => "서비스",
        4 => "탐색기",
        5 => "콘솔",
        1000 => "기타",
        _ => "알 수 없음",
    };
}
