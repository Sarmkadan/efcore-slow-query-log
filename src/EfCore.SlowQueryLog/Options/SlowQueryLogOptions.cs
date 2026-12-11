using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Microsoft.Extensions.Logging;

namespace EfCore.SlowQueryLog.Options;

/// <summary>
/// Selects which <see cref="Reporting.ISlowQueryRanking"/> implementation is used to rank captured
/// slow queries.
/// </summary>
public enum SlowQueryRankingMode
{
    /// <summary>
    /// Rank individual samples by exact SQL text, retaining the raw slowest samples
    /// (see <see cref="Reporting.SlowQueryRanking"/>). This is the default.
    /// </summary>
    Exact,

    /// <summary>
    /// Rank normalized SQL fingerprints (samples grouped by SQL text with aggregated statistics),
    /// see <see cref="Reporting.SlowQueryFingerprintRanking"/>.
    /// </summary>
    Fingerprint
}

/// <summary>
/// Configuration for the slow query interceptor.
/// </summary>
public sealed class SlowQueryLogOptions
{
    /// <summary>
    /// Commands whose execution takes at least this long are treated as slow.
    /// </summary>
    /// <remarks>Default value: 500ms.</remarks>
    public TimeSpan Threshold { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Per‑provider threshold overrides. The key is the provider's connection type name
    /// (e.g. <c>SqlConnection</c>, <c>SqliteConnection</c>). If a provider name is present
    /// in this dictionary its value is used instead of <see cref="Threshold"/>.
    /// </summary>
    /// <remarks>Default value: an empty dictionary.</remarks>
    public IDictionary<string, TimeSpan> ProviderThresholds { get; set; } = new Dictionary<string, TimeSpan>();

    /// <summary>
    /// Log level used when a slow query is reported.
    /// </summary>
    /// <remarks>Default value: <see cref="LogLevel.Warning"/>.</remarks>
    public LogLevel LogLevel { get; set; } = LogLevel.Warning;

    /// <summary>
    /// When true the parameter values are included in the logged SQL.
    /// </summary>
    /// <remarks>Default value: false.</remarks>
    public bool IncludeParameterValues { get; set; }

    /// <summary>
    /// When true the interceptor attempts to produce naive index suggestions by parsing
    /// the WHERE / JOIN / ORDER BY clauses of the offending SQL.
    /// </summary>
    /// <remarks>Default value: true.</remarks>
    public bool SuggestIndexes { get; set; } = true;

    /// <summary>
    /// How many of the slowest queries to retain in the in‑memory ranking.
    /// </summary>
    /// <remarks>Default value: 25.</remarks>
    public int RankingCapacity { get; set; } = 25;

    /// <summary>
    /// Selects which <see cref="Reporting.ISlowQueryRanking"/> implementation
    /// <see cref="Reporting.SlowQueryRankingFactory.Create"/> constructs for these options.
    /// </summary>
    /// <remarks>Default value: <see cref="SlowQueryRankingMode.Exact"/>.</remarks>
    public SlowQueryRankingMode RankingMode { get; set; } = SlowQueryRankingMode.Exact;

    /// <summary>
    /// Optional sink invoked for every slow query in addition to the logger. Useful for
    /// pushing samples to a dashboard or metrics pipeline.
    /// </summary>
    /// <remarks>Default value: null.</remarks>
    public Action<SlowQuerySample>? OnSlowQuery { get; set; }

    /// <summary>
    /// When true parameter values are redacted in captured samples. The
    /// parameter name and type are retained, but the value is replaced with '?'.
    /// When false the original behaviour (full value) is used.
    /// </summary>
    /// <remarks>Default value: true.</remarks>
    public bool RedactParameters { get; set; } = true;

    /// <summary>
    /// Fraction of slow queries (0.0 to 1.0) that are captured. Sampling is applied after
    /// <see cref="Threshold"/> and counts all slow queries globally, in arrival order, not per SQL text:
    /// the n-th slow query is captured when floor(n × rate) increases, so 0.5 captures every second
    /// slow query. Identical SQL is therefore not guaranteed to be captured, and a rare statement can be
    /// skipped while a frequent one is kept. Sampling state is a single counter, so memory does not grow
    /// with the number of distinct SQL strings. Values outside 0.0 to 1.0 are rejected by validation.
    /// </summary>
    /// <remarks>Default value: 1.0.</remarks>
    public double SamplingRate { get; set; } = 1.0;

    /// <summary>
    /// Maximum number of slow query samples to retain in memory. When this limit is reached,
    /// the oldest samples are evicted using a ring-buffer strategy to prevent unbounded memory growth.
    /// This is separate from <see cref="RankingCapacity"/> which controls
    /// the size of the ranked results displayed in reports.
    /// </summary>
    /// <remarks>Default value: 1000.</remarks>
    public int MaxSamples { get; set; } = 1000;

    /// <summary>
    /// When true, commands that fail (<c>CommandFailed</c> / <c>CommandFailedAsync</c>) are captured as samples
    /// with <see cref="SlowQuerySample.Failed"/> set, provided they reach <see cref="Threshold"/>. When false they
    /// are ignored. The interceptor never writes an error log entry for failures; EF Core already logs them.
    /// </summary>
    /// <remarks>Default value: true.</remarks>
    public bool CaptureFailedCommands { get; set; } = true;

    /// <summary>
    /// Maximum number of index suggestions to analyze per minute using a token-bucket algorithm.
    /// When this limit is reached, additional slow queries will not have index suggestions generated
    /// until the bucket refills. Set to 0 for unlimited analysis (not recommended for production).
    /// </summary>
    /// <remarks>Default value: 1000.</remarks>
    public int MaxAnalysesPerMinute { get; set; } = 1000;

    /// <summary>
    /// When true, SQL text is queued for background analysis of index suggestions.
    /// The analysis runs off the hot path on a bounded channel, and samples are dropped
    /// when the channel is full. This prevents the interceptor from becoming a bottleneck
    /// during query execution. When false, analysis runs synchronously on the calling thread.
    /// </summary>
    /// <remarks>
    /// Default value: false. Background results are not yet attached to captured samples, so
    /// enabling this option currently leaves <see cref="SlowQuerySample.Suggestions"/> empty.
    /// </remarks>
    public bool AnalyzeOnBackgroundThread { get; set; } = false;

    /// <summary>
    /// Bounded channel capacity for background analysis queue. When the channel is full,
    /// new samples are dropped. This prevents unbounded memory growth during spikes in slow queries.
    /// </summary>
    /// <remarks>Default value: 1000.</remarks>
    public int BackgroundQueueCapacity { get; set; } = 1000;

    /// <summary>
    /// Returns a concise, informative string representation of the current options.
    /// </summary>
    /// <returns>A string representation of the options.</returns>
    public override string ToString() => $"SlowQueryLogOptions {{ Threshold = {Threshold}, ProviderThresholds = {ProviderThresholds}, LogLevel = {LogLevel}, IncludeParameterValues = {IncludeParameterValues}, SuggestIndexes = {SuggestIndexes}, RankingCapacity = {RankingCapacity} }}";

    internal void Validate()
    {
        if (Threshold <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(Threshold), "Threshold must be positive.");

        if (RankingCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(RankingCapacity), "RankingCapacity must be positive.");

        if (MaxSamples <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxSamples), "MaxSamples must be positive.");

        if (MaxAnalysesPerMinute < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxAnalysesPerMinute), "MaxAnalysesPerMinute must be non-negative.");

        if (BackgroundQueueCapacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(BackgroundQueueCapacity), "BackgroundQueueCapacity must be positive.");

        if (SamplingRate < 0.0 || SamplingRate > 1.0)
            throw new ArgumentOutOfRangeException(nameof(SamplingRate), "SamplingRate must be between 0.0 and 1.0.");

        if (ProviderThresholds == null)
            return; // nothing to validate

        foreach (var kvp in ProviderThresholds)
        {
            if (string.IsNullOrWhiteSpace(kvp.Key))
                throw new ArgumentException("Provider name in ProviderThresholds cannot be null or whitespace.", nameof(ProviderThresholds));

            if (kvp.Value <= TimeSpan.Zero)
                throw new ArgumentOutOfRangeException(nameof(ProviderThresholds), $"Threshold for provider '{kvp.Key}' must be positive.");
        }
    }
}
