using System.ComponentModel;

namespace TaskMonitor;

// 프로그램(실행 파일 이름)별 자동 규칙. null인 항목은 건드리지 않는다. settings.json에 저장한다.
internal sealed record AutoRule(string Name, PriorityLevel? Priority = null, bool? Efficiency = null)
{
    public string Describe()
    {
        var parts = new List<string>();
        if (Efficiency is { } eco)
        {
            parts.Add(Strings.Localize(eco ? "효율 모드 켜기" : "효율 모드 끄기"));
        }

        if (Priority is { } level)
        {
            parts.Add(Strings.Fmt("우선 순위 {0}", Strings.Localize(ProcessActions.PriorityName(level))));
        }

        return string.Join(", ", parts);
    }
}

// 규칙에 맞는 프로세스가 새로 보이면 한 번 적용한다. 같은 프로세스(PID와 생성 시각)에는 다시 걸지 않는다.
// 작업 스레드에서만 Apply를 부르고, 규칙 교체만 화면 스레드에서 한다.
internal sealed class AutoRuleApplier
{
    private volatile IReadOnlyDictionary<string, AutoRule> _rules = new Dictionary<string, AutoRule>();
    private readonly Dictionary<ProcessKey, AutoRule> _applied = new();

    // 프로세스마다 마지막으로 건 규칙을 기억해서, 규칙이 바뀐 프로세스에만 다시 건다.
    public void SetRules(IEnumerable<AutoRule> rules)
    {
        _rules = rules.GroupBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.OrdinalIgnoreCase);
    }

    public IReadOnlyList<ActivityEvent> Apply(DateTime now, IReadOnlyList<ProcessUsage> processes)
    {
        var events = new List<ActivityEvent>();
        var rules = _rules;
        if (rules.Count == 0)
        {
            _applied.Clear();
            return events;
        }

        foreach (var p in processes)
        {
            if (!rules.TryGetValue(p.Name, out var rule) || (_applied.TryGetValue(p.Key, out var done) && done == rule))
            {
                continue;
            }

            _applied[p.Key] = rule;

            try
            {
                // 효율 모드는 우선 순위를 바꾸므로 먼저 걸고, 우선 순위를 나중에 건다.
                if (rule.Efficiency is { } eco)
                {
                    ProcessActions.SetEfficiencyMode(p.Key, eco);
                }

                if (rule.Priority is { } level)
                {
                    ProcessActions.SetPriority(p.Key, level);
                }

                events.Add(new ActivityEvent(now, ActivityLog.Rule, p.Name, Strings.Fmt("{0} (PID {1})", rule.Describe(), p.Pid), p.Pid));
            }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                events.Add(new ActivityEvent(now, ActivityLog.Rule, p.Name, Strings.Fmt("적용 실패 (PID {0}): {1}", p.Pid, ex.Message), p.Pid));
            }
        }

        // 끝났거나 규칙이 없어진 프로세스는 잊는다(나중에 같은 규칙이 다시 생기면 새로 건다).
        var live = processes.Where(p => rules.ContainsKey(p.Name)).Select(p => p.Key).ToHashSet();
        foreach (var key in _applied.Keys.Where(k => !live.Contains(k)).ToList())
        {
            _applied.Remove(key);
        }

        return events;
    }
}
