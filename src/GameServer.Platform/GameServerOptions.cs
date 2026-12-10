using GameServer.Platform.Commands;
using GameServer.Platform.Jobs;
using GameServer.Platform.Privacy;

namespace GameServer.Platform;

public enum StoreKind
{
    InMemory,
    Couchbase,

    /// <summary>Development-only store backed by a folder of JSON files (local flavor, slice 011).</summary>
    File,
}

/// <summary>
/// Deployment options bound from the <c>GameServer</c> config section. Defaults are the
/// starting values of Appendix B of the requirements (TBD-19, TBD-13, TBD-07).
/// </summary>
public sealed class GameServerOptions
{
    public const string SectionName = "GameServer";

    /// <summary>Constant of the deployment (ARC-10). Required.</summary>
    public string GameId { get; set; } = string.Empty;

    /// <summary>Logical environment id, e.g. <c>prod</c>, <c>dev</c> (ARC-09). Required.</summary>
    public string EnvironmentId { get; set; } = string.Empty;

    /// <summary>Development, Staging or Production (OPS-01).</summary>
    public string DeploymentEnvironment { get; set; } = "Development";

    /// <summary>Root of the game config files, relative to the content root (CFG-01).</summary>
    public string ConfigPath { get; set; } = "config";

    /// <summary>
    /// <c>GameServer:ConfigCompression</c> (FG-019, FR-050..FR-052): compress <c>GetConfig</c> responses with Brotli or gzip for
    /// clients whose <c>Accept-Encoding</c> asks for it (no other route is ever compressed). On by default; <c>false</c> is the
    /// rollback switch and sends today's bytes and headers (no <c>Content-Encoding</c>, no <c>Vary</c>).
    /// <see cref="LimitSettings.ConfigBundleBytes"/> limits the uncompressed response either way.
    /// </summary>
    public bool ConfigCompression { get; set; } = true;

    public StoreKind Store { get; set; } = StoreKind.InMemory;

    /// <summary>Public endpoints allowed (SEC-09). Arrays are replaced, not merged, by config binding.</summary>
    public string[] PublicEndpointAllowlist { get; set; } = ["/v1/time"];

    /// <summary>
    /// Configuration keys holding secrets (OPS-08). Outside Development/Test they must not come from a JSON file
    /// (appsettings committed to source); use environment variables or a secret provider.
    /// </summary>
    public string[] SecretKeys { get; set; } =
    [
        "Identity:GuestPepper",
        "Couchbase:Password",
        "Iap:Google:ServiceAccountPrivateKeyPem",
        "Iap:Google:ServiceAccountJson",
        "DataProtection:MasterKey",
        "Gm:Oidc:ClientSecret",
        "Identity:Providers:PlayGames:ClientSecret",
    ];

    public TransactionSettings Transactions { get; set; } = new();

    public CommandSettings Commands { get; set; } = new();

    /// <summary>Section <c>GameServer:Queries</c> (slice 020, FR-030).</summary>
    public QuerySettings Queries { get; set; } = new();

    /// <summary>Section <c>GameServer:Aggregates</c> (slice 026): upgrade write-back, census and bulk upgrade.</summary>
    public AggregateSettings Aggregates { get; set; } = new();

    public OutboxSettings Outbox { get; set; } = new();

    public LimitSettings Limits { get; set; } = new();

    public HostingSettings Hosting { get; set; } = new();

    public GateSettings Gate { get; set; } = new();

    /// <summary>Lease job runner (JOB-01, OPS-05).</summary>
    public JobSettings Jobs { get; set; } = new();

    /// <summary>Account purge limits (PRIV-01).</summary>
    public PurgeSettings Purge { get; set; } = new();

    /// <summary>Per-request event (FR-080..FR-086), section <c>GameServer:RequestLog</c>.</summary>
    public RequestLogSettings RequestLog { get; set; } = new();

    public bool IsProduction => string.Equals(DeploymentEnvironment, "Production", StringComparison.OrdinalIgnoreCase);

    public bool IsDevelopment => string.Equals(DeploymentEnvironment, "Development", StringComparison.OrdinalIgnoreCase);

