using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace GameServer.Platform.Diagnostics;

/// <summary>
/// Platform instruments (OBS-01 subset used by slice 001). Names follow the requirements; exporters are
/// configured in slice 005. <c>playerId</c>/<c>requestId</c> are never metric tags (OBS-02).
/// </summary>
public sealed class PlatformMetrics : IDisposable
{
    public const string MeterName = "GameServer.Platform";

    public static readonly ActivitySource ActivitySource = new(MeterName);

    private readonly Meter _meter;
    private readonly Histogram<int> _aggregateSize;
    private readonly Counter<long> _aggregateWarn;
    private readonly Counter<long> _aggregateUpgrades;
    private readonly Counter<long> _txnAttempts;
    private readonly Counter<long> _txnRetries;
    private readonly Counter<long> _txnAmbiguous;
    private readonly Counter<long> _txnExpired;
    private readonly Histogram<double> _txnDuration;
    private readonly Histogram<int> _receiptSize;
    private readonly Counter<long> _relayFailures;
    private readonly Counter<long> _deadLetters;
    private readonly Histogram<double> _outboxPendingAge;
    private readonly Counter<long> _outboxUnreadableReceipts;
    private readonly Counter<long> _outboxFinishQueueDropped;
    private readonly Counter<long> _commandResults;
    private readonly Counter<long> _queryResults;
    private readonly Histogram<double> _queryDuration;
    private readonly Counter<long> _httpErrors;
    private readonly Counter<long> _jobRuns;
    private readonly Histogram<double> _jobRunDuration;
    private readonly Counter<long> _jobLeaseAcquisitions;
    private readonly Counter<long> _jobLeaseLosses;
    private readonly Counter<long> _accountPurges;
    private readonly Counter<long> _accountPurgeStepFailures;
    private readonly Counter<long> _accountPurgeDocuments;
    private readonly Counter<long> _requestLogFailures;
    private readonly Counter<long> _configCompressionSkipped;
    private readonly Counter<long> _aggregateReadFailures;
    private readonly Counter<long> _aggregateSplitReads;
    private readonly Counter<long> _aggregateUpgradeWrites;
    private readonly Counter<long> _aggregateSplitWrites;
    private readonly Counter<long> _aggregateUpgradeWritesSkipped;
    private readonly Counter<long> _commandOutputTooLarge;
    private readonly Counter<long> _accountCreations;
    private readonly Counter<long> _accountInitializerFailures;
    private string _configVersion = string.Empty;
    private string _clientConfigVersion = string.Empty;
    private OverdueSample? _purgeOverdue;

