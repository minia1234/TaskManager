using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace TaskMonitor;

internal enum PriorityLevel
{
    Realtime,
    High,
    AboveNormal,
    Normal,
    BelowNormal,
    Idle,
}

// 프로세스 식별자: PID와 생성 시각. PID는 끝난 뒤 다른 프로그램이 다시 쓸 수 있어서 둘을 함께 본다.
internal readonly record struct ProcessKey(int Pid, long CreateTime);

// 프로세스 대상 작업. 실패하면 Win32Exception 또는 InvalidOperationException을 던진다.
internal static class ProcessActions
{
    // 효율 모드를 켜기 전 우선 순위. 끌 때 이 값으로 되돌린다(프로그램을 다시 시작하면 기억이 없어서 보통으로 돌아간다).
    private static readonly Dictionary<ProcessKey, uint> SavedPriority = new();

    internal static string PriorityName(PriorityLevel level) => level switch
    {
        PriorityLevel.Realtime => "실시간",
        PriorityLevel.High => "높음",
        PriorityLevel.AboveNormal => "높은 우선 순위 이상",
        PriorityLevel.Normal => "보통",
        PriorityLevel.BelowNormal => "보통 이하",
        _ => "낮음",
    };

    private static uint PriorityClass(PriorityLevel level) => level switch
    {
        PriorityLevel.Realtime => Win32.PriorityRealtime,
        PriorityLevel.High => Win32.PriorityHigh,
        PriorityLevel.AboveNormal => Win32.PriorityAboveNormal,
        PriorityLevel.Normal => Win32.PriorityNormal,
        PriorityLevel.BelowNormal => Win32.PriorityBelowNormal,
        _ => Win32.PriorityIdle,
    };