    /// <summary>Automated test deployments; like Development, they may use test authentication and the in-memory store.</summary>
    public bool IsTest => string.Equals(DeploymentEnvironment, "Test", StringComparison.OrdinalIgnoreCase);

    public bool IsStaging => string.Equals(DeploymentEnvironment, DeploymentEnvironments.Staging, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Test authentication, the GM staff seed, the GM OpenAPI page, the fake IAP verifier, the development pepper and master key
    /// and the InMemory/File stores: Development/Test only. Never widened by <see cref="StagingSettings.AllowCheatModule"/>.
    /// </summary>
    public bool AllowsDevelopmentTools => IsDevelopment || IsTest;

    /// <summary>Section <c>GameServer:Staging</c> (slice 021, FG-039).</summary>
    public StagingSettings Staging { get; set; } = new();

    /// <summary>
    /// The single decision for the Dev profile (FR-006): startup validation, request pipeline and command runner allow
    /// Dev endpoints and commands only when true. Development/Test always; Staging only with
    /// <c>GameServer:Staging:AllowCheatModule</c> (slice 021 FR-001); never Production.
    /// </summary>
    public bool AllowsDevProfile => AllowsDevelopmentTools || (IsStaging && Staging.AllowCheatModule);

    /// <summary>Bounds of the background work settings (data-model.md); checked at startup with the module registry.</summary>
    public IEnumerable<string> ValidateBackgroundWork() =>
        Transactions.Validate().Concat(Jobs.Validate(Transactions)).Concat(Purge.Validate()).Concat(Outbox.Validate());

    /// <summary>
    /// Slice 021 FR-003: the Staging cheat switch is refused wherever it would not apply but someone might believe it does
    /// (Production, or a deployment environment that is not Development, Test or Staging); Development/Test ignore it.
    /// </summary>
    public IEnumerable<string> ValidateStaging()
    {
        if (Staging.AllowCheatModule && !IsStaging && !AllowsDevelopmentTools)
        {
            yield return $"[deployment] {StagingSettings.AllowCheatModuleKey} is true in deployment environment '{DeploymentEnvironment}' " +
                $"(environment id '{EnvironmentId}'). Fix: remove it; it enables Dev-profile (cheat) commands in Staging only, never in " +
                "Production (FG-039).";
        }
    }

    /// <summary>
    /// FR-002: the one startup warning of a Staging host whose switch is on (every player may call Dev commands); null otherwise.
    /// </summary>
    public string? StagingCheatWarning() =>
        IsStaging && Staging.AllowCheatModule
            ? $"[security] Dev-profile commands are enabled in Staging by {StagingSettings.AllowCheatModuleKey} (environment id " +
              $"'{EnvironmentId}'): every player may call them; each committed Dev command writes a dev_command analytics record. " +
              "Test authentication and the GM staff seed stay off (FG-039)."
            : null;
}

/// <summary>Section <c>GameServer:Staging</c> (slice 021): switches that apply only where the deployment environment is Staging.</summary>
public sealed class StagingSettings
{
    public const string AllowCheatModuleKey = "GameServer:Staging:AllowCheatModule";

    /// <summary>
    /// <c>GameServer:Staging:AllowCheatModule</c> (FG-039, FR-001): in Staging, Dev-profile (cheat) endpoints and commands are
    /// allowed for every authenticated actor (player bearer or GM). Default off. A startup fault outside Staging, ignored in
    /// Development/Test (where Dev is always allowed). Test authentication and the GM seed stay Development/Test only.
    /// </summary>
    public bool AllowCheatModule { get; set; }
}

/// <summary>Which APIs this host maps; lets the GM API run in a separate host later (OPS-10).</summary>
public sealed class HostingSettings
{
    public bool MapPlayerApi { get; set; } = true;

    public bool MapGmApi { get; set; } = true;

    /// <summary>Reverse-proxy headers (OPS-02); trusted only from the listed proxies/networks.</summary>
    public ForwardedHeadersSettings ForwardedHeaders { get; set; } = new();

