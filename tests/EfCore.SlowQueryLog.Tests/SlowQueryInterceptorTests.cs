using EfCore.SlowQueryLog;
using EfCore.SlowQueryLog.Interception;
using System.Globalization;
using EfCore.SlowQueryLog.Options;
using Microsoft.Data.Sqlite;
using Xunit;

/// <summary>
/// Tests for the SlowQueryInterceptor class.
/// </summary>
public class SlowQueryInterceptorTests
{
	/// <summary>
	/// Creates a new SqliteCommand with the given SQL and parameters.
	/// </summary>
	/// <param name="sql">The SQL to execute.</param>
	/// <param name="ps">The parameters to add to the command.</param>
	/// <returns>A new SqliteCommand instance.</returns>
	private static SqliteCommand Command(string sql, params (string name, object value)[] ps)
	{
		var cmd = new SqliteCommand { CommandText = sql };
		foreach (var (name, value) in ps)
			cmd.Parameters.AddWithValue(name, value);
		// Initialize the connection so GetEffectiveThreshold can determine the provider
		cmd.Connection = new SqliteConnection("Data Source=:memory:");
		return cmd;
	}

	/// <summary>
	/// Verifies that a query below the threshold is not recorded.
	/// </summary>
	[Fact]
	public void Query_below_threshold_not_recorded()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(500),
		});

		var sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(100));

		Assert.Null(sample);
		Assert.Equal(0, interceptor.Ranking.Count);
	}

	/// <summary>
	/// Verifies that a query exactly at the threshold is recorded.
	/// </summary>
	[Fact]
	public void Query_at_threshold_is_recorded()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(100),
		});

		var sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(100));

		Assert.NotNull(sample);
		Assert.Equal(1, interceptor.Ranking.Count);
		Assert.Equal(TimeSpan.FromMilliseconds(100), sample!.Duration);
	}

	/// <summary>
	/// Verifies that a query above the threshold is recorded.
	/// </summary>
	[Fact]
	public void Query_above_threshold_is_recorded()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(100),
		});

		var sql = "SELECT [o].[Id] FROM [Orders] AS [o] WHERE [o].[Status] = @p0";
		var sample = interceptor.Capture(Command(sql), TimeSpan.FromMilliseconds(750));

		Assert.NotNull(sample);
		Assert.Equal(1, interceptor.Ranking.Count);
		Assert.Equal(TimeSpan.FromMilliseconds(750), sample!.Duration);
		Assert.Equal(sql, sample.Sql);
	}

	/// <summary>
	/// Verifies that the SQL field is populated in the captured sample.
	/// </summary>
	[Fact]
	public void Sample_sql_field_is_populated()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
		});

		var sql = "SELECT * FROM Customers WHERE Status = @status";
		var sample = interceptor.Capture(Command(sql), TimeSpan.FromMilliseconds(200));

		Assert.NotNull(sample);
		Assert.Equal(sql, sample!.Sql);
	}

	/// <summary>
	/// Verifies that the Duration field is populated in the captured sample.
	/// </summary>
	[Fact]
	public void Sample_duration_field_is_populated()
	{
		var duration = TimeSpan.FromMilliseconds(1234);
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
		});

		var sample = interceptor.Capture(Command("SELECT 1"), duration);

		Assert.NotNull(sample);
		Assert.Equal(duration, sample!.Duration);
	}

	/// <summary>
	/// Verifies that the CapturedAt field is populated in the captured sample.
	/// </summary>
	[Fact]
	public void Sample_captured_at_field_is_populated()
	{
		var before = DateTimeOffset.UtcNow.AddSeconds(-1);
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
		});

		var sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(200));

		Assert.NotNull(sample);
		Assert.InRange(sample!.CapturedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
	}

	/// <summary>
	/// Verifies that parameters are captured only when IncludeParameterValues is enabled.
	/// </summary>
	[Fact]
	public void Parameters_captured_only_when_enabled()
	{
		var withParams = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = true,
			RedactParameters = false,
		});
		var sample = withParams.Capture(Command("SELECT @p0", ("@p0", 42)), TimeSpan.FromMilliseconds(50));
		Assert.NotNull(sample!.Parameters);
		Assert.Contains("42", sample.Parameters);

		var noParams = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = false,
		});
		var sample2 = noParams.Capture(Command("SELECT @p0", ("@p0", 42)), TimeSpan.FromMilliseconds(50));
		Assert.Null(sample2!.Parameters);
	}

	/// <summary>
	/// Verifies that parameters are redacted when RedactParameters is enabled.
	/// </summary>
	[Fact]
	public void RedactParameters_works()
	{
		var redacted = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = true,
			RedactParameters = true,
		});
		var sample1 = redacted.Capture(Command("SELECT @p0", ("@p0", 42)), TimeSpan.FromMilliseconds(50));
		Assert.NotNull(sample1!.Parameters);
		Assert.Contains("=?", sample1.Parameters);
		Assert.DoesNotContain("42", sample1.Parameters);

		var notRedacted = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = true,
			RedactParameters = false,
		});
		var sample2 = notRedacted.Capture(Command("SELECT @p0", ("@p0", 42)), TimeSpan.FromMilliseconds(50));
		Assert.NotNull(sample2!.Parameters);
		Assert.Contains("42", sample2.Parameters);
		Assert.DoesNotContain("=?", sample2.Parameters);
	}

	/// <summary>
	/// Verifies that the OnSlowQuery callback is invoked by the SlowQueryInterceptor.
	/// </summary>
	[Fact]
	public void OnSlowQuery_callback_is_invoked()
	{
		SlowQuerySample? seen = null;
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			OnSlowQuery = s => seen = s,
		});

		interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(200));

		Assert.NotNull(seen);
	}

	/// <summary>
	/// Verifies that suggestions are disabled when SuggestIndexes is set to false.
	/// </summary>
	[Fact]
	public void Suggestions_disabled_produces_none()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			SuggestIndexes = false,
		});

		var sql = "SELECT * FROM [Orders] AS [o] WHERE [o].[Status] = @p0";
		var sample = interceptor.Capture(Command(sql), TimeSpan.FromMilliseconds(50));

		Assert.Empty(sample!.Suggestions);
	}

	/// <summary>
	/// Verifies that an invalid threshold throws an ArgumentOutOfRangeException.
	/// </summary>
	[Fact]
	public void Invalid_threshold_throws()
	{
		Assert.Throws<ArgumentOutOfRangeException>(() =>
			new SlowQueryInterceptor(new SlowQueryLogOptions { Threshold = TimeSpan.Zero }));
	}

	/// <summary>
	/// Verifies that exceptions in the OnSlowQuery callback do not break query execution.
	/// </summary>
	[Fact]
	public void OnSlowQuery_callback_exception_does_not_break_execution()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			OnSlowQuery = s => throw new InvalidOperationException("Callback failed")
		});

		// This should not throw even though the callback throws
		var sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(200));
		Assert.NotNull(sample);
	}

	/// <summary>
	/// Verifies that provider-specific thresholds override the default threshold.
	/// </summary>
	[Fact]
	public void Provider_specific_threshold_overrides_default()
	{
		var options = new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(100),
			ProviderThresholds = new Dictionary<string, TimeSpan> { ["SqliteConnection"] = TimeSpan.FromMilliseconds(500) }
		};
		var interceptor = new SlowQueryInterceptor(options);

		// Should use provider-specific threshold (500ms)
		var sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(200));
		Assert.Null(sample);

		// Should now be recorded with provider-specific threshold
		sample = interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(600));
		Assert.NotNull(sample);
	}

	/// <summary>
	/// Verifies that multiple slow queries are ranked correctly by duration.
	/// </summary>
	[Fact]
	public void Multiple_queries_ranked_by_duration()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			RankingCapacity = 5,
		});

		// Add queries in random order
		interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(500));
		interceptor.Capture(Command("SELECT 2"), TimeSpan.FromMilliseconds(200));
		interceptor.Capture(Command("SELECT 3"), TimeSpan.FromMilliseconds(1000));
		interceptor.Capture(Command("SELECT 4"), TimeSpan.FromMilliseconds(300));
		interceptor.Capture(Command("SELECT 5"), TimeSpan.FromMilliseconds(1500));

		var snapshot = interceptor.Ranking.Snapshot();
		Assert.Equal(5, snapshot.Count);
		Assert.Equal(TimeSpan.FromMilliseconds(1500), snapshot[0].Duration);
		Assert.Equal(TimeSpan.FromMilliseconds(1000), snapshot[1].Duration);
		Assert.Equal(TimeSpan.FromMilliseconds(500), snapshot[2].Duration);
		Assert.Equal(TimeSpan.FromMilliseconds(300), snapshot[3].Duration);
		Assert.Equal(TimeSpan.FromMilliseconds(200), snapshot[4].Duration);
	}

	/// <summary>
	/// Verifies that the ranking capacity limits the number of stored samples.
	/// </summary>
	[Fact]
	public void Ranking_capacity_limits_samples()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			RankingCapacity = 3,
		});

		// Add more queries than the capacity
		for (var i = 0; i < 10; i++)
		{
			interceptor.Capture(Command($"SELECT {i}"), TimeSpan.FromMilliseconds(100 + i * 10));
		}

		Assert.Equal(3, interceptor.Ranking.Count);
	}

	/// <summary>
	/// Verifies that suggestions produced by background analysis reach the ranking's aggregator.
	/// </summary>
	[Fact]
	public async Task Background_analysis_adds_suggestions_to_ranking()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			AnalyzeOnBackgroundThread = true,
		});

		var sql = "SELECT [c].[Id], [c].[Email] FROM [Customers] AS [c] WHERE [c].[Email] = @p0";
		interceptor.Capture(Command(sql), TimeSpan.FromMilliseconds(600));

		var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
		while (!interceptor.Ranking.GetAllSuggestions().Any() && DateTime.UtcNow < deadline)
			await Task.Delay(10);

		Assert.NotEmpty(interceptor.Ranking.GetAllSuggestions());
	}

	/// <summary>
	/// Verifies that disposing the interceptor twice does not throw.
	/// </summary>
	[Fact]
	public void Dispose_called_twice_does_not_throw()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			AnalyzeOnBackgroundThread = true,
		});

		interceptor.Dispose();
		var ex = Record.Exception(() => interceptor.Dispose());

		Assert.Null(ex);
	}

	/// <summary>
	/// Verifies that the background analyzer accepts SQL before disposal and rejects it after.
	/// The analyzer is internal, so it is read through reflection from the interceptor's private field.
	/// </summary>
	[Fact]
	public void TryQueue_after_Dispose_returns_false()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			AnalyzeOnBackgroundThread = true,
			MaxAnalysesPerMinute = 0,
		});
		var analyzer = typeof(SlowQueryInterceptor)
			.GetField("_backgroundAnalyzer", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
			.GetValue(interceptor)!;
		var tryQueue = analyzer.GetType().GetMethod("TryQueue")!;
		object[] args = { "SELECT 1", TimeSpan.FromMilliseconds(1) };

		var queuedBeforeDispose = (bool)tryQueue.Invoke(analyzer, args)!;
		interceptor.Dispose();
		var queuedAfterDispose = (bool)tryQueue.Invoke(analyzer, args)!;

		Assert.True(queuedBeforeDispose);
		Assert.False(queuedAfterDispose);
	}

	/// <summary>
	/// Verifies that SamplingRate captures the expected share of distinct slow statements, not all of them.
	/// </summary>
	[Theory]
	[InlineData(0.5, 500)]
	[InlineData(0.25, 250)]
	[InlineData(0.3, 300)]
	public void Sampling_captures_rate_fraction_of_distinct_slow_queries(double rate, int expected)
	{
		var captured = 0;
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			SamplingRate = rate,
			OnSlowQuery = _ => captured++,
		});

		for (var i = 0; i < 1000; i++)
			interceptor.Capture(Command($"SELECT {i}"), TimeSpan.FromMilliseconds(10));

		Assert.Equal(expected, captured);
	}

	/// <summary>
	/// Verifies that sampling does not depend on SQL text, so repeating one statement is sampled at the same rate.
	/// </summary>
	[Fact]
	public void Sampling_identical_sql_uses_same_rate_as_distinct_sql()
	{
		var captured = 0;
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			SamplingRate = 0.5,
			OnSlowQuery = _ => captured++,
		});

		for (var i = 0; i < 1000; i++)
			interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(10));

		Assert.Equal(500, captured);
	}

	/// <summary>
	/// Verifies that sampling keeps no per-SQL state: no dictionary field exists on the interceptor,
	/// and a large number of distinct statements still yields the exact sampled count.
	/// </summary>
	[Fact]
	public void Sampling_keeps_no_per_sql_dictionary()
	{
		var captured = 0;
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			SamplingRate = 0.1,
			OnSlowQuery = _ => captured++,
		});

		for (var i = 0; i < 100_000; i++)
			interceptor.Capture(Command($"SELECT {i}"), TimeSpan.FromMilliseconds(10));

		var fields = typeof(SlowQueryInterceptor).GetFields(
			System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
		Assert.DoesNotContain(fields, f => typeof(System.Collections.IDictionary).IsAssignableFrom(f.FieldType));
		Assert.Equal(10_000, captured);
	}

	/// <summary>
	/// Verifies that exclusions added after the interceptor is in use take effect for subsequent commands.
	/// </summary>
	[Fact]
	public void Exclusion_added_later_takes_effect()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(100),
			SuggestIndexes = false,
		});

		Assert.NotNull(interceptor.Capture(Command("SELECT 42"), TimeSpan.FromMilliseconds(200)));

		interceptor.ExcludeSqlContaining("select 42");

		Assert.Null(interceptor.Capture(Command("SELECT 42"), TimeSpan.FromMilliseconds(200)));
		Assert.Contains("select 42", interceptor.ExcludedSqlFragments);
		Assert.Contains("__EFMigrationsHistory", interceptor.ExcludedSqlFragments);
	}

	/// <summary>
	/// Verifies that adding exclusions while other threads capture commands neither throws nor loses any fragment.
	/// </summary>
	[Fact]
	public async Task ExcludeSqlContaining_concurrent_with_Capture_is_safe()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			SuggestIndexes = false,
			RankingCapacity = 10,
		});

		const int writerCount = 4;
		const int fragmentsPerWriter = 200;
		const int readerCount = 4;

		using var start = new ManualResetEventSlim(false);
		var tasks = new List<Task>();

		for (var w = 0; w < writerCount; w++)
		{
			var writer = w;
			tasks.Add(Task.Run(() =>
			{
				start.Wait();
				for (var i = 0; i < fragmentsPerWriter; i++)
					interceptor.ExcludeSqlContaining($"never_matches_w{writer}_{i}");
			}));
		}

		for (var r = 0; r < readerCount; r++)
		{
			var reader = r;
			tasks.Add(Task.Run(() =>
			{
				start.Wait();
				for (var i = 0; i < 2_000; i++)
					interceptor.Capture(Command($"SELECT {reader}_{i}"), TimeSpan.FromMilliseconds(10));
			}));
		}

		start.Set();
		await Task.WhenAll(tasks);

		Assert.Equal(1 + writerCount * fragmentsPerWriter, interceptor.ExcludedSqlFragments.Count);
		for (var w = 0; w < writerCount; w++)
		{
			for (var i = 0; i < fragmentsPerWriter; i++)
				Assert.Contains($"never_matches_w{w}_{i}", interceptor.ExcludedSqlFragments);
		}
	}

	/// <summary>
	/// Runs an action with the current culture set to de-DE and restores the previous culture afterwards.
	/// </summary>
	/// <param name="action">The action to run.</param>
	private static void UnderGerman(Action action)
	{
		var previous = CultureInfo.CurrentCulture;
		CultureInfo.CurrentCulture = new CultureInfo("de-DE");
		try
		{
			action();
		}
		finally
		{
			CultureInfo.CurrentCulture = previous;
		}
	}

	/// <summary>
	/// Captures a slow command with unredacted parameter values and returns the formatted parameters.
	/// </summary>
	/// <param name="ps">The parameters to add to the command.</param>
	/// <returns>The formatted parameter string.</returns>
	private static string CapturedParameters(params (string name, object value)[] ps)
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = true,
			RedactParameters = false,
		});
		var sample = interceptor.Capture(Command("SELECT 1", ps), TimeSpan.FromMilliseconds(50));
		return sample!.Parameters!;
	}

	/// <summary>
	/// Verifies that decimal and DateTime values are formatted with the invariant culture even under de-DE.
	/// </summary>
	[Fact]
	public void Parameters_format_decimal_and_DateTime_invariantly_under_de_DE()
	{
		UnderGerman(() =>
		{
			var parameters = CapturedParameters(
				("@amount", 1.5m),
				("@at", new DateTime(2026, 3, 4, 5, 6, 7, DateTimeKind.Unspecified)));

			Assert.Equal("@amount=1.5, @at=2026-03-04T05:06:07.0000000", parameters);
		});
	}

	/// <summary>
	/// Verifies that DBNull is rendered as NULL and byte arrays are rendered as a length summary.
	/// </summary>
	[Fact]
	public void Parameters_render_DBNull_as_NULL_and_byte_arrays_as_length()
	{
		var parameters = CapturedParameters(("@missing", DBNull.Value), ("@blob", new byte[] { 1, 2, 3 }));

		Assert.Equal("@missing=NULL, @blob=byte[3]", parameters);
	}

	/// <summary>
	/// Verifies that a sensitive value containing the parameter separator is fully redacted.
	/// </summary>
	[Fact]
	public void RedactParameters_hides_password_value_containing_separator()
	{
		var interceptor = new SlowQueryInterceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(1),
			IncludeParameterValues = true,
			RedactParameters = true,
		});
		var sample = interceptor.Capture(Command("SELECT 1", ("@password", "abc, x=1")), TimeSpan.FromMilliseconds(50));

		Assert.NotNull(sample!.Parameters);
		Assert.DoesNotContain("abc", sample.Parameters);
		Assert.DoesNotContain("x=1", sample.Parameters);
	}
}
