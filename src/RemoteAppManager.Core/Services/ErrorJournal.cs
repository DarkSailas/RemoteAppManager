using RemoteAppManager.Core.Helpers;
using RemoteAppManager.Core.Models;

namespace RemoteAppManager.Core.Services;

/// <summary>
/// Current and recent data-source problems for the «Журнал ошибок» dialog. One entry per source and target:
/// a repeated failure updates it instead of adding lines, a success marks it as resolved.
/// </summary>
public sealed class ErrorJournal
{
    private const int MaxEntries = 100;
    private static readonly TimeSpan ResolvedKeep = TimeSpan.FromHours(24);

    private readonly object _lock = new();
    private readonly Dictionary<string, ErrorJournalEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;

    public ErrorJournal(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    public void Report(string area, string target, string message)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        string key = area + "|" + target;
        lock (_lock)
        {
            _entries[key] = _entries.TryGetValue(key, out var prev) && prev.ResolvedUtc == null
                ? prev with { Message = message, Hint = ErrorHints.For(area, message), LastUtc = now, Count = prev.Count + 1 }
                : new ErrorJournalEntry(area, target, message, ErrorHints.For(area, message), now, now, 1, null);
            Trim(now);
        }
    }

    internal bool TryReportHostQueryFailure(string area, string host, Exception error, string prefix = "")
    {
        if (error is HostQuerySkippedException or HostQueryCooldownException) return false;

        Report(area, host, prefix + ErrorHints.Describe(error));
        return true;
    }

    public void Resolve(string area, string target)
    {
        string key = area + "|" + target;
        lock (_lock)
        {
            if (_entries.TryGetValue(key, out var prev) && prev.ResolvedUtc == null)
            {
                _entries[key] = prev with { ResolvedUtc = _time.GetUtcNow().UtcDateTime };
            }
        }
    }

    /// <summary>Marks every open entry of the area whose target is not in <paramref name="failing"/> as resolved.</summary>
    public void ResolveAllExcept(string area, IReadOnlySet<string> failing)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            foreach (var (key, entry) in _entries.ToList())
            {
                if (entry.ResolvedUtc == null && entry.Area == area && !failing.Contains(entry.Target))
                {
                    _entries[key] = entry with { ResolvedUtc = now };
                }
            }
        }
    }

    public int ActiveCount
    {
        get
        {
            lock (_lock) return _entries.Values.Count(e => e.ResolvedUtc == null);
        }
    }

    public IReadOnlyList<ErrorJournalEntry> Snapshot()
    {
        var now = _time.GetUtcNow().UtcDateTime;
        lock (_lock)
        {
            Trim(now);
            return _entries.Values
                .OrderBy(e => e.ResolvedUtc != null)
                .ThenByDescending(e => e.LastUtc)
                .ToList();
        }
    }

    private void Trim(DateTime now)
    {
        foreach (var (key, entry) in _entries.ToList())
        {
            if (entry.ResolvedUtc is { } resolved && now - resolved > ResolvedKeep) _entries.Remove(key);
        }

        if (_entries.Count <= MaxEntries) return;
        foreach (var entry in _entries.OrderBy(e => e.Value.ResolvedUtc == null).ThenBy(e => e.Value.LastUtc).Take(_entries.Count - MaxEntries).ToList())
        {
            _entries.Remove(entry.Key);
        }
    }
}

/// <summary>What to do about a known error text. Matching is by fragments of Windows and RemoteDesktop messages.</summary>
public static class ErrorHints
{
    public const string AreaBroker = "Брокер";
    public const string AreaBrokerSessions = "Сеансы брокера";
    public const string AreaHost = "Сервер фермы";
    public const string AreaProcess = "Процессы 1С";

    internal static string Describe(Exception ex) => ex is System.ComponentModel.Win32Exception native
        ? $"{native.Message} (Win32 {native.NativeErrorCode}: {new System.ComponentModel.Win32Exception(native.NativeErrorCode).Message})"
        : ex.Message;