    /// <summary>Graceful shutdown drain (OPS-03): in-flight requests get this long after SIGTERM.</summary>
    public int ShutdownTimeoutSeconds { get; set; } = 25;

    /// <summary>
    /// After SIGTERM, keep serving (readiness already 503) this long before the server stops accepting, so load
    /// balancers see the 503 and stop routing first. Counted inside <see cref="ShutdownTimeoutSeconds"/>.
    /// </summary>
    public int DrainDelaySeconds { get; set; } = 5;
}

public sealed class ForwardedHeadersSettings
{
    public bool Enabled { get; set; }

    /// <summary>IP addresses of trusted proxies.</summary>
    public string[] KnownProxies { get; set; } = [];

    /// <summary>CIDR networks of trusted proxies, e.g. <c>10.0.0.0/8</c>.</summary>
    public string[] KnownNetworks { get; set; } = [];

    /// <summary>Number of proxy hops to honour.</summary>
    public int ForwardLimit { get; set; } = 1;
}

public sealed class TransactionSettings
{
    /// <summary>Transaction expiration (PERF-02, DAT-04): 10 s, overriding the SDK default of 15 s.</summary>
    public int ExpirationSeconds { get; set; } = 10;

    /// <summary>KV durable timeout of the commit step (PERF-02).</summary>
    public int KvDurableTimeoutSeconds { get; set; } = 5;

    /// <summary>Largest accepted <see cref="ExpirationSeconds"/>: the torn-read window of split reads assumes it (026 review r3 m1).</summary>
    public const int MaxExpirationSeconds = 60;

    /// <summary>
    /// <see cref="ExpirationSeconds"/> above <see cref="MaxExpirationSeconds"/> is refused: PERF-02 keeps transactions short, and the
    /// window in which a read outside a transaction may see a commit half visible (026, split reads) is derived from it.
    /// </summary>
    public IEnumerable<string> Validate()
    {
        if (ExpirationSeconds > MaxExpirationSeconds)
        {
            yield return
                $"[deployment] GameServer:Transactions:ExpirationSeconds is {ExpirationSeconds}; it must be at most {MaxExpirationSeconds} " +
                "(PERF-02; split reads derive their torn-read window from it). Fix: set it to 60 or less (default 10).";
        }
    }
}

public sealed class CommandSettings
{
    /// <summary>The documented ranges (FR-032, research R9); every default is inside them.</summary>
    internal const int MinReplayWindowHours = 1;
    internal const int MaxReplayWindowHours = 168;
    internal const int MinPerPlayerQueueLimit = 0;
    internal const int MaxPerPlayerQueueLimit = 16;
    internal const int MaxReceiptMaxBytes = 64 * 1024;
    internal const int MinResultCompactMaxBytes = 64;
    internal const int MaxResultCompactMaxBytes = 16 * 1024;
    internal const int MinMaxAggregatesPerGame = 1;
    internal const int MaxMaxAggregatesPerGame = 16;

    /// <summary>One year: receipts are for replay, not history (slice 019 FR-001, review r1 m1).</summary>
    internal const int MaxReceiptRetentionHours = 8760;

    /// <summary>
    /// Receipt bytes besides the encoded result that the largest allowed result must leave room for: every other field of a
    /// receipt at commit, with an empty outbox (slice 019 FR-005; the test kit measures the outbox on top, CMD-03).
    /// </summary>
    internal const int ReceiptOverheadBytes = 1024;

    /// <summary>
    /// The smallest receipt the cross rule of <see cref="Validate"/> accepts: the smallest allowed result (64 bytes) as unpadded
    /// base64url plus the overhead, ⌈4·64/3⌉ + 1024 = 1110 (T082 m2, slice 019 FR-005). A lower value could never start.
    /// </summary>
    internal const int MinReceiptMaxBytes = (int)(((4L * MinResultCompactMaxBytes) + 2) / 3) + ReceiptOverheadBytes;

    /// <summary>Replay window (CMD-07).</summary>
    public int ReplayWindowHours { get; set; } = 24;