    // 지금 PID의 식별자(생성 시각 포함). 자체 검증에서 기록과 맞는지 확인할 때 쓴다.
    internal static ProcessKey KeyOf(int pid)
    {
        IntPtr handle = OpenOrThrow(pid, Win32.ProcessQueryLimitedInformation);
        try
        {
            if (!Win32.GetProcessTimes(handle, out long created, out _, out _, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return new ProcessKey(pid, created);
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    // 끝내기: 핸들을 연 뒤 생성 시각을 확인하고, 같은 핸들로 끝낸다. 이미 끝나서 PID가 다른 프로그램으로 바뀌었으면 건드리지 않는다.
    internal static void EndTask(ProcessKey key)
    {
        if (key.Pid == Environment.ProcessId)
        {
            throw new InvalidOperationException("Task Monitor 자신은 끝낼 수 없습니다.");
        }

        IntPtr handle = OpenVerified(key, Win32.ProcessTerminate);
        try
        {
            if (!Win32.TerminateProcess(handle, 1))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    // 명령줄을 실행 파일과 인수로 나눈다(CommandLineToArgvW 규칙: 첫 토큰만 따옴표를 벗기고 나머지 인수는 원문 그대로 둔다).
    internal static (string File, string Args) SplitCommandLine(string commandLine)
    {
        string s = commandLine.TrimStart();
        if (s.Length == 0)
        {
            return ("", "");
        }

        int end;
        string file;
        if (s[0] == '"')
        {
            end = s.IndexOf('"', 1);
            if (end < 0)
            {
                end = s.Length;
            }

            file = s[1..end];
            end = Math.Min(end + 1, s.Length);
        }
        else
        {
            end = s.IndexOfAny([' ', (char)9]);
            if (end < 0)
            {
                end = s.Length;
            }

            file = s[..end];
        }

        return (file, s[end..].TrimStart());
    }

    // 다시 시작: 경로와 명령줄을 끝내기 전에 읽어 두고, 끝내고, 종료를 기다린 뒤 같은 명령줄로 다시 실행한다.
    internal static void Restart(ProcessKey key)
    {
        if (key.Pid == Environment.ProcessId)
        {
            throw new InvalidOperationException("Task Monitor 자신은 다시 시작할 수 없습니다.");
        }

        string path, commandLine;
        IntPtr query = OpenVerified(key, Win32.ProcessQueryLimitedInformation);
        try
        {
            // 세션 0(서비스·시스템)은 끝내면 서비스가 멈추고 단독 복사본은 SCM 밖에서 뜬다.
            if (!Win32.ProcessIdToSessionId((uint)key.Pid, out uint session) || session == 0)
            {
                throw new InvalidOperationException("서비스나 시스템 프로세스는 다시 시작할 수 없습니다. 서비스는 서비스 탭에서 다시 시작하세요.");
            }

            // 상승한 Task Monitor가 일반 권한 프로세스를 띄우면 관리자 권한을 물려받는다.
            if (MainForm.IsElevated() && !Win32.QueryElevated(query))
            {
                throw new InvalidOperationException("관리자 권한으로 실행 중이라 일반 권한 프로세스를 다시 시작하면 관리자 권한으로 뜹니다. 직접 다시 실행하세요.");
            }

            path = Win32.QueryFullImagePath(query);
            commandLine = Win32.QueryCommandLine(query);
        }
        finally
        {
            Win32.CloseHandle(query);
        }

        if (path.Length == 0)
        {
            throw new InvalidOperationException("실행 파일 경로를 알 수 없어 다시 시작할 수 없습니다.");
        }

        EndTask(key);
        // 끝난 뒤에는 같은 PID라도 생성 시각이 달라서 OpenVerified가 실패한다. 실패하면 이미 끝난 것으로 본다.
        for (int i = 0; i < 50; i++)
        {
            try
            {
                Win32.CloseHandle(OpenVerified(key, Win32.ProcessQueryLimitedInformation));
            }
            catch
            {
                break;
            }

            Thread.Sleep(100);
        }

        // 실행 파일은 이미지 경로를 쓰고(상대 경로 명령줄 방지), 인수만 원문에서 가져온다.
        var info = new ProcessStartInfo(path, SplitCommandLine(commandLine).Args)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(path) ?? "",
        };
        Process.Start(info)?.Dispose();
    }

    // 일시 중단과 다시 시작: 모든 스레드를 멈추거나 풀어 준다. 끝내기처럼 생성 시각을 먼저 확인한다.
    internal static void Suspend(ProcessKey key, bool suspend)
    {
        if (key.Pid == Environment.ProcessId)
        {
            throw new InvalidOperationException("Task Monitor 자신은 일시 중단할 수 없습니다.");
        }

        IntPtr handle = OpenVerified(key, Win32.ProcessSuspendResume);
        try
        {
            int status = suspend ? Win32.NtSuspendProcess(handle) : Win32.NtResumeProcess(handle);
            if (status < 0)
            {
                throw new Win32Exception(Win32.RtlNtStatusToDosError(status));
            }
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    // 절전을 막는 요청(화면 켜 두기, 절전 막기 등). Windows의 powercfg /requests 결과를 그대로 보여 준다(관리자 권한 필요).
    // 콘솔 프로그램 출력은 OEM 코드 페이지(한국어 Windows는 949)로 나온다.
    internal static string PowerRequests()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        var info = new ProcessStartInfo("powercfg.exe", "/requests")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.GetEncoding((int)Win32.GetOEMCP()),
            StandardErrorEncoding = System.Text.Encoding.GetEncoding((int)Win32.GetOEMCP()),
        };
        using var process = Process.Start(info)!;
        var error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit(10000);
        return (output + error.Result).Trim();
    }

    // VirusTotal은 같은 파일(SHA-256)을 누가 이미 검사했으면 결과 페이지를 보여 준다. 파일은 올리지 않고 해시만 주소에 넣는다.
    internal static void OpenVirusTotal(string path)
    {
        string hash;
        using (var stream = File.OpenRead(path))
        {
            hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)).ToLowerInvariant();
        }

        Process.Start(new ProcessStartInfo($"https://www.virustotal.com/gui/file/{hash}") { UseShellExecute = true });
    }

    // 자식 프로세스를 먼저 끝내고 대상을 끝낸다. 자식은 같은 PID의 부모보다 나중에 만들어진 것만 자식으로 본다(PID 재사용 방지).
    // 실패한 개수를 돌려준다.
    internal static int EndTree(ProcessUsage root, IReadOnlyList<ProcessUsage> all)
    {
        var children = all.ToLookup(p => p.ParentPid);
        var visited = new HashSet<int>();
        int failures = 0;

        void Kill(ProcessUsage target)
        {
            if (target.Pid == Environment.ProcessId || !visited.Add(target.Pid))
            {
                return;
            }

            foreach (var child in children[target.Pid].Where(c => c.CreateTime >= target.CreateTime))
            {
                Kill(child);
            }

            try
            {
                EndTask(target.Key);
            }
            catch (Exception)
            {
                failures++;
            }
        }

        Kill(root);
        return failures;
    }

    internal static PriorityLevel GetPriority(int pid)
    {
        IntPtr handle = OpenOrThrow(pid, Win32.ProcessQueryLimitedInformation);
        try
        {
            uint cls = Win32.GetPriorityClass(handle);
            return cls switch
            {
                Win32.PriorityRealtime => PriorityLevel.Realtime,
                Win32.PriorityHigh => PriorityLevel.High,
                Win32.PriorityAboveNormal => PriorityLevel.AboveNormal,
                Win32.PriorityBelowNormal => PriorityLevel.BelowNormal,
                Win32.PriorityIdle => PriorityLevel.Idle,
                _ => PriorityLevel.Normal,
            };
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    internal static void SetPriority(ProcessKey key, PriorityLevel level)
    {
        IntPtr handle = OpenVerified(key, Win32.ProcessSetInformation);
        try
        {
            if (!Win32.SetPriorityClass(handle, PriorityClass(level)))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    internal static ulong GetAffinity(int pid)
    {
        IntPtr handle = OpenOrThrow(pid, Win32.ProcessQueryInformation | Win32.ProcessQueryLimitedInformation);
        try
        {
            if (!Win32.GetProcessAffinityMask(handle, out UIntPtr processMask, out _))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            return processMask.ToUInt64();
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    internal static void SetAffinity(ProcessKey key, ulong mask)
    {
        IntPtr handle = OpenVerified(key, Win32.ProcessSetInformation | Win32.ProcessQueryInformation);
        try
        {
            if (!Win32.SetProcessAffinityMask(handle, new UIntPtr(mask)))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    internal static bool IsEfficiencyMode(int pid)
    {
        IntPtr handle = Win32.OpenProcess(Win32.ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            return Win32.IsPowerThrottled(handle);
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    // 효율 모드: 켜면 원래 우선 순위를 기억하고 낮음으로 바꾼 뒤 절전 스로틀링을 켠다.
    // 끄면 기억해 둔 우선 순위로 되돌리고(기억이 없으면 보통) 스로틀링을 푼다.
    // 순서가 중요하다: 우선 순위를 나중에 바꾸면 스로틀링 상태가 초기화되므로, 우선 순위를 먼저 바꾸고 스로틀링을 맞춘다.
    internal static void SetEfficiencyMode(ProcessKey key, bool on)
    {
        IntPtr handle = OpenVerified(key, Win32.ProcessSetInformation);
        try
        {
            uint priority;
            lock (SavedPriority)
            {
                if (on)
                {
                    uint current = Win32.GetPriorityClass(handle);
                    SavedPriority.TryAdd(key, current == 0 ? Win32.PriorityNormal : current);
                    priority = Win32.PriorityIdle;
                }
                else
                {
                    priority = SavedPriority.Remove(key, out uint saved) ? saved : Win32.PriorityNormal;
                }
            }

            if (!Win32.SetPriorityClass(handle, priority))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error());
            }

            Win32.SetPowerThrottling(handle, on);
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    // 전체 메모리 덤프(.dmp)를 임시 폴더에 쓰고 경로를 돌려준다.
    internal static string WriteDump(ProcessKey key, string name)
    {
        string dir = Path.Combine(Path.GetTempPath(), "TaskMonitorDumps");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(name)}.{key.Pid}.dmp");

        IntPtr handle = OpenVerified(key, Win32.ProcessDumpAccess);
        try
        {
            bool ok;
            int error;
            using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                ok = Win32.MiniDumpWriteDump(handle, (uint)key.Pid, file.SafeFileHandle.DangerousGetHandle(),
                    Win32.MiniDumpWithFullMemory, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                error = Marshal.GetLastWin32Error();
            }

            if (!ok)
            {
                File.Delete(path);
                throw new Win32Exception(error);
            }

            return path;
        }
        finally
        {
            Win32.CloseHandle(handle);
        }
    }

    internal static void OpenFileLocation(string path)
    {
        if (path.Length == 0)
        {
            throw new InvalidOperationException("파일 경로를 알 수 없습니다.");
        }

        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
    }

    internal static void ShowProperties(string path)
    {
        if (path.Length == 0)
        {
            throw new InvalidOperationException("파일 경로를 알 수 없습니다.");
        }

        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, Verb = "properties" });
    }

    internal static void SearchOnline(string text)
    {
        Process.Start(new ProcessStartInfo($"https://www.bing.com/search?q={Uri.EscapeDataString(text)}") { UseShellExecute = true });
    }

    // 보이는 창이 있으면 앞으로 가져온다. 창이 없으면 false.
    internal static bool SwitchTo(int pid)
    {
        IntPtr hwnd = Win32.FindVisibleWindow(pid);
        return hwnd != IntPtr.Zero && Win32.ActivateWindow(hwnd);
    }

    internal static void RunNewTask(string command, bool asAdmin)
    {
        var info = new ProcessStartInfo(command) { UseShellExecute = true };
        if (asAdmin)
        {
            info.Verb = "runas";
        }

        Process.Start(info);
    }

    private static IntPtr OpenOrThrow(int pid, uint access)
    {
        IntPtr handle = Win32.OpenProcess(access, false, pid);
        if (handle == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        return handle;
    }

    // 쓰기 작업용 핸들: 열린 핸들의 생성 시각이 기록과 다르면(PID가 다른 프로그램으로 바뀜) 실패시킨다.
    // 핸들은 한 프로세스 객체에만 묶이므로, 확인한 뒤에 PID가 바뀌어도 원래 프로세스에만 작업이 간다.
    private static IntPtr OpenVerified(ProcessKey key, uint access)
    {
        IntPtr handle = OpenOrThrow(key.Pid, access | Win32.ProcessQueryLimitedInformation);
        if (!Win32.GetProcessTimes(handle, out long created, out _, out _, out _) || created != key.CreateTime)
        {
            Win32.CloseHandle(handle);
            throw new InvalidOperationException("이미 끝났거나 다른 프로세스로 바뀌었습니다.");
        }

        return handle;
    }
}
