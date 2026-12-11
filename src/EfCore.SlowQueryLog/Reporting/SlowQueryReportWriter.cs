using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace EfCore.SlowQueryLog.Reporting;

/// <summary>
/// Writes a JSON report containing the collected slow‑query samples and their aggregated fingerprint data.
/// </summary>
public static class SlowQueryReportWriter
{
    /// <summary>
    /// Writes a JSON file that contains the current samples and fingerprint aggregates from the provided ranking.
    /// </summary>
    /// <remarks>
    /// The report is serialized to a temporary file in the same directory as <paramref name="filePath"/>
    /// (named <c>.&lt;file name&gt;.&lt;guid&gt;.tmp</c>) and then moved over the target, so readers never see a
    /// partially written file. An existing file at the target is replaced. The temporary file is deleted if
    /// writing fails. <paramref name="filePath"/> is resolved with <see cref="Path.GetFullPath(string)"/> and is
    /// trusted input; it is not confined to a base directory.
    /// <see cref="SlowQueryFingerprintRanking"/> does not retain individual samples, so its report has an empty
    /// <c>samples</c> array.
    /// </remarks>
    /// <param name="filePath">The destination file path. Must name a file, not a directory.</param>
    /// <param name="ranking">The <see cref="ISlowQueryRanking"/> whose data should be exported. Only <see cref="SlowQueryRanking"/> and <see cref="SlowQueryFingerprintRanking"/> are supported.</param>
    /// <param name="indented">Whether to format the JSON with indentation.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="filePath"/> or <paramref name="ranking"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="filePath"/> names an existing directory, or if <paramref name="ranking"/> is not a supported implementation.</exception>
    /// <exception cref="IOException">Thrown if the file cannot be written or moved into place.</exception>
    public static void WriteReport(string filePath, ISlowQueryRanking ranking, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(ranking);

        string fullPath = ResolveFilePath(filePath);
        var report = CreateReport(ranking);
        var options = CreateOptions(indented);

        string tempPath = CreateTempPath(fullPath);
        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, report, options);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Asynchronously writes a JSON file that contains the current samples and fingerprint aggregates from the provided ranking.
    /// </summary>
    /// <remarks>
    /// Uses the same temporary-file-and-move strategy as <see cref="WriteReport(string, ISlowQueryRanking, bool)"/>.
    /// Serialization streams directly to the temporary file. If <paramref name="ct"/> is cancelled, the temporary
    /// file is deleted and the target is left unchanged.
    /// </remarks>
    /// <param name="filePath">The destination file path. Must name a file, not a directory.</param>
    /// <param name="ranking">The <see cref="ISlowQueryRanking"/> whose data should be exported. Only <see cref="SlowQueryRanking"/> and <see cref="SlowQueryFingerprintRanking"/> are supported.</param>
    /// <param name="indented">Whether to format the JSON with indentation.</param>
    /// <param name="ct">A token that cancels the write.</param>
    /// <returns>A task that completes when the report has been moved into place.</returns>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="filePath"/> or <paramref name="ranking"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="filePath"/> names an existing directory, or if <paramref name="ranking"/> is not a supported implementation.</exception>
    /// <exception cref="IOException">Thrown if the file cannot be written or moved into place.</exception>
    /// <exception cref="OperationCanceledException">Thrown if <paramref name="ct"/> is cancelled before the report is moved into place.</exception>
    public static async Task WriteReportAsync(string filePath, ISlowQueryRanking ranking, bool indented = false, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(filePath);
        ArgumentNullException.ThrowIfNull(ranking);
        ct.ThrowIfCancellationRequested();

        string fullPath = ResolveFilePath(filePath);
        var report = CreateReport(ranking);
        var options = CreateOptions(indented);

        string tempPath = CreateTempPath(fullPath);
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 4096, FileOptions.Asynchronous))
            {
                await JsonSerializer.SerializeAsync(stream, report, options, ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>
    /// Writes the JSON report to a caller-owned stream.
    /// </summary>
    /// <remarks>
    /// The stream is neither closed nor disposed. Output is written starting at the stream's current position.
    /// Unlike the file overloads, there is no temporary file, so a failure can leave partial output in the stream.
    /// </remarks>
    /// <param name="stream">The writable stream to receive the JSON report.</param>
    /// <param name="ranking">The <see cref="ISlowQueryRanking"/> whose data should be exported. Only <see cref="SlowQueryRanking"/> and <see cref="SlowQueryFingerprintRanking"/> are supported.</param>
    /// <param name="indented">Whether to format the JSON with indentation.</param>
    /// <exception cref="ArgumentNullException">Thrown if <paramref name="stream"/> or <paramref name="ranking"/> is null.</exception>
    /// <exception cref="ArgumentException">Thrown if <paramref name="ranking"/> is not a supported implementation.</exception>
    /// <exception cref="NotSupportedException">Thrown if <paramref name="stream"/> is not writable.</exception>
    public static void WriteReport(Stream stream, ISlowQueryRanking ranking, bool indented = false)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(ranking);

        JsonSerializer.Serialize(stream, CreateReport(ranking), CreateOptions(indented));
    }

    private static ReportDto CreateReport(ISlowQueryRanking ranking)
    {
        if (ranking is not (SlowQueryRanking or SlowQueryFingerprintRanking))
        {
            throw new ArgumentException(
                $"Unsupported ranking type '{ranking.GetType().FullName}'. Only SlowQueryRanking and SlowQueryFingerprintRanking can be exported.",
                nameof(ranking));
        }

        return new ReportDto
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Samples = GetSamples(ranking),
            Fingerprints = GetFingerprints(ranking)
        };
    }

    private static JsonSerializerOptions CreateOptions(bool indented) => new()
    {
        WriteIndented = indented,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static string ResolveFilePath(string filePath)
    {
        string fullPath = Path.GetFullPath(filePath);
        if (Directory.Exists(fullPath))
        {
            throw new ArgumentException($"Report path '{fullPath}' is a directory; provide a file path.", nameof(filePath));
        }

        return fullPath;
    }

    private static string CreateTempPath(string fullPath)
    {
        string directory = Path.GetDirectoryName(fullPath) ?? string.Empty;
        return Path.Combine(directory, "." + Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N") + ".tmp");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup; the original exception is rethrown by the caller.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup; the original exception is rethrown by the caller.
        }
    }

    private static IReadOnlyList<SlowQuerySample> GetSamples(ISlowQueryRanking ranking)
    {
        // SlowQueryFingerprintRanking doesn't retain individual samples, so return empty list
        if (ranking is SlowQueryRanking exactRanking)
        {
            return exactRanking.Snapshot();
        }

        return Array.Empty<SlowQuerySample>();
    }

    private static IReadOnlyList<SlowQueryFingerprint> GetFingerprints(ISlowQueryRanking ranking)
    {
        // SlowQueryFingerprintRanking already has fingerprints directly
        if (ranking is SlowQueryFingerprintRanking fingerprintRanking)
        {
            return fingerprintRanking.Snapshot();
        }

        // For SlowQueryRanking, compute fingerprints from samples
        if (ranking is SlowQueryRanking exactRanking)
        {
            return exactRanking.GetFingerprints();
        }

        return Array.Empty<SlowQueryFingerprint>();
    }

    private sealed class ReportDto
    {
        public DateTimeOffset GeneratedAt { get; set; }

        public IReadOnlyList<SlowQuerySample> Samples { get; set; } = Array.Empty<SlowQuerySample>();

        public IReadOnlyList<SlowQueryFingerprint> Fingerprints { get; set; } = Array.Empty<SlowQueryFingerprint>();
    }
}