    /// <summary>
    /// <c>GameServer:Commands:ReceiptRetentionHours</c> (slice 019 FR-001): a receipt expires this long after its commit, once
    /// the relay delivered its outbox. Unset = <see cref="ReplayWindowHours"/> + 1 (a margin for clock skew between instances).
    /// A value not above <see cref="ReplayWindowHours"/> fails startup, since a receipt must outlive the window that replays it by
    /// that margin, and so does one above <see cref="MaxReceiptRetentionHours"/> (review r1 m1).
    /// </summary>
    public int? ReceiptRetentionHours { get; set; }

    /// <summary><see cref="ReceiptRetentionHours"/>, or its default <see cref="ReplayWindowHours"/> + 1 when unset.</summary>
    public int EffectiveReceiptRetentionHours => ReceiptRetentionHours ?? (ReplayWindowHours + 1);

    /// <summary>Per-player queued commands per instance (CMD-06); concurrency is always 1.</summary>
    public int PerPlayerQueueLimit { get; set; } = 2;

    public int ReceiptMaxBytes { get; set; } = 4 * 1024;

    public int ResultCompactMaxBytes { get; set; } = 512;

    public int MaxAggregatesPerGame { get; set; } = 16;

    /// <summary>
    /// <see cref="MaxAggregatesPerGame"/> when it is in range, else the DAT-09 maximum: an out-of-range value is reported by
    /// <see cref="Validate"/> once and never used for the count check.
    /// </summary>
    internal int EffectiveMaxAggregatesPerGame => IsInRange(MaxAggregatesPerGame, MinMaxAggregatesPerGame, MaxMaxAggregatesPerGame)
        ? MaxAggregatesPerGame
        : MaxMaxAggregatesPerGame;

    /// <summary>One line per value outside its documented range (FR-032); empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        var lines = new List<string>();
        AddRange(lines, nameof(ReplayWindowHours), ReplayWindowHours, MinReplayWindowHours, MaxReplayWindowHours, "CMD-07");
        AddRange(lines, nameof(PerPlayerQueueLimit), PerPlayerQueueLimit, MinPerPlayerQueueLimit, MaxPerPlayerQueueLimit, "CMD-06");
        AddRange(lines, nameof(ReceiptMaxBytes), ReceiptMaxBytes, MinReceiptMaxBytes, MaxReceiptMaxBytes, "CMD-03");
        AddRange(lines, nameof(ResultCompactMaxBytes), ResultCompactMaxBytes, MinResultCompactMaxBytes, MaxResultCompactMaxBytes, "CMD-03");

        if (ReceiptRetentionHours is { } retention && (retention <= ReplayWindowHours || retention > MaxReceiptRetentionHours))
        {
            lines.Add(
                $"[deployment] GameServer:Commands:ReceiptRetentionHours is {retention}; allowed {ReplayWindowHours + 1}..{MaxReceiptRetentionHours}: a " +
                "receipt must outlive the replay window by a margin for clock skew between instances, and it is no history (FR-001). " +
                "Fix: set it in that range or leave it unset (ReplayWindowHours + 1).");
        }

        // The largest allowed result must fit its own receipt: stored as unpadded base64url, which JSON never escapes (FG-040).
        var needed = ReceiptResultEncoding.EncodedLength(ResultCompactMaxBytes) + ReceiptOverheadBytes;
        if (needed > ReceiptMaxBytes)
        {
            lines.Add(
                $"[deployment] GameServer:Commands:ResultCompactMaxBytes {ResultCompactMaxBytes} needs {needed} receipt bytes (base64url + {ReceiptOverheadBytes}) " +
                $"but ReceiptMaxBytes is {ReceiptMaxBytes}. Fix: raise ReceiptMaxBytes or lower ResultCompactMaxBytes.");
        }

        AddRange(lines, nameof(MaxAggregatesPerGame), MaxAggregatesPerGame, MinMaxAggregatesPerGame, MaxMaxAggregatesPerGame, "DAT-09");
        return lines;
    }

    private static bool IsInRange(int value, int min, int max) => value >= min && value <= max;

