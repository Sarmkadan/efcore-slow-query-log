using System.Threading.Channels;
using EfCore.SlowQueryLog.Options;
using EfCore.SlowQueryLog.Reporting;
using Microsoft.Extensions.Logging;

namespace EfCore.SlowQueryLog.Analysis;

/// <summary>
/// Background service that analyzes SQL for index suggestions using a bounded queue.
/// Limits analysis to <see cref="SlowQueryLogOptions.MaxAnalysesPerMinute"/> per fixed one-minute window.
/// </summary>
internal sealed class IndexSuggestionBackgroundAnalyzer : IDisposable
{
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);

    private readonly SlowQueryLogOptions _options;
    private readonly SlowQueryRanking _ranking;
    private readonly ILogger? _logger;
    private readonly TimeProvider _timeProvider;
    private readonly Channel<(string Sql, TimeSpan Duration)> _analysisQueue;

    private readonly CancellationTokenSource _cts = new();
    private readonly object _rateLimitLock = new();
    private readonly TimeSpan _shutdownTimeout = TimeSpan.FromSeconds(1);
    private Task? _processingTask;
    private int _disposed;
    private int _analysesInWindow;
    private DateTimeOffset _windowStart;

    public IndexSuggestionBackgroundAnalyzer(
        SlowQueryLogOptions options,
        SlowQueryRanking ranking,
        ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _ranking = ranking ?? throw new ArgumentNullException(nameof(ranking));
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _windowStart = _timeProvider.GetUtcNow();

        // Create bounded channel - drops items when full
        _analysisQueue = Channel.CreateBounded<(string Sql, TimeSpan Duration)>(
            new BoundedChannelOptions(_options.BackgroundQueueCapacity)
            {
                FullMode = BoundedChannelFullMode.DropWrite,
                SingleReader = true,
                SingleWriter = false
            });

        // Start background processing if enabled
        if (_options.AnalyzeOnBackgroundThread)
        {
            _processingTask = Task.Run(ProcessQueueAsync);
        }
    }

    /// <summary>
    /// Queues SQL text for background analysis. Returns true if queued, false if dropped.
    /// Suggestions produced later are added to the ranking's aggregator with the given duration.
    /// </summary>
    public bool TryQueue(string sql, TimeSpan duration)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return false;

        // Check rate limiting first
        if (!CanAnalyze())
        {
            _logger?.LogDebug("Index suggestion analysis rate limit reached, dropping sample");
            return false;
        }

        // Try to write to channel (drops if full)
        return _analysisQueue.Writer.TryWrite((sql, duration));
    }

    private bool CanAnalyze()
    {
        // If unlimited, always allow
        if (_options.MaxAnalysesPerMinute <= 0)
            return true;

        lock (_rateLimitLock)
        {
            var now = _timeProvider.GetUtcNow();

            if (now - _windowStart >= RateLimitWindow)
            {
                _windowStart = now;
                _analysesInWindow = 0;
            }

            if (_analysesInWindow >= _options.MaxAnalysesPerMinute)
                return false;

            _analysesInWindow++;
            return true;
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            var analyzer = new IndexSuggestionAnalyzer();
            var reader = _analysisQueue.Reader;

            await foreach (var (sql, duration) in reader.ReadAllAsync(_cts.Token))
            {
                try
                {
                    // Perform the expensive analysis and feed the result into the ranking's aggregator
                    var suggestions = analyzer.Analyze(sql);
                    _ranking.AddSuggestions(suggestions, duration);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "Error analyzing SQL for index suggestions: {Sql}", sql.Substring(0, Math.Min(sql.Length, 100)));
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Background index suggestion analyzer failed");
        }
    }


    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        // Completing the writer first makes TryQueue return false from here on.
        _analysisQueue.Writer.TryComplete();
        _cts.Cancel();

        // Wait briefly so the worker stops using the token before it is disposed.
        _processingTask?.Wait(_shutdownTimeout);
        _cts.Dispose();
    }
}