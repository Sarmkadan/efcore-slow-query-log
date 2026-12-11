using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using EfCore.SlowQueryLog.Analysis;
using EfCore.SlowQueryLog.Reporting;
using Xunit;

namespace EfCore.SlowQueryLog.Tests;

/// <summary>
/// Tests for <see cref="SlowQueryReportWriter"/>.
/// </summary>
public class SlowQueryReportWriterTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "slowquery-report-" + Guid.NewGuid().ToString("N"));

    public SlowQueryReportWriterTests()
    {
        Directory.CreateDirectory(_directory);
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private static SlowQuerySample Sample(int ms, string sql = "SELECT 1") => new()
    {
        Sql = sql,
        Duration = TimeSpan.FromMilliseconds(ms),
        CapturedAt = DateTimeOffset.UtcNow,
    };

    private static SlowQueryRanking PopulatedRanking()
    {
        var ranking = new SlowQueryRanking(10);
        ranking.Add(Sample(100, "SELECT 1"));
        ranking.Add(Sample(300, "SELECT 1"));
        ranking.Add(Sample(250, "SELECT 2"));
        return ranking;
    }

    private string TargetPath(string name = "report.json") => Path.Combine(_directory, name);

    private IReadOnlyList<string> TempFiles() =>
        Directory.GetFiles(_directory).Where(f => f.EndsWith(".tmp", StringComparison.Ordinal)).ToList();

    private static ReportEnvelope Deserialize(string json) =>
        JsonSerializer.Deserialize<ReportEnvelope>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;

    [Fact]
    public async Task WriteReportAsync_RoundTrip_DeserializesSamplesAndFingerprints()
    {
        string path = TargetPath();

        await SlowQueryReportWriter.WriteReportAsync(path, PopulatedRanking(), indented: true);

        ReportEnvelope report = Deserialize(await File.ReadAllTextAsync(path));
        Assert.Equal(3, report.Samples.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(300), report.Samples[0].Duration);
        Assert.Equal("SELECT 2", report.Samples[1].Sql);

        Assert.Equal(2, report.Fingerprints.Count);
        SlowQueryFingerprint select1 = report.Fingerprints.Single(f => f.Sql == "SELECT 1");
        Assert.Equal(2, select1.SampleCount);
        Assert.Equal(TimeSpan.FromMilliseconds(300), select1.MaxDuration);
        Assert.True(report.GeneratedAt > DateTimeOffset.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public void WriteReport_RoundTrip_DeserializesSamplesAndFingerprints()
    {
        string path = TargetPath();

        SlowQueryReportWriter.WriteReport(path, PopulatedRanking());

        ReportEnvelope report = Deserialize(File.ReadAllText(path));
        Assert.Equal(3, report.Samples.Count);
        Assert.Equal(2, report.Fingerprints.Count);
    }

    [Fact]
    public void WriteReport_Stream_WritesJsonAndLeavesStreamOpen()
    {
        using var stream = new MemoryStream();

        SlowQueryReportWriter.WriteReport(stream, PopulatedRanking());

        Assert.True(stream.CanWrite);
        ReportEnvelope report = Deserialize(Encoding.UTF8.GetString(stream.ToArray()));
        Assert.Equal(3, report.Samples.Count);
        Assert.Equal(2, report.Fingerprints.Count);
    }

    [Fact]
    public async Task WriteReportAsync_OverwritesExistingFile_AndLeavesNoTempFiles()
    {
        string path = TargetPath();
        File.WriteAllText(path, "{\"stale\":true}");

        await SlowQueryReportWriter.WriteReportAsync(path, PopulatedRanking());

        string json = await File.ReadAllTextAsync(path);
        Assert.DoesNotContain("stale", json);
        Assert.Equal(3, Deserialize(json).Samples.Count);
        Assert.Empty(TempFiles());
    }

    [Fact]
    public void WriteReport_OverwritesExistingFile_AndLeavesNoTempFiles()
    {
        string path = TargetPath();
        File.WriteAllText(path, "not json at all");

        SlowQueryReportWriter.WriteReport(path, PopulatedRanking());

        Assert.Equal(3, Deserialize(File.ReadAllText(path)).Samples.Count);
        Assert.Empty(TempFiles());
    }

    [Fact]
    public async Task WriteReportAsync_Cancelled_ThrowsAndLeavesExistingFileUntouched()
    {
        string path = TargetPath();
        File.WriteAllText(path, "original");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => SlowQueryReportWriter.WriteReportAsync(path, PopulatedRanking(), ct: cts.Token));

        Assert.Equal("original", File.ReadAllText(path));
        Assert.Empty(TempFiles());
    }

    [Fact]
    public async Task WriteReportAsync_Cancelled_DoesNotCreateTargetFile()
    {
        string path = TargetPath();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => SlowQueryReportWriter.WriteReportAsync(path, PopulatedRanking(), ct: cts.Token));

        Assert.False(File.Exists(path));
        Assert.Empty(TempFiles());
    }

    [Fact]
    public void WriteReport_DirectoryTarget_ThrowsArgumentException()
    {
        var ex = Assert.Throws<ArgumentException>(() => SlowQueryReportWriter.WriteReport(_directory, PopulatedRanking()));

        Assert.Equal("filePath", ex.ParamName);
        Assert.Empty(TempFiles());
    }

    [Fact]
    public async Task WriteReportAsync_DirectoryTarget_ThrowsArgumentException()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => SlowQueryReportWriter.WriteReportAsync(_directory, PopulatedRanking()));

        Assert.Equal("filePath", ex.ParamName);
        Assert.Empty(TempFiles());
    }

    [Fact]
    public void WriteReport_UnsupportedRanking_ThrowsAndWritesNothing()
    {
        string path = TargetPath();

        Assert.Throws<ArgumentException>(() => SlowQueryReportWriter.WriteReport(path, new UnsupportedRanking()));

        Assert.False(File.Exists(path));
        Assert.Empty(TempFiles());
    }

    [Fact]
    public async Task WriteReportAsync_NullRanking_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => SlowQueryReportWriter.WriteReportAsync(TargetPath(), null!));
    }

    [Fact]
    public void WriteReport_NullFilePath_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => SlowQueryReportWriter.WriteReport((string)null!, PopulatedRanking()));
    }

    [Fact]
    public void WriteReport_NullStream_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => SlowQueryReportWriter.WriteReport((Stream)null!, PopulatedRanking()));
    }

    /// <summary>
    /// Mirror of the serialized report shape, used to verify round-trip deserialization.
    /// </summary>
    private sealed class ReportEnvelope
    {
        public DateTimeOffset GeneratedAt { get; set; }

        public List<SlowQuerySample> Samples { get; set; } = new();

        public List<SlowQueryFingerprint> Fingerprints { get; set; } = new();
    }

    /// <summary>
    /// An <see cref="ISlowQueryRanking"/> that the writer does not know how to export.
    /// </summary>
    private sealed class UnsupportedRanking : ISlowQueryRanking
    {
        public void Record(SlowQuerySample sample) { }

        public IReadOnlyList<SlowQueryFingerprint> TopN(int count) => Array.Empty<SlowQueryFingerprint>();

        public void Clear() { }

        public int Count => 0;

        public TimeSpan TotalDuration => TimeSpan.Zero;

        public double AverageDurationMs => 0.0;

        public IEnumerable<IndexSuggestionAggregator.AggregatedIndexSuggestion> GetAllSuggestions() => Array.Empty<IndexSuggestionAggregator.AggregatedIndexSuggestion>();
    }
}