    private static void AddRange(List<string> lines, string name, int value, int min, int max, string rule)
    {
        if (!IsInRange(value, min, max))
        {
            lines.Add($"[deployment] GameServer:Commands:{name} is {value}; allowed {min}..{max} ({rule}).");
        }
    }
}

/// <summary>
/// Per-player limits of read-only queries on one instance (slice 020, FR-030), separate from the command limiter: a player's queued
/// commands never block their queries.
/// </summary>
public sealed class QuerySettings
{
    internal const int MinPerPlayerConcurrency = 1;
    internal const int MaxPerPlayerConcurrency = 8;
    internal const int MinPerPlayerQueueLimit = 0;
    internal const int MaxPerPlayerQueueLimit = 16;

    /// <summary>Queries of one player running at once on an instance.</summary>
    public int PerPlayerConcurrency { get; set; } = 2;

    /// <summary>Queries of one player waiting on an instance; one more answers <c>RATE_LIMITED</c>.</summary>
    public int PerPlayerQueueLimit { get; set; } = 4;

    /// <summary>One line per value outside its documented range; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        if (PerPlayerConcurrency is < MinPerPlayerConcurrency or > MaxPerPlayerConcurrency)
        {
            yield return $"[deployment] GameServer:Queries:{nameof(PerPlayerConcurrency)} is {PerPlayerConcurrency}; allowed " +
                $"{MinPerPlayerConcurrency}..{MaxPerPlayerConcurrency} (FR-030).";
        }

        if (PerPlayerQueueLimit is < MinPerPlayerQueueLimit or > MaxPerPlayerQueueLimit)
        {
            yield return $"[deployment] GameServer:Queries:{nameof(PerPlayerQueueLimit)} is {PerPlayerQueueLimit}; allowed " +
                $"{MinPerPlayerQueueLimit}..{MaxPerPlayerQueueLimit} (FR-030).";
        }
    }
}

/// <summary>Section <c>GameServer:Outbox</c> (JOB-02, OPS-05): the relay of committed receipts, inline, queued and swept.</summary>
public sealed class OutboxSettings
{
    /// <summary>The documented ranges; every default is inside them.</summary>
    internal const int MinSweepIntervalSeconds = 1;
    internal const int MaxSweepIntervalSeconds = 3600;
    internal const int MinMinAgeSeconds = 0;
    internal const int MaxMinAgeSeconds = 3600;
    internal const int MinBatchSize = 1;
    internal const int MaxBatchSize = 1000;
    internal const int MinMaxRelayAttempts = 1;
    internal const int MaxMaxRelayAttempts = 100;
    internal const int MinRetryDelaySeconds = 1;
    internal const int MaxMaxRetryDelaySeconds = 86400;
    internal const int MaxFirstRetryDelaySeconds = 3600;
    internal const int MinFinishQueueCapacity = 0;
    internal const int MaxFinishQueueCapacity = 65536;
    internal const int MinSweepBudgetSeconds = 1;
    internal const int MaxSweepBudgetSeconds = 600;

    /// <summary><see cref="FinishQueueCapacity"/> of a Couchbase host that does not set it.</summary>
    internal const int DefaultCouchbaseFinishQueueCapacity = 2048;

    public bool InlineRelayEnabled { get; set; } = true;

    public bool SweeperEnabled { get; set; } = true;

    /// <summary>Sweeper period (OPS-05).</summary>
    public int SweepIntervalSeconds { get; set; } = 30;

    /// <summary>Receipts younger than this are left to the inline relay.</summary>
    public int MinAgeSeconds { get; set; } = 10;

    /// <summary>Receipts one sweeper query returns; a run fetches further batches within <see cref="SweepBudgetSeconds"/>.</summary>
    public int BatchSize { get; set; } = 100;

    /// <summary>
    /// <c>GameServer:Outbox:SweepBudgetSeconds</c>: the longest time one sweep run keeps fetching batches. A run goes on only while
    /// its last batch came back full and relayed at least one receipt, so a backlog is drained without waiting
    /// <see cref="SweepIntervalSeconds"/> per batch.
    /// </summary>
    public int SweepBudgetSeconds { get; set; } = 20;