    public PlatformMetrics()
    {
        _meter = new Meter(MeterName);
        _aggregateSize = _meter.CreateHistogram<int>("aggregate_size_bytes", "By", "Serialized size of written player aggregates");
        _aggregateWarn = _meter.CreateCounter<long>("aggregate_size_warnings_total", description: "Aggregates written above the warning size");
        _aggregateUpgrades = _meter.CreateCounter<long>(
            "aggregate_upgrade_reads_total",
            description: "Reads that ran the upgrade chain (one per read, not per document; slice 026 renamed aggregate_upgrades_total)");
        _aggregateUpgradeWrites = _meter.CreateCounter<long>(
            "aggregate_upgrade_writes_total",
            description: "Documents written at the code version whose stored version was older, by writer (slice 026)");
        _aggregateSplitWrites = _meter.CreateCounter<long>(
            "aggregate_split_writes_total",
            description: "Split targets materialized, entries carried in and pruned from source documents (slice 026)");
        _aggregateUpgradeWritesSkipped = _meter.CreateCounter<long>(
            "aggregate_upgrade_writes_skipped_total",
            description: "Write-backs dropped so the command's outcome does not change, by reason (slice 026)");
        _aggregateSplitReads = _meter.CreateCounter<long>(
            "aggregate_split_reads_total",
            description: "Reads of a split target without a document whose state came from its source or a carried entry (slice 026)");
        _txnAttempts = _meter.CreateCounter<long>("txn_attempts_total");
        _txnRetries = _meter.CreateCounter<long>("txn_retries_total");
        _txnAmbiguous = _meter.CreateCounter<long>("txn_ambiguous_total");
        _txnExpired = _meter.CreateCounter<long>("txn_expired_total");
        _txnDuration = _meter.CreateHistogram<double>("txn_duration_seconds", "s");
        _receiptSize = _meter.CreateHistogram<int>("receipt_size_bytes", "By");
        _relayFailures = _meter.CreateCounter<long>("outbox_relay_inline_failures_total");
        _deadLetters = _meter.CreateCounter<long>("outbox_dead_letter_total");
        _outboxPendingAge = _meter.CreateHistogram<double>("outbox_pending_age_seconds", "s");
        _outboxUnreadableReceipts = _meter.CreateCounter<long>(
            "outbox_unreadable_receipts_total",
            description: "Pending receipts the sweeper could not read; each is retried with backoff and dead-lettered like a failed relay");
        _outboxFinishQueueDropped = _meter.CreateCounter<long>(
            "outbox_finish_queue_dropped_total",
            description: "Receipts without outbox entries left to the sweeper instead of the finish queue, by reason (full, stopping)");
        _commandResults = _meter.CreateCounter<long>("command_results_total", description: "Command outcomes by operation and result code");
        _queryResults = _meter.CreateCounter<long>("query_results_total", description: "Query outcomes by operation and result code (slice 020)");
        _queryDuration = _meter.CreateHistogram<double>("query_duration_seconds", "s", "Duration of queries by operation (slice 020)");
        _httpErrors = _meter.CreateCounter<long>("http_errors_total", description: "Error responses by catalog code");
        _jobRuns = _meter.CreateCounter<long>("job_runs_total", description: "Lease job runs by job and result");
        _jobRunDuration = _meter.CreateHistogram<double>("job_run_duration_seconds", "s", "Duration of lease job runs");
        _jobLeaseAcquisitions = _meter.CreateCounter<long>("job_lease_acquisitions_total", description: "Job leases acquired by this instance");
        _jobLeaseLosses = _meter.CreateCounter<long>("job_lease_losses_total", description: "Job leases lost while a run was in progress");
        _accountPurges = _meter.CreateCounter<long>("account_purges_total", description: "Per-player purge attempts by result");
        _accountPurgeStepFailures = _meter.CreateCounter<long>("account_purge_step_failures_total", description: "Failed purge steps by step id");
        _accountPurgeDocuments = _meter.CreateCounter<long>("account_purge_documents_total", description: "Documents anonymized or removed by account purges");
        _requestLogFailures = _meter.CreateCounter<long>("request_log_failures_total", description: "Request events that could not be written (FR-085)");
        _configCompressionSkipped = _meter.CreateCounter<long>(
            "config_compression_skipped_total",
            description: "Full GetConfig responses sent uncompressed although the request accepted an encoding, by reason (busy, probe)");
        _aggregateReadFailures = _meter.CreateCounter<long>(
            "aggregate_read_failures_total",
            description: "Player aggregates that could not be loaded or mapped, by aggregate and reason (FG-029)");
        _commandOutputTooLarge = _meter.CreateCounter<long>(
            "command_output_too_large_total",
            description: "Commands refused because the result or the receipt was over its limit, by operation and part (FG-016)");
        _accountCreations = _meter.CreateCounter<long>("account_creations_total", description: "Account creations of first logins by result (FG-015)");
        _accountInitializerFailures = _meter.CreateCounter<long>(
            "account_initializer_failures_total",
            description: "Account creations failed by an initializer, by initializer and result (FG-015)");
        _meter.CreateObservableGauge(
            "account_purge_overdue_seconds",
            ObserveAccountPurgeOverdue,
            "s",
            "Age past purgeAfter of the oldest due player seen by the latest purge run on this instance; reported only until the " +
            "next run is due (aggregate with max; alert > 86400, SC-006; absent = the job stopped running)");
        _meter.CreateObservableGauge(
            "config_version_info",
            () => new Measurement<int>(1, new KeyValuePair<string, object?>("version", _configVersion)));

        // FG-024 (research R16): the version a client caches; config_version_info keeps the server version.
        _meter.CreateObservableGauge(
            "client_config_version_info",
            () => new Measurement<int>(1, new KeyValuePair<string, object?>("version", _clientConfigVersion)));
    }

    public void AggregateWritten(string aggregateId, int sizeBytes, bool overWarning)
    {
        _aggregateSize.Record(sizeBytes, new KeyValuePair<string, object?>("aggregateId", aggregateId));
        if (overWarning)
        {
            _aggregateWarn.Add(1, new KeyValuePair<string, object?>("aggregateId", aggregateId));
        }
    }

    /// <summary>A read ran the upgrade chain (FR-044: one per read, not per document).</summary>
    public void AggregateUpgradeRead(string aggregateId) =>
        _aggregateUpgrades.Add(1, new KeyValuePair<string, object?>("aggregateId", aggregateId));