    public static string For(string area, string message)
    {
        string m = message.ToLowerInvariant();

        if (m.Contains("не развернуты службы удаленных рабочих столов") || m.Contains("не развернуты службы удалённых рабочих столов") ||
            m.Contains("deployment does not exist"))
        {
            return "Модуль RemoteDesktop на брокере не видит развертывание. При высокой доступности брокера (HA) так бывает, " +
                   "когда скрипт запущен без пароля и не может открыть базу брокера на SQL, или когда у учётной записи нет прав администратора. " +
                   "Служба запускает скрипт задачей планировщика с паролем служебной учётной записи; если в тексте есть «запуск через WMI», " +
                   "планировщик на брокере недоступен: разрешите на брокере правило брандмауэра «Удалённое управление назначенными задачами». " +
                   "Если ошибка осталась: служебная учётная запись должна быть в локальной группе «Администраторы» на обоих брокерах " +
                   "и иметь право «Вход в качестве пакетного задания»; в тексте ошибки указано, от чьего имени и с какими правами работал скрипт.";
        }

        if (m.Contains("не активный сервер управления"))
        {
            return "Запрос ушёл на резервный брокер, служба сама перешла на активный. Если ошибка повторяется, проверьте, что имя HA-брокера в настройках указывает на оба брокера.";
        }

        if (m.Contains("новый запрос не запущен"))
            return "Опрос отложен. В сообщении указаны выполняющиеся запросы. При повторении проверьте их тайм-ауты в журнале службы.";

        if (m.Contains("не завершился за") || m.Contains("timed out") || m.Contains("timeout") || m.Contains("тайм"))
        {
            return area == AreaBroker
                ? "Брокер не успел ответить. Повторите обновление через пару минут; если повторяется, проверьте на брокере службу «Remote Desktop Management» и загрузку сервера."
                : "Сервер не ответил вовремя: он перегружен, перезагружается или недоступен по сети.";
        }

        if (m.Contains("1326") || m.Contains("неверное имя пользователя или пароль") || m.Contains("user name or password is incorrect") || m.Contains("logon failure"))
        {
            return "Неверный логин или пароль служебной учётной записи в appsettings.json, либо учётная запись заблокирована в AD.";
        }

        if (area == AreaBrokerSessions)
            return "Проверьте выполнение Get-RDUserSession на активном брокере под служебной учётной записью.";

        if (area == AreaProcess)
        {
            return "Проверьте доступ служебной учётной записи к WMI root\\cimv2 и чтению Win32_Process.CommandLine на этом сервере.";
        }

        if (area == AreaHost && m.Contains("win32 5:"))
        {
            return "Сервер ответил, но запретил чтение WTS. Проверьте право Query Information для служебной учётной записи на этом RDSH.";
        }

        if (m.Contains("отказано в доступе") || m.Contains("access is denied") || m.Contains("0x80070005") || m.Contains("unauthorizedaccess"))
        {
            return "Нет прав: служебная учётная запись должна быть в локальной группе «Администраторы» на этом сервере (нужны доступ к C$, WMI и планировщику).";
        }

        if (m.Contains("rpc") || m.Contains("0x800706ba") || m.Contains("network path") || m.Contains("сетевой путь") || m.Contains("no such host") || m.Contains("этот хост неизвестен"))
        {
            return "Сервер недоступен по сети: он выключен, имя не разрешается в DNS или брандмауэр закрывает RPC/WMI и порт 445.";
        }

        if (m.Contains("пустой список"))
        {
            return "Брокер ответил, но коллекций или серверов в ответе нет. Показана прошлая структура. Проверьте на брокере Get-RDSessionCollection.";
        }

        return area == AreaHost
            ? "Сеансы с этого сервера не прочитаны. Проверьте, что сервер включён и доступен, а служебная учётная запись — администратор на нём."
            : "Подробности — в журнале службы (папка logs рядом со службой).";
    }
}
