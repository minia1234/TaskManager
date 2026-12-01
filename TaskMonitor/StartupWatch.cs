using System.Text.Json;

namespace TaskMonitor;

// 새 시작 프로그램 감시(지속성 점검): 알려진 항목 목록을 파일에 두고, 목록에 없는 항목이 생기면 경고로 남긴다.
// 첫 실행(파일 없음)은 현재 목록을 기준점으로만 저장한다.
internal sealed class StartupWatch
{
    private static readonly string FilePath = Path.Combine(RecordFolder.Path, "startup-known.json");
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(60);

    private HashSet<string>? _known;
    private bool _loaded;
    private bool _dirty; // 목록 파일 쓰기에 실패했으면 다음 점검에서 다시 쓴다

    internal static string KeyOf(StartupRow r) =>
        (r.TaskPath is not null ? "T|" + r.TaskPath : "R|" + r.Hive) + "|" + r.Name + "|" + r.Command;

    // known이 null이면 첫 실행이라 새 항목이 없다. 작업 스케줄러 열거는 일부만 읽힐 수 있어서 알려진 작업 항목은 지우지 않는다.
    internal static (List<StartupRow> New, HashSet<string> Known) Diff(HashSet<string>? known, IReadOnlyList<StartupRow> current)
    {
        var keys = current.Select(KeyOf).ToHashSet();
        if (known is null)
        {
            return (new(), keys);
        }

        var added = current.Where(r => !known.Contains(KeyOf(r))).ToList();
        keys.UnionWith(known.Where(k => k.StartsWith("T|", StringComparison.Ordinal)));

        return (added, keys);
    }

    // 작업 스레드가 아닌 별도 작업에서 부른다(작업 스케줄러 열거가 느릴 수 있다).
    public IReadOnlyList<ActivityEvent> Check(DateTime now, IReadOnlySet<string> excluded)
    {
        Load();
        var current = StartupItems.Enumerate();
        var (added, known) = Diff(_known, current);
        bool first = _known is null;
        if (first || _dirty || added.Count > 0 || !known.SetEquals(_known!))
        {
            // 메모리 목록을 먼저 갱신하고, 쓰기 실패는 알림을 막지 않게 삼킨 뒤 다음 점검에서 다시 쓴다.
            _known = known;
            try
            {
                SafeFile.WriteAllText(FilePath, JsonSerializer.Serialize(known.Order().ToList(), RecordJson.Options));
                _dirty = false;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _dirty = true;
            }
        }

        return added.Where(r => !excluded.Contains(r.Name))
            .Select(r => new ActivityEvent(now, ActivityLog.Alert, Strings.Localize("새 시작 프로그램"),
                Strings.Fmt("새 시작 프로그램: {0} ({1})", r.Name, r.Command), 0)).ToList();
    }

    private void Load()
    {
        if (_loaded)
        {
            return;
        }

        if (File.Exists(FilePath))
        {
            try
            {
                _known = JsonSerializer.Deserialize<List<string>>(File.ReadAllText(FilePath))?.ToHashSet();
            }
            catch (JsonException)
            {
                SafeFile.SetAside(FilePath);
            }
        }

        // 읽기 오류(IOException)는 위에서 그대로 올라가 _loaded가 false로 남으므로 다음 점검에서 다시 읽는다.
        _loaded = true;
    }
}