    /// <summary>
    /// FR-045: a document was written at the code version and its stored version was older; <paramref name="writer"/> =
    /// <c>command</c> | <c>write_back</c> | <c>writer</c> | <c>bulk</c>.
    /// </summary>
    public void AggregateUpgradeWritten(string aggregateId, string writer) =>
        _aggregateUpgradeWrites.Add(
            1,
            new KeyValuePair<string, object?>("aggregateId", aggregateId),
            new KeyValuePair<string, object?>("writer", writer));

    /// <summary>FR-023, FR-025: <paramref name="kind"/> = <c>materialized</c> | <c>carried</c> | <c>pruned</c>, on the split target's id.</summary>
    public void AggregateSplitWritten(string aggregateId, string kind, int count = 1)
    {
        if (count > 0)
        {
            _aggregateSplitWrites.Add(
                count,
                new KeyValuePair<string, object?>("aggregateId", aggregateId),
                new KeyValuePair<string, object?>("kind", kind));
        }
    }

    /// <summary>FR-041: a write-back was dropped; <paramref name="reason"/> = <c>too_large</c> | <c>receipt_limit</c>.</summary>
    public void AggregateUpgradeWriteSkipped(string aggregateId, string reason) =>
        _aggregateUpgradeWritesSkipped.Add(
            1,
            new KeyValuePair<string, object?>("aggregateId", aggregateId),
            new KeyValuePair<string, object?>("reason", reason));

    /// <summary>FR-017: a split target's state was built from its source document or a carried entry (not a default).</summary>
    public void AggregateSplitRead(string aggregateId) =>
        _aggregateSplitReads.Add(1, new KeyValuePair<string, object?>("aggregateId", aggregateId));

    public void TransactionAttempt(string operation, bool retry)
    {
        _txnAttempts.Add(1, new KeyValuePair<string, object?>("operation", operation));
        if (retry)
        {
            _txnRetries.Add(1, new KeyValuePair<string, object?>("operation", operation));
        }
    }

    public void TransactionAmbiguous(string operation) => _txnAmbiguous.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public void TransactionExpired(string operation) => _txnExpired.Add(1, new KeyValuePair<string, object?>("operation", operation));

