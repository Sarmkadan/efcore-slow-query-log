using System;
using System.Buffers;
using System.Data.Common;
using System.Globalization;
using System.Text;
using EfCore.SlowQueryLog.Analysis;
using EfCore.SlowQueryLog.Options;
using EfCore.SlowQueryLog.Reporting;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace EfCore.SlowQueryLog.Interception;

/// <summary>
/// An <see cref="IDbCommandInterceptor"/> that measures every executed command and, when it exceeds the configured threshold,
/// logs the generated SQL together with a ranked summary and naive index suggestions.
/// </summary>
public sealed class SlowQueryInterceptor : DbCommandInterceptor, IDisposable
{
    private readonly SlowQueryLogOptions _options;
    private readonly ILogger<SlowQueryInterceptor> _logger;
    private readonly IndexSuggestionAnalyzer _syncAnalyzer;
    private readonly IndexSuggestionBackgroundAnalyzer? _backgroundAnalyzer;
    private long _slowQueryCounter;
    // Copy-on-write: writers replace the whole array under _exclusionLock, readers in Capture take a snapshot without locking.
    private string[] _excludedSqlFragments = { "__EFMigrationsHistory" };
    private readonly object _exclusionLock = new();

    public SlowQueryInterceptor(
        SlowQueryLogOptions options,
        ILogger<SlowQueryInterceptor>? logger = null,
        SlowQueryRanking? ranking = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _options.Validate();
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<SlowQueryInterceptor>.Instance;
        Ranking = ranking ?? new SlowQueryRanking(_options.MaxSamples, _options.RankingCapacity);

        // Always create sync analyzer for cases where background analysis is disabled
        _syncAnalyzer = new IndexSuggestionAnalyzer();

        // Create background analyzer only if enabled
        if (_options.AnalyzeOnBackgroundThread)
        {
            _backgroundAnalyzer = new IndexSuggestionBackgroundAnalyzer(_options, Ranking, logger);
        }
    }

    /// <summary>The live ranking of slow queries, exposed for reporting / dashboards.</summary>
    public SlowQueryRanking Ranking { get; }

    /// <summary>Gets the SQL fragments that are excluded from slow-query capture.</summary>
    public IReadOnlyList<string> ExcludedSqlFragments => Volatile.Read(ref _excludedSqlFragments);