    /// <summary>Failed relays before a receipt is dead-lettered.</summary>
    public int MaxRelayAttempts { get; set; } = 10;

    /// <summary>First retry delay; doubles per attempt up to <see cref="MaxRetryDelaySeconds"/>.</summary>
    public int RetryDelaySeconds { get; set; } = 30;

    public int MaxRetryDelaySeconds { get; set; } = 3600;

    /// <summary>
    /// <c>GameServer:Outbox:FinishQueueCapacity</c>: receipts without outbox entries waiting on one instance to be finished (their
    /// expiry set, slice 019 FR-004) after the command answered. 0 = every receipt is finished before its command answers (the
    /// <c>v0.8.1</c> behaviour, the rollback switch). Unset = <see cref="DefaultCouchbaseFinishQueueCapacity"/> on Couchbase, 0 on
    /// the InMemory and File stores. A receipt that finds the queue full is left to the sweeper. A receipt with entries is always
    /// relayed before its command answers.
    /// </summary>
    public int? FinishQueueCapacity { get; set; }

    /// <summary><see cref="FinishQueueCapacity"/>, or its default for <paramref name="store"/> when unset.</summary>
    public int EffectiveFinishQueueCapacity(StoreKind store) =>
        FinishQueueCapacity ?? (store == StoreKind.Couchbase ? DefaultCouchbaseFinishQueueCapacity : 0);

    /// <summary>
    /// The one startup warning of a host whose sweeper is off while receipts without entries go through the finish queue: a receipt
    /// the queue drops when full, or still holds when the instance stops, is finished by a sweeper only. Null otherwise.
    /// </summary>
    public string? UnsweptFinishQueueWarning(StoreKind store) =>
        !SweeperEnabled && EffectiveFinishQueueCapacity(store) is > 0 and var capacity
            ? $"[outbox] GameServer:Outbox:SweeperEnabled=false with a finish queue of {capacity} receipts (GameServer:Outbox:FinishQueueCapacity): " +
              "a receipt without outbox entries that finds the queue full, or is still queued when this instance stops, stays pending " +
              "without an expiry until an instance that runs the sweeper finishes it. Fix: set GameServer:Outbox:SweeperEnabled=true, or " +
              "GameServer:Outbox:FinishQueueCapacity=0 (finish before answering)."
            : null;

    /// <summary>
    /// Wait before the next relay attempt of a receipt that failed <paramref name="attempts"/> times: <see cref="RetryDelaySeconds"/>
    /// doubled per earlier failure, at most <see cref="MaxRetryDelaySeconds"/> (review M1).
    /// </summary>
    public TimeSpan RetryDelay(int attempts) =>
        TimeSpan.FromSeconds(Math.Min(MaxRetryDelaySeconds, RetryDelaySeconds * Math.Pow(2, Math.Max(attempts, 1) - 1)));

    /// <summary>One line per value outside its documented range; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        var lines = new List<string>();
        AddRange(lines, nameof(SweepIntervalSeconds), SweepIntervalSeconds, MinSweepIntervalSeconds, MaxSweepIntervalSeconds);
        AddRange(lines, nameof(MinAgeSeconds), MinAgeSeconds, MinMinAgeSeconds, MaxMinAgeSeconds);
        AddRange(lines, nameof(BatchSize), BatchSize, MinBatchSize, MaxBatchSize);
        AddRange(lines, nameof(SweepBudgetSeconds), SweepBudgetSeconds, MinSweepBudgetSeconds, MaxSweepBudgetSeconds);
        AddRange(lines, nameof(MaxRelayAttempts), MaxRelayAttempts, MinMaxRelayAttempts, MaxMaxRelayAttempts);
        AddRange(lines, nameof(RetryDelaySeconds), RetryDelaySeconds, MinRetryDelaySeconds, MaxFirstRetryDelaySeconds);

