using System.Diagnostics;

namespace TaskMonitor;

// 프로그램(실행 파일 경로)별 인터넷 차단. Windows 방화벽에 들어오기·나가기 차단 규칙 두 개를 같은 이름으로 만든다.
// 규칙은 "TaskMonitor" 그룹이라 Windows Defender 방화벽 고급 설정에서도 보이고 지울 수 있다.
internal static class InternetBlock
{
    private const string Group = "TaskMonitor";
    private const string Prefix = "TaskMonitor Block: ";

    private const string OutSuffix = " (out)";
    private const string InSuffix = " (in)";

    public static string RuleName(string path) => Prefix + path;

    // 읽기는 관리자 권한이 필요 없다. 방화벽 서비스에 닿지 못하면 차단 안 됨으로 본다.
    public static bool IsBlocked(string path)
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            return policy.Rules.Item(RuleName(path) + OutSuffix) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // 제거할 때 쓴다: 그룹에 규칙이 하나라도 있으면 true. 없으면 UAC를 한 번 덜 띄운다.
    public static bool AnyRules()
    {
        try
        {
            dynamic policy = Activator.CreateInstance(Type.GetTypeFromProgID("HNetCfg.FwPolicy2", true)!)!;
            foreach (dynamic rule in policy.Rules)
            {
                if ((string?)rule.Grouping == Group)
                {
                    return true;
                }
            }
        }
        catch (Exception)
        {
        }

        return false;
    }

    public static Task<bool?> RemoveAllAsync() =>
        Elevated.RunPowerShellAsync($"try {{ Remove-NetFirewallRule -Group '{Group}' -ErrorAction Stop }} catch {{ exit 1 }}");

    // 관리자 승인을 받아 규칙을 만들거나 지운다. 만들 때는 같은 이름의 옛 규칙을 먼저 지워 중복을 막는다.
    // 돌려주는 값: 성공 true, 실패 false, UAC 취소 null.
    public static Task<bool?> SetAsync(string path, bool block)
    {
        string name = Quote(RuleName(path));
        string script = "$ErrorActionPreference = 'Stop'; try { "
            + $"Remove-NetFirewallRule -DisplayName {name} -ErrorAction SilentlyContinue; "
            + (block
                ? $"New-NetFirewallRule -Name {Quote(RuleName(path) + OutSuffix)} -DisplayName {name} -Group '{Group}' -Direction Outbound -Program {Quote(path)} -Action Block | Out-Null; "
                  + $"New-NetFirewallRule -Name {Quote(RuleName(path) + InSuffix)} -DisplayName {name} -Group '{Group}' -Direction Inbound -Program {Quote(path)} -Action Block | Out-Null; "
                : "")
            + "} catch { exit 1 }";
        return Elevated.RunPowerShellAsync(script);
    }

    // PowerShell 작은따옴표 문자열: 안의 작은따옴표는 두 번 쓴다.
    internal static string Quote(string text) => "'" + text.Replace("'", "''") + "'";
}

internal static class Elevated
{
    // UAC 승인 창을 띄워 PowerShell 스크립트를 관리자 권한으로 숨겨 실행한다. 스크립트는 인코딩해 넘겨 따옴표가 깨지지 않게 한다.
    // 돌려주는 값: 종료 코드 0이면 true, 아니면 false, 사용자가 UAC를 취소하면 null.
    public static async Task<bool?> RunPowerShellAsync(string script)
    {
        var start = new ProcessStartInfo("powershell.exe",
            "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)))
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        try
        {
            using var process = Process.Start(start);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            return null;
        }
    }
}
