using System.Reflection;
using EfCore.SlowQueryLog.Options;
using EfCore.SlowQueryLog.Reporting;
using Xunit;

namespace EfCore.SlowQueryLog.Tests;

/// <summary>
/// Unit tests for the rate limiting in the internal IndexSuggestionBackgroundAnalyzer, driven by a fake clock.
/// The analyzer is reached by reflection because it is internal and the library exposes no InternalsVisibleTo.
/// </summary>
public class IndexSuggestionBackgroundAnalyzerTests
{
    /// <summary>
    /// Tests that exactly MaxAnalysesPerMinute samples are queued within a window, the next one is rejected,
    /// and the allowance is restored once the window has elapsed.
    /// </summary>
    [Fact]
    public void TryQueue_allows_max_per_minute_then_restores_after_window()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var analyzer = CreateAnalyzer(maxPerMinute: 3, clock);

        Assert.True(analyzer.TryQueue("SELECT 1", TimeSpan.FromMilliseconds(600)));
        Assert.True(analyzer.TryQueue("SELECT 2", TimeSpan.FromMilliseconds(600)));
        Assert.True(analyzer.TryQueue("SELECT 3", TimeSpan.FromMilliseconds(600)));
        Assert.False(analyzer.TryQueue("SELECT 4", TimeSpan.FromMilliseconds(600)));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.False(analyzer.TryQueue("SELECT 5", TimeSpan.FromMilliseconds(600)));

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.True(analyzer.TryQueue("SELECT 6", TimeSpan.FromMilliseconds(600)));
        Assert.True(analyzer.TryQueue("SELECT 7", TimeSpan.FromMilliseconds(600)));
        Assert.True(analyzer.TryQueue("SELECT 8", TimeSpan.FromMilliseconds(600)));
        Assert.False(analyzer.TryQueue("SELECT 9", TimeSpan.FromMilliseconds(600)));
    }

    /// <summary>
    /// Tests that the window is anchored to its start time rather than the calendar minute, so crossing
    /// a calendar-minute boundary does not grant a fresh allowance.
    /// </summary>
    [Fact]
    public void TryQueue_does_not_reset_when_calendar_minute_rolls_over()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 50, TimeSpan.Zero));
        using var analyzer = CreateAnalyzer(maxPerMinute: 2, clock);

        Assert.True(analyzer.TryQueue("SELECT 1", TimeSpan.Zero));
        Assert.True(analyzer.TryQueue("SELECT 2", TimeSpan.Zero));

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.False(analyzer.TryQueue("SELECT 3", TimeSpan.Zero));
    }

    /// <summary>
    /// Tests that a limit of zero disables rate limiting entirely.
    /// </summary>
    [Fact]
    public void TryQueue_is_unlimited_when_max_per_minute_is_zero()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero));
        using var analyzer = CreateAnalyzer(maxPerMinute: 0, clock);

        for (var i = 0; i < 100; i++)
            Assert.True(analyzer.TryQueue($"SELECT {i}", TimeSpan.Zero));
    }

    private static AnalyzerHandle CreateAnalyzer(int maxPerMinute, TimeProvider clock)
    {
        var options = new SlowQueryLogOptions
        {
            MaxAnalysesPerMinute = maxPerMinute,
            AnalyzeOnBackgroundThread = false,
            BackgroundQueueCapacity = 100
        };
        return new AnalyzerHandle(options, new SlowQueryRanking(10), clock);
    }

    private sealed class AnalyzerHandle : IDisposable
    {
        private static readonly Type AnalyzerType = typeof(SlowQueryLogOptions).Assembly.GetType(
            "EfCore.SlowQueryLog.Analysis.IndexSuggestionBackgroundAnalyzer", throwOnError: true)!;

        private readonly IDisposable _analyzer;
        private readonly MethodInfo _tryQueue;

        public AnalyzerHandle(SlowQueryLogOptions options, SlowQueryRanking ranking, TimeProvider clock)
        {
            var ctor = AnalyzerType.GetConstructors().Single();
            _analyzer = (IDisposable)ctor.Invoke(new object?[] { options, ranking, null, clock });
            _tryQueue = AnalyzerType.GetMethod("TryQueue", new[] { typeof(string), typeof(TimeSpan) })!;
        }

        public bool TryQueue(string sql, TimeSpan duration) => (bool)_tryQueue.Invoke(_analyzer, new object[] { sql, duration })!;

        public void Dispose() => _analyzer.Dispose();
    }

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset start)
        {
            _utcNow = start;
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan by) => _utcNow += by;
    }
}