    /// <summary>
    /// Excludes commands containing any of the supplied SQL fragments, using a case-insensitive comparison.
    /// </summary>
    /// <param name="fragments">The SQL fragments to exclude. Null and empty entries are ignored.</param>
    /// <returns>This interceptor, enabling fluent configuration.</returns>
    /// <example>
    /// <code>
    /// var interceptor = new SlowQueryInterceptor(options)
    ///     .ExcludeSqlContaining("SELECT 1", "HealthCheck");
    /// </code>
    /// </example>
    /// <exception cref="ArgumentNullException"><paramref name="fragments"/> is <see langword="null"/>.</exception>
    public SlowQueryInterceptor ExcludeSqlContaining(params string[] fragments)
    {
        ArgumentNullException.ThrowIfNull(fragments);

        lock (_exclusionLock)
        {
            var current = _excludedSqlFragments;
            var updated = new List<string>(current.Length + fragments.Length);
            updated.AddRange(current);

            foreach (var fragment in fragments)
            {
                if (!string.IsNullOrEmpty(fragment))
                    updated.Add(fragment);
            }

            Volatile.Write(ref _excludedSqlFragments, updated.ToArray());
        }

        return this;
    }

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("ReaderExecuted called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return CaptureAndProceed(
            command,
            eventData.Duration,
            () => base.ReaderExecuted(command, eventData, result));
    }

    public override async ValueTask<DbDataReader> ReaderExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("ReaderExecutedAsync called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return await CaptureAndProceedAsync(
            command,
            eventData.Duration,
            () => base.ReaderExecutedAsync(command, eventData, result, cancellationToken));
    }

    public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("NonQueryExecuted called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return CaptureAndProceed(
            command,
            eventData.Duration,
            () => base.NonQueryExecuted(command, eventData, result));
    }

    public override async ValueTask<int> NonQueryExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("NonQueryExecutedAsync called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return await CaptureAndProceedAsync(
            command,
            eventData.Duration,
            () => base.NonQueryExecutedAsync(command, eventData, result, cancellationToken));
    }

    public override object? ScalarExecuted(DbCommand command, CommandExecutedEventData eventData, object? result)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("ScalarExecuted called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return CaptureAndProceed(
            command,
            eventData.Duration,
            () => base.ScalarExecuted(command, eventData, result));
    }

    public override async ValueTask<object?> ScalarExecutedAsync(
        DbCommand command, CommandExecutedEventData eventData, object? result, CancellationToken cancellationToken = default)
    {
        if (_logger.IsEnabled(LogLevel.Trace))
            _logger.LogTrace("ScalarExecutedAsync called with {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        return await CaptureAndProceedAsync(
            command,
            eventData.Duration,
            () => base.ScalarExecutedAsync(command, eventData, result, cancellationToken));
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        _logger.LogError(eventData.Exception, "Failed to {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        CaptureAndProceed(
            command,
            eventData.Duration,
            () => base.CommandFailed(command, eventData));
    }

    public override async Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        _logger.LogError(eventData.Exception, "Failed to {CommandText}", command.CommandText.Substring(0, Math.Min(100, command.CommandText.Length)));
        await CaptureAndProceedAsync(
            command,
            eventData.Duration,
            () => base.CommandFailedAsync(command, eventData, cancellationToken));
    }

    /// <summary>
    /// Stops background index analysis and waits up to one second for the worker to exit.
    /// Commands captured afterwards are still ranked, but no longer get background suggestions.
    /// Safe to call more than once.
    /// </summary>
    public void Dispose()
    {
        _backgroundAnalyzer?.Dispose();
    }

    /// <summary>
    /// Core capture path. Public so it can be exercised directly from tests without a
    /// live database connection.
    /// </summary>
    /// <exception cref="ArgumentNullException"><paramref name="command"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duration"/> is negative.</exception>
    public SlowQuerySample? Capture(DbCommand command, TimeSpan duration)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);

        var commandText = command.CommandText ?? string.Empty;

        var excludedFragments = Volatile.Read(ref _excludedSqlFragments);
        foreach (var fragment in excludedFragments)
        {
            if (commandText.Contains(fragment, StringComparison.OrdinalIgnoreCase))
                return null;
        }

        // Determine the effective threshold, taking per‑provider overrides into account.
        var effectiveThreshold = GetEffectiveThreshold(command);

        if (duration < effectiveThreshold)
            return null;

        // Apply sampling if configured
        if (!ShouldSample())
        {
            _logger.LogDebug("Slow query sampling skipped for: {CommandText}", commandText.Substring(0, Math.Min(100, commandText.Length)));
            return null;
        }

        // Generate index suggestions (either synchronously or via background analysis)
        IReadOnlyList<IndexSuggestion> suggestions = Array.Empty<IndexSuggestion>();
        if (_options.SuggestIndexes)
        {
            if (_options.AnalyzeOnBackgroundThread && _backgroundAnalyzer != null)
            {
                // Queue for background analysis - the sample keeps empty suggestions, and the
                // analyzer adds its result to Ranking's suggestion aggregator when it finishes
                _backgroundAnalyzer.TryQueue(commandText, duration);
            }
            else
            {
                // Synchronous analysis (original behavior)
                suggestions = _syncAnalyzer.Analyze(commandText);
            }
        }

        // Create sample with suggestions
        var sample = new SlowQuerySample
        {
            Sql = commandText,
            Duration = duration,
            CapturedAt = DateTimeOffset.UtcNow,
            Parameters = _options.IncludeParameterValues ? FormatParameters(command, _options.RedactParameters) : null,
            Suggestions = suggestions,
        };

        Ranking.Add(sample);
        Report(sample);
        try
        {
            _options.OnSlowQuery?.Invoke(sample);
        }
        catch
        {
            // Exceptions in the callback must not break query execution
        }

        return sample;
    }

    // Shared helper for synchronous paths
    private T CaptureAndProceed<T>(DbCommand command, TimeSpan duration, Func<T> baseCall)
    {
        Capture(command, duration);
        return baseCall();
    }

    // Shared helper for asynchronous paths returning ValueTask<T>
    private async ValueTask<T> CaptureAndProceedAsync<T>(DbCommand command, TimeSpan duration, Func<ValueTask<T>> baseCall)
    {
        Capture(command, duration);
        return await baseCall();
    }

    // Shared helper for void synchronous paths
    private void CaptureAndProceed(DbCommand command, TimeSpan duration, Action baseCall)
    {
        Capture(command, duration);
        baseCall();
    }

    // Shared helper for async Task paths
    private async Task CaptureAndProceedAsync(DbCommand command, TimeSpan duration, Func<Task> baseCall)
    {
        Capture(command, duration);
        await baseCall();
    }

    /// <summary>
    /// Determines whether this slow query should be sampled based on SamplingRate.
    /// Uses one global counter, so the state is constant regardless of how many distinct SQL strings occur.
    /// </summary>
    private bool ShouldSample()
    {
        // If sampling rate is 1.0, always sample
        if (_options.SamplingRate >= 1.0)
            return true;

        // If sampling rate is 0.0, never sample
        if (_options.SamplingRate <= 0.0)
            return false;

        // The n-th slow query is captured when floor(n * rate) advances past floor((n - 1) * rate).
        // This captures exactly floor(n * rate) of the first n slow queries, with no drift.
        var n = Interlocked.Increment(ref _slowQueryCounter);
        var rate = _options.SamplingRate;
        return Math.Floor(n * rate) > Math.Floor((n - 1) * rate);
    }

    private TimeSpan GetEffectiveThreshold(DbCommand command)
    {
        // Use the connection type name as the provider identifier.
        var providerName = command?.Connection?.GetType().Name ?? string.Empty;

        if (_options.ProviderThresholds != null &&
            _options.ProviderThresholds.TryGetValue(providerName, out var providerThreshold))
        {
            return providerThreshold;
        }

        return _options.Threshold;
    }

    private void Report(SlowQuerySample sample)
    {
        if (!_logger.IsEnabled(_options.LogLevel))
            return;

        _logger.Log(
            _options.LogLevel,
            "Slow query detected: {DurationMs}ms SQL: {Sql} Parameters: {Parameters} Suggestions: {SuggestionCount}",
            Math.Round(sample.Duration.TotalMilliseconds, 1),
            sample.Sql.Trim(),
            sample.Parameters ?? "(none)",
            sample.Suggestions.Count);

        if (sample.Suggestions.Count > 0)
        {
            _logger.Log(
                _options.LogLevel,
                "Slow query index suggestions: {Suggestions}",
                string.Join(Environment.NewLine, sample.Suggestions.Select(suggestion => suggestion.ToSqlHint())));
        }
    }

    private static string FormatParameters(DbCommand command, bool redact)
    {
        // Use optimized version to minimize allocations
        return FormatParametersOptimized(command, redact);
    }

    /// <summary>
    /// Optimized parameter formatting that minimizes allocations by using ArrayPool and avoiding intermediate strings.
    /// </summary>
    private static string FormatParametersOptimized(DbCommand command, bool redact)
    {
        if (command.Parameters.Count == 0)
            return "(none)";

        // Use ArrayPool to avoid allocations for the parts list
        var rentedArray = ArrayPool<string>.Shared.Rent(command.Parameters.Count);
        var count = 0;
        var totalLength = 0;

        try
        {
            foreach (DbParameter p in command.Parameters)
            {
                if (redact)
                {
                    // Keep name and type, replace value with '?'
                    var typeInfo = p.DbType.ToString();
                    var part = $"{p.ParameterName} ({typeInfo})=?";
                    rentedArray[count] = part;
                    totalLength += part.Length;
                }
                else
                {
                    var part = $"{p.ParameterName}={FormatValue(p.Value)}";
                    rentedArray[count] = part;
                    totalLength += part.Length;
                }
                count++;
            }

            // Allocate exactly what we need
            if (count == 0)
                return "(none)";

            var result = new StringBuilder(totalLength + (count - 1) * 2); // +2 for ", " separator
            result.Append(rentedArray[0]);

            for (var i = 1; i < count; i++)
            {
                result.Append(", ");
                result.Append(rentedArray[i]);
            }

            return result.ToString();
        }
        finally
        {
            ArrayPool<string>.Shared.Return(rentedArray);
        }
    }

    /// <summary>
    /// Formats a parameter value independently of the current culture: DBNull becomes NULL, dates use ISO-8601,
    /// numbers use the invariant culture and byte arrays are shown as their length.
    /// </summary>
    private static string FormatValue(object? value)
    {
        switch (value)
        {
            case null:
            case DBNull:
                return "NULL";
            case string s:
                return s;
            case byte[] bytes:
                return $"byte[{bytes.Length}]";
            case DateTime dateTime:
                return dateTime.ToString("O", CultureInfo.InvariantCulture);
            case DateTimeOffset dateTimeOffset:
                return dateTimeOffset.ToString("O", CultureInfo.InvariantCulture);
            case IFormattable formattable:
                return formattable.ToString(null, CultureInfo.InvariantCulture);
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }
}
