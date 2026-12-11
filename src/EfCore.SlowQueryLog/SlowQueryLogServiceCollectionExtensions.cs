using EfCore.SlowQueryLog.Interception;
using EfCore.SlowQueryLog.Options;
using EfCore.SlowQueryLog.Reporting;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EfCore.SlowQueryLog;

/// <summary>
/// Extension methods for registering the slow query interceptor in the dependency injection container.
/// </summary>
public static class SlowQueryLogServiceCollectionExtensions
{
    /// <summary>
    /// Adds the slow query interceptor to the service collection with default options.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <returns>The configured <see cref="IServiceCollection"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddSlowQueryLog(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        return services.AddSlowQueryLog(static _ => { });
    }

    /// <summary>
    /// Adds the slow query interceptor to the service collection with custom configuration.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="configure">Optional configuration action for the interceptor options.</param>
    /// <returns>The configured <see cref="IServiceCollection"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddSlowQueryLog(
        this IServiceCollection services,
        Action<SlowQueryLogOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);

        var options = new SlowQueryLogOptions();
        configure?.Invoke(options);
        options.Validate();

        return services.AddSingleton<SlowQueryInterceptor>()
            .AddSingleton<IDbCommandInterceptor>(sp => sp.GetRequiredService<SlowQueryInterceptor>());
    }

    /// <summary>
    /// Adds the slow query interceptor to the service collection with a pre-built interceptor instance.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="interceptor">The <see cref="SlowQueryInterceptor"/> instance to register.</param>
    /// <returns>The configured <see cref="IServiceCollection"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="interceptor"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddSlowQueryLog(
        this IServiceCollection services,
        SlowQueryInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(interceptor);

        return services.AddSingleton(interceptor)
            .AddSingleton<IDbCommandInterceptor>(interceptor);
    }

    /// <summary>
    /// Registers the slow query log for dependency injection. Options are configured by <paramref name="configure"/>,
    /// validated when the host starts, and a singleton <see cref="SlowQueryInterceptor"/> shares a singleton
    /// <see cref="SlowQueryRanking"/>. Attach the interceptor to a context with
    /// <c>UseSlowQueryLog(IServiceProvider)</c>.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="configure">Action that configures the options, or <see langword="null"/> to keep the defaults.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddEfCoreSlowQueryLog(
        this IServiceCollection services,
        Action<SlowQueryLogOptions>? configure)
    {
        ArgumentNullException.ThrowIfNull(services);

        var optionsBuilder = services.AddOptions<SlowQueryLogOptions>();
        if (configure is not null)
        {
            optionsBuilder.Configure(configure);
        }

        return AddEfCoreSlowQueryLogCore(services, optionsBuilder);
    }

    /// <summary>
    /// Registers the slow query log for dependency injection, binding <see cref="SlowQueryLogOptions"/> from a configuration section.
    /// Invalid values fail when the host starts, as with the overload that takes a configure action.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection"/> to add services to.</param>
    /// <param name="section">The configuration section that contains the <see cref="SlowQueryLogOptions"/> keys.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> or <paramref name="section"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddEfCoreSlowQueryLog(
        this IServiceCollection services,
        IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);

        var optionsBuilder = services.AddOptions<SlowQueryLogOptions>().Bind(section);
        return AddEfCoreSlowQueryLogCore(services, optionsBuilder);
    }

    private static IServiceCollection AddEfCoreSlowQueryLogCore(
        IServiceCollection services,
        OptionsBuilder<SlowQueryLogOptions> optionsBuilder)
    {
        optionsBuilder.ValidateOnStart();
        services.AddSlowQueryLogOptionsValidation();

        services.AddSingleton<SlowQueryRanking>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<SlowQueryLogOptions>>().Value;
            return new SlowQueryRanking(options.MaxSamples, options.RankingCapacity);
        });

        // Logger is optional: without ILogger<T> registered the interceptor falls back to NullLogger.
        services.AddSingleton<SlowQueryInterceptor>(sp => new SlowQueryInterceptor(
            sp.GetRequiredService<IOptions<SlowQueryLogOptions>>().Value,
            sp.GetService<ILogger<SlowQueryInterceptor>>(),
            sp.GetRequiredService<SlowQueryRanking>()));

        return services;
    }
}