    public void TransactionDuration(string operation, TimeSpan duration) =>
        _txnDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("operation", operation));

    public void ReceiptWritten(int sizeBytes) => _receiptSize.Record(sizeBytes);

    public void OutboxRelayFailed(string kind) => _relayFailures.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public void OutboxDeadLettered() => _deadLetters.Add(1);

    public void OutboxPendingAge(TimeSpan age) => _outboxPendingAge.Record(age.TotalSeconds);

    /// <summary>The sweeper met a pending receipt it could not read (one per sweep that meets it).</summary>
    public void OutboxUnreadableReceipt() => _outboxUnreadableReceipts.Add(1);

    /// <summary>
    /// A receipt without entries did not enter the finish queue and waits for the sweeper; <paramref name="reason"/> =
    /// <c>full</c> | <c>stopping</c>.
    /// </summary>
    public void OutboxFinishQueueDropped(string reason) => _outboxFinishQueueDropped.Add(1, new KeyValuePair<string, object?>("reason", reason));

    public void SetConfigVersion(string version) => _configVersion = version;

    public void SetClientConfigVersion(string version) => _clientConfigVersion = version;

    /// <summary>One command outcome (OBS-01 errors/rejections by code). Never tagged with player or request ids (OBS-02).</summary>
    public void CommandCompleted(string operation, string code, bool replayed) =>
        _commandResults.Add(
            1,
            new KeyValuePair<string, object?>("operation", operation),
            new KeyValuePair<string, object?>("code", code),
            new KeyValuePair<string, object?>("replayed", replayed));

    /// <summary>One query outcome and its duration (slice 020, FR-031). Never tagged with player or request ids (OBS-02).</summary>
    public void QueryCompleted(string operation, string code, TimeSpan duration)
    {
        _queryResults.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("code", code));
        _queryDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("operation", operation));
    }

    /// <summary>A request event failed while being built or written; the response was not affected (FR-085, LOG-06).</summary>
    public void RequestLogFailed() => _requestLogFailures.Add(1);

    /// <summary>
    /// A full <c>GetConfig</c> response went out uncompressed although the request accepts an encoding (slice 015 T071 round 2):
    /// <paramref name="reason"/> is <c>busy</c> (no free permit of the host's compression gate) or <c>probe</c> (the request accepts
    /// only encodings the startup probe dropped because they do not shrink the bundle).
    /// </summary>
    public void ConfigCompressionSkipped(string reason) => _configCompressionSkipped.Add(1, new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A stored aggregate could not be loaded or mapped (FR-026); <paramref name="reason"/> is a reason name of data-model §2.1.</summary>
    public void AggregateReadFailed(string aggregateId, string reason) =>
        _aggregateReadFailures.Add(1, new KeyValuePair<string, object?>("aggregateId", aggregateId), new KeyValuePair<string, object?>("reason", reason));

    /// <summary>A <c>COMMAND_OUTPUT_TOO_LARGE</c> refusal; <paramref name="part"/> is <c>result</c> or <c>receipt</c>.</summary>
    public void CommandOutputTooLarge(string operation, string part) =>
        _commandOutputTooLarge.Add(1, new KeyValuePair<string, object?>("operation", operation), new KeyValuePair<string, object?>("part", part));

    /// <summary>A creation attempt that ended: <c>created</c> or <c>failed</c>.</summary>
    public void AccountCreation(string result) => _accountCreations.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>A creation failed by an initializer: <paramref name="result"/> is <c>rejected</c>, <c>threw</c> or <c>rule</c>.</summary>
    public void AccountInitializerFailed(string initializer, string result) =>
        _accountInitializerFailures.Add(1, new KeyValuePair<string, object?>("initializer", initializer), new KeyValuePair<string, object?>("result", result));

    public void HttpError(string code) => _httpErrors.Add(1, new KeyValuePair<string, object?>("code", code));

    /// <summary>One lease job run (JOB-01, research R12). <paramref name="result"/> is a <c>JobRunResult</c> name.</summary>
    public void JobRun(string job, string result, TimeSpan duration)
    {
        _jobRuns.Add(1, new KeyValuePair<string, object?>("job", job), new KeyValuePair<string, object?>("result", result));
        _jobRunDuration.Record(duration.TotalSeconds, new KeyValuePair<string, object?>("job", job));
    }

    public void JobLeaseAcquired(string job) => _jobLeaseAcquisitions.Add(1, new KeyValuePair<string, object?>("job", job));

    public void JobLeaseLost(string job) => _jobLeaseLosses.Add(1, new KeyValuePair<string, object?>("job", job));

    /// <summary>One per-player purge attempt (research R12): <c>completed</c>, <c>incomplete</c>, <c>failed</c> or <c>fenced_out</c>.</summary>
    public void AccountPurge(string result) => _accountPurges.Add(1, new KeyValuePair<string, object?>("result", result));

    /// <summary>A purge step failed; <paramref name="step"/> is a step id of research R7 (bounded by the registered collections and steps).</summary>
    public void AccountPurgeStepFailed(string step) => _accountPurgeStepFailures.Add(1, new KeyValuePair<string, object?>("step", step));

    /// <summary>Committed purge writes; <paramref name="action"/> is <c>anonymize</c> or <c>remove</c>.</summary>
    public void AccountPurgeDocuments(string action, int count)
    {
        if (count > 0)
        {
            _accountPurgeDocuments.Add(count, new KeyValuePair<string, object?>("action", action));
        }
    }

    /// <summary>
    /// Sets <c>account_purge_overdue_seconds</c>: how long the oldest due player waits past its purge date (0 when none). Called
    /// by the lease holder's run; the value is reported for <paramref name="validFor"/> (real time) only, so an instance that
    /// stopped holding the lease drops out instead of reporting a stale value forever (review minor 5).
    /// </summary>
    public void SetAccountPurgeOverdue(TimeSpan overdue, TimeSpan validFor) =>
        Volatile.Write(ref _purgeOverdue, new OverdueSample(Math.Max(0, overdue.TotalSeconds), Environment.TickCount64 + (long)validFor.TotalMilliseconds));

    /// <summary>The meter of this instance, so a test can listen to one host only (meters of parallel hosts share the name).</summary>
    internal Meter Meter => _meter;

    public void Dispose() => _meter.Dispose();

    private IEnumerable<Measurement<double>> ObserveAccountPurgeOverdue()
    {
        var sample = Volatile.Read(ref _purgeOverdue);
        return sample is not null && Environment.TickCount64 < sample.ExpiresAtTicks ? [new Measurement<double>(sample.Seconds)] : [];
    }

    private sealed record OverdueSample(double Seconds, long ExpiresAtTicks);
}
