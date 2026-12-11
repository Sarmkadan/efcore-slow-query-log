using EfCore.SlowQueryLog.Interception;
using EfCore.SlowQueryLog.Options;
using EfCore.SlowQueryLog.Reporting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Text;
using Xunit;

namespace EfCore.SlowQueryLog.Tests;

/// <summary>
/// Tests for <see cref="EfCore.SlowQueryLog.SlowQueryLogServiceCollectionExtensions"/> and the
/// service-provider overload of <c>UseSlowQueryLog</c>.
/// </summary>
public class SlowQueryLogServiceCollectionExtensionsTests
{
    private class Blog
    {
        public int Id { get; set; }
        public string Title { get; set; } = "";
    }

    private class BlogContext : DbContext
    {
        public BlogContext(DbContextOptions options) : base(options) { }
        public DbSet<Blog> Blogs => Set<Blog>();
    }

    /// <summary>
    /// Builds an <see cref="IConfiguration"/> from an inline JSON document.
    /// </summary>
    private static IConfiguration CreateConfiguration(string json)
        => new ConfigurationBuilder()
            .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
            .Build();

    /// <summary>
    /// Runs the startup validators that ValidateOnStart registers; the generic host runs the same validators on start.
    /// </summary>
    private static void RunStartupValidation(IServiceProvider provider)
    {
        foreach (var validator in provider.GetServices<IStartupValidator>())
        {
            validator.Validate();
        }
    }

    /// <summary>
    /// Verifies that the interceptor resolved from the container is a singleton and shares the registered ranking.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_resolves_the_same_interceptor_instance_twice()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(o => o.Threshold = TimeSpan.FromMilliseconds(200));

        using var provider = services.BuildServiceProvider();

        var first = provider.GetRequiredService<SlowQueryInterceptor>();
        var second = provider.GetRequiredService<SlowQueryInterceptor>();

        Assert.Same(first, second);
        Assert.Same(provider.GetRequiredService<SlowQueryRanking>(), first.Ranking);
    }

    /// <summary>
    /// Verifies that the configure action is applied to the options the interceptor is built from.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_applies_configure_action_to_options()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(o => o.RankingCapacity = 7);

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<SlowQueryLogOptions>>().Value;
        Assert.Equal(7, options.RankingCapacity);
    }

    /// <summary>
    /// Verifies that a null configure action keeps the default options.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_accepts_null_configure_action()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog((Action<SlowQueryLogOptions>?)null);

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<SlowQueryLogOptions>>().Value;
        Assert.Equal(TimeSpan.FromMilliseconds(500), options.Threshold);
    }

    /// <summary>
    /// Verifies that options bound from an IConfigurationSection reach the interceptor.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_binds_options_from_configuration_section()
    {
        var configuration = CreateConfiguration("""
            { "SlowQueryLog": { "Threshold": "00:00:00.250", "RankingCapacity": 9 } }
            """);

        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(configuration.GetSection("SlowQueryLog"));

        using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<SlowQueryLogOptions>>().Value;
        Assert.Equal(TimeSpan.FromMilliseconds(250), options.Threshold);
        Assert.Equal(9, options.RankingCapacity);
    }

    /// <summary>
    /// Verifies that invalid options registered with the configure action fail when the host starts.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_invalid_options_fail_on_start()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(o => o.SamplingRate = 2.0);

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => RunStartupValidation(provider));
    }

    /// <summary>
    /// Verifies that invalid configuration values fail when the host starts.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_invalid_configuration_fails_on_start()
    {
        var configuration = CreateConfiguration("""
            { "SlowQueryLog": { "MaxSamples": 0 } }
            """);

        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(configuration.GetSection("SlowQueryLog"));

        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => RunStartupValidation(provider));
    }

    /// <summary>
    /// Verifies that valid options pass the startup validation.
    /// </summary>
    [Fact]
    public void AddEfCoreSlowQueryLog_valid_options_pass_on_start()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(o => o.SamplingRate = 0.5);

        using var provider = services.BuildServiceProvider();

        RunStartupValidation(provider);
    }

    /// <summary>
    /// Verifies that a query executed through a context configured with the service provider
    /// shows up in the ranking resolved from the container.
    /// </summary>
    [Fact]
    public void UseSlowQueryLog_with_service_provider_records_query_in_resolved_ranking()
    {
        var services = new ServiceCollection();
        services.AddEfCoreSlowQueryLog(o => o.Threshold = TimeSpan.FromTicks(1));

        using var provider = services.BuildServiceProvider();

        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();

        var options = new DbContextOptionsBuilder<BlogContext>()
            .UseSqlite(connection)
            .UseSlowQueryLog(provider)
            .Options;

        using (var ctx = new BlogContext(options))
        {
            ctx.Database.EnsureCreated();
            ctx.Blogs.Add(new Blog { Title = "hello" });
            ctx.SaveChanges();
            _ = ctx.Blogs.Where(b => b.Title == "hello").ToList();
        }

        var ranking = provider.GetRequiredService<SlowQueryRanking>();
        Assert.Contains(ranking.Snapshot(), s => s.Sql.Contains("FROM \"Blogs\"", StringComparison.Ordinal));
    }

    /// <summary>
    /// Verifies that the service-provider overload rejects a null provider.
    /// </summary>
    [Fact]
    public void UseSlowQueryLog_with_service_provider_throws_for_null_provider()
    {
        var builder = new DbContextOptionsBuilder();

        Assert.Throws<ArgumentNullException>(() => builder.UseSlowQueryLog((IServiceProvider)null!));
    }

    /// <summary>
    /// Verifies that the service-provider overload fails clearly when the interceptor was never registered.
    /// </summary>
    [Fact]
    public void UseSlowQueryLog_with_service_provider_throws_when_not_registered()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var builder = new DbContextOptionsBuilder();

        Assert.Throws<InvalidOperationException>(() => builder.UseSlowQueryLog(provider));
    }
}
