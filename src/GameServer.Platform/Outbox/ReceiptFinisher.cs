using System.Threading.Channels;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Outbox;

/// <summary>
/// Finishes committed receipts that have no outbox entries (slice 019 FR-004: the relay sets their expiry) without making their
/// command wait for it. With <c>GameServer:Outbox:FinishQueueCapacity</c> 0 the receipt is finished before <see cref="FinishAsync"/>
/// returns; otherwise it enters a bounded queue that <see cref="WorkerCount"/> workers of this instance empty. The queue is no
/// promise: a receipt that finds it full, or is still in it when the instance stops or dies, stays pending in the store and the
/// sweeper finishes it after <c>GameServer:Outbox:MinAgeSeconds</c>.
/// </summary>
public sealed class ReceiptFinisher : BackgroundService
{
    /// <summary>Concurrent finishes of one instance: each is two key-value operations on one receipt.</summary>
    internal const int WorkerCount = 4;

    private const string DroppedFull = "full";
    private const string DroppedStopping = "stopping";

    /// <summary>How long <see cref="StopAsync"/> lets the workers empty the queue before it cancels them.</summary>
    private static readonly TimeSpan StopDrainTime = TimeSpan.FromSeconds(2);

    private readonly IOutboxRelay _relay;
    private readonly PlatformMetrics _metrics;
    private readonly ILogger<ReceiptFinisher> _logger;
    private readonly Channel<QueuedReceipt>? _queue;
    private readonly Lock _gate = new();

    /// <summary>Receipts queued or being finished; guarded by <see cref="_gate"/>.</summary>
    private int _outstanding;

    /// <summary>Completed when <see cref="_outstanding"/> returns to 0; guarded by <see cref="_gate"/>.</summary>
    private TaskCompletionSource? _idle;

    /// <summary>Set by <see cref="StopAsync"/> before it closes the queue.</summary>
    private volatile bool _stopping;

    public ReceiptFinisher(IOutboxRelay relay, GameServerOptions options, PlatformMetrics metrics, ILogger<ReceiptFinisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _relay = relay;
        _metrics = metrics;
        _logger = logger;

        // An out-of-range capacity is a startup line of OutboxSettings.Validate; it must not also throw here, before that report.
        var capacity = Math.Min(options.Outbox.EffectiveFinishQueueCapacity(options.Store), OutboxSettings.MaxFinishQueueCapacity);
        if (capacity > 0)
        {
            _queue = Channel.CreateBounded<QueuedReceipt>(new BoundedChannelOptions(capacity)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = false,
                SingleWriter = false,
            });
        }
    }

    /// <summary>Receipts waiting in the queue (not those a worker is finishing).</summary>
    public int QueuedCount => _queue?.Reader.Count ?? 0;

    /// <summary>
    /// Finishes <paramref name="receipt"/>, which has no outbox entries, now (capacity 0) or hands it to the queue and returns. Never
    /// throws and never waits for room: a receipt the queue cannot take is counted and left to the sweeper.
    /// </summary>
    public Task FinishAsync(DocumentKey receiptKey, ReceiptDocument receipt)
    {
        if (_queue is null)
        {
            return _relay.TryRelayAsync(receiptKey, receipt, CancellationToken.None);
        }

        lock (_gate)
        {
            _outstanding++;
        }

        if (!_queue.Writer.TryWrite(new QueuedReceipt(receiptKey, receipt.ReceiptId, receipt.CommittedAt)))
        {
            Done();

            // TryWrite refuses for two reasons only: the queue is full, or StopAsync completed the writer.
            _metrics.OutboxFinishQueueDropped(_stopping ? DroppedStopping : DroppedFull);
        }

        return Task.CompletedTask;
    }

    /// <summary>Finishes what is queued now on the caller's thread and returns how many receipts it took (tests without a host).</summary>
    public async Task<int> DrainOnceAsync(CancellationToken cancellationToken)
    {
        var taken = 0;
        while (_queue is not null && !cancellationToken.IsCancellationRequested && _queue.Reader.TryRead(out var queued))
        {
            taken++;
            await FinishQueuedAsync(queued, cancellationToken);
        }

        return taken;
    }

    /// <summary>Completes when the queue is empty and no receipt is being finished (tests of a started host).</summary>
    public Task FlushAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_outstanding == 0)
            {
                return Task.CompletedTask;
            }

            _idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _idle.Task.WaitAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Closes the queue, gives the workers <see cref="StopDrainTime"/> to empty it, then cancels them. What is left stays pending
    /// in the store for the sweeper (of another instance, or of this one after its next start).
    /// </summary>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _stopping = true;
        _queue?.Writer.TryComplete();
        if (ExecuteTask is { IsCompleted: false } workers)
        {
            // WhenAny never throws: a cancelled delay (the host's own shutdown timeout) only ends the wait early.
            await Task.WhenAny(workers, Task.Delay(StopDrainTime, cancellationToken));
        }

        await base.StopAsync(cancellationToken);

        var left = 0;
        while (_queue is not null && _queue.Reader.TryRead(out _))
        {
            left++;
            Done();
        }

        if (left > 0)
        {
            _logger.LogInformation(
                "Receipt finisher stopped with {Count} receipts without outbox entries still queued; they stay pending and the sweeper finishes them.",
                left);
        }
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_queue is null)
        {
            return Task.CompletedTask;
        }

        var workers = new Task[WorkerCount];
        for (var i = 0; i < workers.Length; i++)
        {
            workers[i] = Task.Run(() => WorkAsync(_queue.Reader, stoppingToken), CancellationToken.None);
        }

        return Task.WhenAll(workers);
    }

    private async Task WorkAsync(ChannelReader<QueuedReceipt> reader, CancellationToken stoppingToken)
    {
        try
        {
            while (await reader.WaitToReadAsync(stoppingToken))
            {
                while (!stoppingToken.IsCancellationRequested && reader.TryRead(out var queued))
                {
                    await FinishQueuedAsync(queued, stoppingToken);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // StopAsync counts what is left.
        }
    }

    private async Task FinishQueuedAsync(QueuedReceipt queued, CancellationToken cancellationToken)
    {
        try
        {
            await _relay.TryFinishAsync(queued.Key, queued.ReceiptId, queued.CommittedAt, cancellationToken);
        }
        catch (Exception ex)
        {
            // The relay's contract is to never throw; a worker must outlive one that does (the receipt stays pending for the sweeper).
            _logger.LogError(ex, "Finishing receipt {ReceiptId} threw; the sweeper will retry.", queued.ReceiptId);
        }
        finally
        {
            Done();
        }
    }

    private void Done()
    {
        lock (_gate)
        {
            if (--_outstanding == 0 && _idle is { } idle)
            {
                _idle = null;
                idle.TrySetResult();
            }
        }
    }

    /// <summary>
    /// What finishing a receipt without entries reads (<see cref="IOutboxRelay.TryFinishAsync"/>), not the receipt: a queued
    /// <see cref="ReceiptDocument"/> would keep its result and aggregate list alive until a worker reaches it.
    /// </summary>
    private readonly record struct QueuedReceipt(DocumentKey Key, string ReceiptId, DateTimeOffset CommittedAt);
}
