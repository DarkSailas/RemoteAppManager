using System.Text.Json.Serialization;

namespace RemoteAppManager.Core.Models;

public enum RdsDiscoveryMode
{
    Broker = 0,
    Domain = 1,
    Standalone = 2
}

public sealed class RdsBrokerConfig
{
    /// <summary>
    /// Режим обнаружения ферм и серверов:
    /// Broker (0) - опрос центрального RDS Connection Broker (по умолчанию);
    /// Domain (1) - автоматический поиск серверов в указанном домене Active Directory;
    /// Standalone (2) - прямой опрос указанных отдельных серверов из StandaloneHosts.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public RdsDiscoveryMode DiscoveryMode { get; set; } = RdsDiscoveryMode.Broker;

    // --- Настройки подключения к RDS Connection Broker ---
    // Имя кластера HA: по нему находится активный сервер управления (сейчас BROK02)
    public string BrokerHost { get; set; } = "lab-s-ts-habroker.example.int";
    public string BrokerFqdn { get; set; } = "lab-s-ts-habroker.example.int";
    public string HaBrokerFqdn { get; set; } = "lab-s-ts-habroker.example.int";

    // --- Настройки домена Active Directory ---
    public string Domain { get; set; } = "example.int";
    public string DomainController { get; set; } = "";
    public string DomainHostsSearchFilter { get; set; } = "(&(objectCategory=computer)(operatingSystem=*Server*))";
    public string DomainHostsOu { get; set; } = "";

    // --- Список отдельных серверов / машин для прямого опроса (Standalone) ---
    public List<string> StandaloneHosts { get; set; } = [];

    // --- Общие параметры аутентификации и таймаутов ---
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string DirectDatabaseConnectionString { get; set; } = "Server=np:\\\\.\\pipe\\MICROSOFT##WID\\tsql\\query;Database=RDCms;Integrated Security=True;";
    public bool ForceRemoteExecution { get; set; } = true;
    public int CacheTtlSeconds { get; set; } = 120;
    public int CommandTimeoutSeconds { get; set; } = 30;

    /// <summary>Разрешает мониторингу обращаться к RDSH/брокеру. По умолчанию только сохранённый снимок.</summary>
    public bool EnableRemoteMonitoring { get; set; } = false;
    /// <summary>Опрашивать сеансы серверов только по явному ручному запросу («Обновить»). Автоматический опрос по истечению CacheTtl отключён.</summary>
    public bool ManualRefreshOnly { get; set; } = true;
    /// <summary>Разрешает WMI-опрос процессов 1С при включённом мониторинге.</summary>
    public bool EnableProcessPolling { get; set; } = false;
    /// <summary>Разрешает WMI-опрос uptime/дисков при включённом мониторинге.</summary>
    public bool EnableHostMetricsPolling { get; set; } = false;
    /// <summary>Максимум фактически выполняющихся WTS/WMI-запросов одного экземпляра (1..8). При лимите от 2 один слот зарезервирован для WTS.</summary>
    public int MaxConcurrentHostQueries { get; set; } = 2;
    /// <summary>Минимальный интервал между началами опросов сеансов, включая ручные обновления.</summary>
    public int MinSessionRefreshSeconds { get; set; } = 60;
    /// <summary>Пауза запросов к хосту после ошибки или таймаута.</summary>
    public int HostFailureRetrySeconds { get; set; } = 300;
    /// <summary>Период WMI-опроса процессов 1С, включая неудачные попытки.</summary>
    public int ProcessPollingTtlSeconds { get; set; } = 300;

    // Как часто перечитывать аптайм и диски серверов (WMI); между опросами отдаются сохранённые значения
    public int HostMetricsTtlSeconds { get; set; } = 120;

    // Автоматическое перечитывание структуры фермы с брокера; 0 — только при входе в сервис и по кнопке «Обновить»
    public int StructureRefreshSeconds { get; set; } = 0;

    // Сколько ждать скрипт выгрузки на брокере, прежде чем остановить его (30..600)
    public int BrokerExportTimeoutSeconds { get; set; } = 120;

    public string QualifiedUsername =>
        !string.IsNullOrEmpty(Username) && !Username.Contains('\\') && !string.IsNullOrEmpty(Domain)
            ? $"{Domain}\\{Username}"
            : Username;

    public string GetDisplayTarget() => DiscoveryMode switch
    {
        RdsDiscoveryMode.Domain => $"Домен {Domain} (AD Discovery)",
        RdsDiscoveryMode.Standalone => StandaloneHosts.Count > 0
            ? $"Отдельные серверы ({StandaloneHosts.Count}) • {Domain}"
            : $"Отдельные серверы • {Domain}",
        _ => string.IsNullOrEmpty(BrokerFqdn) || BrokerFqdn.Equals(BrokerHost, StringComparison.OrdinalIgnoreCase)
            ? $"{(string.IsNullOrEmpty(BrokerFqdn) ? BrokerHost : BrokerFqdn)} • {Domain}"
            : $"{BrokerFqdn} ({BrokerHost}) • {Domain}"
    };

    public IReadOnlyList<string> GetEffectiveTargetHosts()
    {
        if (DiscoveryMode == RdsDiscoveryMode.Standalone && StandaloneHosts.Count > 0)
        {
            return StandaloneHosts;
        }

        return [!string.IsNullOrWhiteSpace(BrokerFqdn) ? BrokerFqdn : BrokerHost];
    }
}