        // The cap is never below the first delay; an out-of-range first delay is reported once, and the cap is checked against its bound.
        var firstDelay = Math.Clamp(RetryDelaySeconds, MinRetryDelaySeconds, MaxFirstRetryDelaySeconds);
        AddRange(lines, nameof(MaxRetryDelaySeconds), MaxRetryDelaySeconds, firstDelay, MaxMaxRetryDelaySeconds);
        if (FinishQueueCapacity is { } capacity)
        {
            AddRange(lines, nameof(FinishQueueCapacity), capacity, MinFinishQueueCapacity, MaxFinishQueueCapacity);
        }

        return lines;
    }

    private static void AddRange(List<string> lines, string name, int value, int min, int max)
    {
        if (value < min || value > max)
        {
            lines.Add($"[deployment] GameServer:Outbox:{name} is {value}; allowed {min}..{max} (OPS-05).");
        }
    }
}

public sealed class LimitSettings
{
    public int PlayerBodyBytes { get; set; } = 64 * 1024;

    public int GmBodyBytes { get; set; } = 1024 * 1024;

    public int PlayerTimeoutSeconds { get; set; } = 10;

    public int GmTimeoutSeconds { get; set; } = 30;

    /// <summary>In-flight commands per instance (PERF-04).</summary>
    public int CommandConcurrency { get; set; } = 200;

    /// <summary>In-flight GM requests per instance (PERF-04).</summary>
    public int GmConcurrency { get; set; } = 50;

    /// <summary>Queue length = factor × permits.</summary>
    public int QueueFactor { get; set; } = 2;

    /// <summary>Maximum GetConfig bundle size (CFG-03, API-06).</summary>
    public int ConfigBundleBytes { get; set; } = 1024 * 1024;
}

/// <summary>
/// Section <c>GameServer:RequestLog</c> (FR-080..FR-086): one event per HTTP request, category <c>GameServer.Requests</c>.
/// The level per deployment comes from <c>Observability:Logging:LevelOverrides:GameServer.Requests</c>.
/// </summary>
public sealed class RequestLogSettings
{
    public const int MaxExcludedPaths = 50;
    public const int MaxExcludedPathLength = 200;

    /// <summary>
    /// Null = on in Development/Test (local, dev, test hosts), off in Staging/Production (beta, uat, live). An explicit
    /// <c>true</c> outside Development/Test is allowed and logged once at startup with the volume estimate.
    /// </summary>
    public bool? Enabled { get; set; }

    /// <summary>
    /// Paths never logged in addition to <c>/health/live</c> and <c>/health/ready</c> (segment prefix, case-insensitive).
    /// Arrays are replaced, not merged, by config binding.
    /// </summary>
    public string[] ExcludedPaths { get; set; } = [];

    public bool IsEnabled(GameServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return Enabled ?? options.AllowsDevelopmentTools;
    }

    /// <summary>Startup-report lines for invalid values; empty when valid.</summary>
    public IEnumerable<string> Validate()
    {
        var paths = ExcludedPaths;
        if (paths.Length > MaxExcludedPaths)
        {
            yield return $"[request-log] GameServer:RequestLog:ExcludedPaths has {paths.Length} entries; at most {MaxExcludedPaths} are allowed.";
        }

        for (var i = 0; i < paths.Length; i++)
        {
            var path = paths[i];
            if (string.IsNullOrEmpty(path) || path[0] != '/')
            {
                yield return $"[request-log] GameServer:RequestLog:ExcludedPaths:{i} '{path}' must start with '/'.";
            }
            else if (path.Length > MaxExcludedPathLength)
            {
                yield return $"[request-log] GameServer:RequestLog:ExcludedPaths:{i} has {path.Length} characters; at most {MaxExcludedPathLength} are allowed.";
            }
            else if (path.Contains('?', StringComparison.Ordinal))
            {
                yield return $"[request-log] GameServer:RequestLog:ExcludedPaths:{i} '{path}' must be a path without a query string ('?').";
            }
        }
    }
}

/// <summary>Section <c>GameServer:Gate</c> (GATE-01, GATE-02, PERF-08).</summary>
public sealed class GateSettings
{
    /// <summary>Per-instance cache of the gate document; at most 10 s (PERF-08), so a toggle applies everywhere within it.</summary>
    public int CacheSeconds { get; set; } = 10;
}
