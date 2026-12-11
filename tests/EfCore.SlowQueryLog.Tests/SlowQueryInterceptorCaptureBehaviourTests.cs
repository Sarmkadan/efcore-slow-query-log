using System;
using System.Collections;
using System.Collections.Generic;
using System.Data;
using System.Data.Common;
using EfCore.SlowQueryLog.Interception;
using EfCore.SlowQueryLog.Options;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Xunit;

/// <summary>
/// Tests for the threshold, exclusion, callback, and parameter behaviour of <see cref="SlowQueryInterceptor.Capture"/>.
/// Uses fake connection and command types so no database is needed.
/// </summary>
public class SlowQueryInterceptorCaptureBehaviourTests
{
	/// <summary>
	/// Connection whose type name is the key used by <see cref="SlowQueryLogOptions.ProviderThresholds"/>.
	/// </summary>
	private sealed class FakeProviderConnection : DbConnection
	{
		[System.Diagnostics.CodeAnalysis.AllowNull]
		public override string ConnectionString { get; set; } = string.Empty;
		public override string Database => string.Empty;
		public override string DataSource => string.Empty;
		public override string ServerVersion => string.Empty;
		public override ConnectionState State => ConnectionState.Closed;
		public override void ChangeDatabase(string databaseName) { }
		public override void Close() { }
		public override void Open() { }
		protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) => throw new NotSupportedException();
		protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
	}

	/// <summary>
	/// Minimal command that stores only what <see cref="SlowQueryInterceptor.Capture"/> reads.
	/// </summary>
	private sealed class FakeCommand : DbCommand
	{
		private readonly FakeParameterCollection _parameters = new();
		private DbConnection? _connection;

		public FakeCommand(string sql, DbConnection? connection)
		{
			CommandText = sql;
			_connection = connection;
		}

		[System.Diagnostics.CodeAnalysis.AllowNull]
		public override string CommandText { get; set; }
		public override int CommandTimeout { get; set; }
		public override CommandType CommandType { get; set; } = CommandType.Text;
		public override bool DesignTimeVisible { get; set; }
		public override UpdateRowSource UpdatedRowSource { get; set; }
		protected override DbConnection? DbConnection
		{
			get => _connection;
			set => _connection = value;
		}
		protected override DbParameterCollection DbParameterCollection => _parameters;
		protected override DbTransaction? DbTransaction { get; set; }
		public override void Cancel() { }
		public override int ExecuteNonQuery() => throw new NotSupportedException();
		public override object? ExecuteScalar() => throw new NotSupportedException();
		public override void Prepare() { }
		protected override DbParameter CreateDbParameter() => new FakeParameter();
		protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
	}

	/// <summary>
	/// Minimal parameter with a name, type and value.
	/// </summary>
	private sealed class FakeParameter : DbParameter
	{
		public override DbType DbType { get; set; } = DbType.String;
		public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
		public override bool IsNullable { get; set; }
		[System.Diagnostics.CodeAnalysis.AllowNull]
		public override string ParameterName { get; set; } = string.Empty;
		public override int Size { get; set; }
		[System.Diagnostics.CodeAnalysis.AllowNull]
		public override string SourceColumn { get; set; } = string.Empty;
		public override bool SourceColumnNullMapping { get; set; }
		public override object? Value { get; set; }
		public override void ResetDbType() { }
	}

	/// <summary>
	/// Minimal parameter collection backed by a list.
	/// </summary>
	private sealed class FakeParameterCollection : DbParameterCollection
	{
		private readonly List<DbParameter> _items = new();

		public override int Count => _items.Count;
		public override object SyncRoot => ((ICollection)_items).SyncRoot;
		public override int Add(object value) { _items.Add((DbParameter)value); return _items.Count - 1; }
		public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
		public override void Clear() => _items.Clear();
		public override bool Contains(object value) => _items.Contains((DbParameter)value);
		public override bool Contains(string value) => IndexOf(value) >= 0;
		public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);
		public override IEnumerator GetEnumerator() => _items.GetEnumerator();
		public override int IndexOf(object value) => _items.IndexOf((DbParameter)value);
		public override int IndexOf(string parameterName) => _items.FindIndex(p => p.ParameterName == parameterName);
		public override void Insert(int index, object value) => _items.Insert(index, (DbParameter)value);
		public override void Remove(object value) => _items.Remove((DbParameter)value);
		public override void RemoveAt(int index) => _items.RemoveAt(index);
		public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOf(parameterName));
		protected override DbParameter GetParameter(int index) => _items[index];
		protected override DbParameter GetParameter(string parameterName) => _items[IndexOf(parameterName)];
		protected override void SetParameter(int index, DbParameter value) => _items[index] = value;
		protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOf(parameterName)] = value;
	}

	private static FakeCommand Command(string sql, DbConnection? connection = null) => new(sql, connection);

	private static SlowQueryInterceptor Interceptor(SlowQueryLogOptions options) => new(options);

	/// <summary>
	/// A provider-specific threshold keyed by connection type name is used instead of <see cref="SlowQueryLogOptions.Threshold"/>.
	/// </summary>
	[Fact]
	public void Provider_threshold_override_takes_precedence_over_default_threshold()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(500),
			ProviderThresholds = new Dictionary<string, TimeSpan>
			{
				[nameof(FakeProviderConnection)] = TimeSpan.FromMilliseconds(50),
			},
		});

		var sample = interceptor.Capture(
			Command("SELECT 1", new FakeProviderConnection()),
			TimeSpan.FromMilliseconds(100));

		Assert.NotNull(sample);
		Assert.Equal(1, interceptor.Ranking.Count);
	}

	/// <summary>
	/// A command with a null connection has no provider name, so <see cref="SlowQueryLogOptions.Threshold"/> applies.
	/// </summary>
	[Fact]
	public void Null_connection_falls_back_to_default_threshold()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(500),
			ProviderThresholds = new Dictionary<string, TimeSpan>
			{
				[nameof(FakeProviderConnection)] = TimeSpan.FromMilliseconds(50),
			},
		});

		var belowDefault = interceptor.Capture(Command("SELECT 1", connection: null), TimeSpan.FromMilliseconds(100));
		var atDefault = interceptor.Capture(Command("SELECT 1", connection: null), TimeSpan.FromMilliseconds(500));

		Assert.Null(belowDefault);
		Assert.NotNull(atDefault);
		Assert.Equal(1, interceptor.Ranking.Count);
	}

	/// <summary>
	/// A duration exactly equal to the threshold is captured, because the comparison is strictly less-than.
	/// </summary>
	[Fact]
	public void Duration_equal_to_threshold_is_captured()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(100),
		});

		var sample = interceptor.Capture(Command("SELECT 1", new FakeProviderConnection()), TimeSpan.FromMilliseconds(100));

		Assert.NotNull(sample);
		Assert.Equal(TimeSpan.FromMilliseconds(100), sample!.Duration);
	}

	/// <summary>
	/// The default <c>__EFMigrationsHistory</c> exclusion matches regardless of letter case.
	/// </summary>
	[Fact]
	public void Migrations_history_is_excluded_case_insensitively_by_default()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
		});

		var sample = interceptor.Capture(
			Command("SELECT * FROM \"__efmigrationshistory\""),
			TimeSpan.FromMilliseconds(500));

		Assert.Null(sample);
		Assert.Equal(0, interceptor.Ranking.TotalSampleCount);
	}

	/// <summary>
	/// A fragment added with <see cref="SlowQueryInterceptor.ExcludeSqlContaining"/> matches regardless of letter case.
	/// </summary>
	[Fact]
	public void Custom_exclusion_fragment_is_matched_case_insensitively()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
		}).ExcludeSqlContaining("HealthCheck");

		var sample = interceptor.Capture(
			Command("select 1 -- healthcheck"),
			TimeSpan.FromMilliseconds(500));

		Assert.Null(sample);
		Assert.Equal(0, interceptor.Ranking.TotalSampleCount);
	}

	/// <summary>
	/// An exception thrown by <see cref="SlowQueryLogOptions.OnSlowQuery"/> is swallowed: the sample is still returned and ranked.
	/// </summary>
	[Fact]
	public void Callback_exception_is_swallowed_and_sample_is_still_recorded()
	{
		var callbackInvoked = false;
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
			OnSlowQuery = _ =>
			{
				callbackInvoked = true;
				throw new InvalidOperationException("callback failure");
			},
		});

		var sample = interceptor.Capture(Command("SELECT 2"), TimeSpan.FromMilliseconds(500));

		Assert.True(callbackInvoked);
		Assert.NotNull(sample);
		Assert.Equal(1, interceptor.Ranking.Count);
		Assert.Equal("SELECT 2", interceptor.Ranking.Snapshot()[0].Sql);
	}

	/// <summary>
	/// With <see cref="SlowQueryLogOptions.IncludeParameterValues"/> false, the sample carries no parameter text.
	/// </summary>
	[Fact]
	public void Parameters_are_null_when_parameter_values_are_not_included()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
			IncludeParameterValues = false,
		});
		var command = Command("SELECT @p");
		command.Parameters.Add(new FakeParameter { ParameterName = "@p", DbType = DbType.Int32, Value = 42 });

		var sample = interceptor.Capture(command, TimeSpan.FromMilliseconds(500));

		Assert.NotNull(sample);
		Assert.Null(sample!.Parameters);
	}

	/// <summary>
	/// With redaction on, each parameter is rendered as name, type and '?' so the value never reaches the sample.
	/// </summary>
	[Fact]
	public void Redacted_parameters_show_name_and_type_but_not_value()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
			IncludeParameterValues = true,
			RedactParameters = true,
		});
		var command = Command("SELECT @p");
		command.Parameters.Add(new FakeParameter { ParameterName = "@p", DbType = DbType.Int32, Value = 42 });

		var sample = interceptor.Capture(command, TimeSpan.FromMilliseconds(500));

		Assert.NotNull(sample);
		Assert.Equal("@p (Int32)=?", sample!.Parameters);
	}

	/// <summary>
	/// A negative duration is rejected before any threshold or exclusion logic runs.
	/// </summary>
	[Fact]
	public void Negative_duration_throws_argument_out_of_range()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions());

		Assert.Throws<ArgumentOutOfRangeException>(
			() => interceptor.Capture(Command("SELECT 1"), TimeSpan.FromMilliseconds(-1)));
	}

	/// <summary>
	/// Logger that records the level of every entry so tests can assert on what was written.
	/// </summary>
	private sealed class RecordingLogger : ILogger<SlowQueryInterceptor>
	{
		public List<LogLevel> Levels { get; } = new();

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
			=> Levels.Add(logLevel);
	}

	private static CommandErrorEventData FailureEvent(DbCommand command, TimeSpan duration) => new(
		null!,
		null!,
		null!,
		command,
		null,
		DbCommandMethod.ExecuteReader,
		Guid.NewGuid(),
		Guid.NewGuid(),
		new InvalidOperationException("simulated failure"),
		false,
		false,
		DateTimeOffset.UtcNow,
		duration,
		CommandSource.LinqQuery);

	/// <summary>
	/// A failed command at or above the threshold is captured with <see cref="SlowQuerySample.Failed"/> set,
	/// while a successful command is captured with it cleared.
	/// </summary>
	[Fact]
	public void CommandFailed_captures_sample_marked_failed_and_successful_capture_is_not()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
		});

		var failed = Command("SELECT 3");
		interceptor.CommandFailed(failed, FailureEvent(failed, TimeSpan.FromMilliseconds(500)));
		interceptor.Capture(Command("SELECT 4"), TimeSpan.FromMilliseconds(500));

		var samples = interceptor.Ranking.Snapshot();
		Assert.Equal(2, samples.Count);
		Assert.True(samples.Single(s => s.Sql == "SELECT 3").Failed);
		Assert.False(samples.Single(s => s.Sql == "SELECT 4").Failed);
	}

	/// <summary>
	/// The async failure hook captures the failed command the same way as the synchronous one.
	/// </summary>
	[Fact]
	public async Task CommandFailedAsync_captures_sample_marked_failed()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
		});

		var command = Command("SELECT 5");
		await interceptor.CommandFailedAsync(command, FailureEvent(command, TimeSpan.FromMilliseconds(500)));

		var sample = Assert.Single(interceptor.Ranking.Snapshot());
		Assert.Equal("SELECT 5", sample.Sql);
		Assert.True(sample.Failed);
	}

	/// <summary>
	/// With <see cref="SlowQueryLogOptions.CaptureFailedCommands"/> false, a failed command is not captured.
	/// </summary>
	[Fact]
	public void CommandFailed_captures_nothing_when_CaptureFailedCommands_is_false()
	{
		var interceptor = Interceptor(new SlowQueryLogOptions
		{
			Threshold = TimeSpan.FromMilliseconds(10),
			CaptureFailedCommands = false,
		});

		var command = Command("SELECT 6");
		interceptor.CommandFailed(command, FailureEvent(command, TimeSpan.FromMilliseconds(500)));

		Assert.Equal(0, interceptor.Ranking.TotalSampleCount);
	}

	/// <summary>
	/// The interceptor writes no Error-level entry for a failed command, because EF Core already logs the failure
	/// and the interceptor's own entry would duplicate it and echo SQL text.
	/// </summary>
	[Fact]
	public void CommandFailed_writes_no_error_log_entry()
	{
		var logger = new RecordingLogger();
		var interceptor = new SlowQueryInterceptor(
			new SlowQueryLogOptions { Threshold = TimeSpan.FromMilliseconds(10) },
			logger);

		var command = Command("SELECT 7");
		interceptor.CommandFailed(command, FailureEvent(command, TimeSpan.FromMilliseconds(500)));

		Assert.DoesNotContain(LogLevel.Error, logger.Levels);
		Assert.Equal(1, interceptor.Ranking.TotalSampleCount);
	}
}
