using System.Reflection;
using HeroMessaging.Abstractions;
using HeroMessaging.Abstractions.Handlers;
using MassTransit;
using MassTransit.Mediator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

namespace HeroMessaging.CompetitiveBenchmarks;

internal sealed class ProviderHarness : IAsyncDisposable
{
    private readonly ServiceProvider? _provider;
    private readonly IHost? _host;
    private readonly IServiceScope? _scope;

    private ProviderHarness(
        string name,
        ServiceProvider? provider,
        IHost? host,
        IServiceScope? scope,
        IHeroMessaging? hero,
        IScopedMediator? mediator,
        IMessageBus? wolverine,
        BenchmarkWork work)
    {
        Name = name;
        _provider = provider;
        _host = host;
        _scope = scope;
        Hero = hero;
        Mediator = mediator;
        Wolverine = wolverine;
        Work = work;
    }

    public string Name { get; }
    public IHeroMessaging? Hero { get; }
    public IScopedMediator? Mediator { get; }
    public IMessageBus? Wolverine { get; }
    public BenchmarkWork Work { get; }
    public Assembly SelectedProviderAssembly =>
        Hero?.GetType().Assembly ?? Mediator?.GetType().Assembly ?? Wolverine!.GetType().Assembly;

    public static async Task<ProviderHarness> CreateAsync(string name, CancellationToken cancellationToken = default)
    {
        ValidateName(name);

        if (name == "hero")
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<BenchmarkWork>();
            services.AddSingleton<ICommandHandler<CompetitiveCommand>, HeroCommandHandler>();
            services.AddHeroMessaging(builder => builder.WithMediator().WithEventBus());
            var provider = services.BuildServiceProvider();
            return new ProviderHarness(
                name,
                provider,
                null,
                null,
                provider.GetRequiredService<IHeroMessaging>(),
                null,
                null,
                provider.GetRequiredService<BenchmarkWork>());
        }

        if (name == "masstransit")
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSingleton<BenchmarkWork>();
            services.AddSingleton<MassTransitCommandConsumer>();
            services.AddMediator(configurator => configurator.AddConsumer<MassTransitCommandConsumer>());
            var provider = services.BuildServiceProvider();
            var scope = provider.CreateScope();
            return new ProviderHarness(
                name,
                provider,
                null,
                scope,
                null,
                scope.ServiceProvider.GetRequiredService<IScopedMediator>(),
                null,
                provider.GetRequiredService<BenchmarkWork>());
        }

        // Wolverine uses IHostBuilder without default console/config sinks to match the zero-sink setup above.
        // Conventional discovery is disabled so Wolverine does not discover HeroCommandHandler or handle UnhandledCommand.
        var host = new HostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton<BenchmarkWork>();
                services.AddSingleton<WolverineCommandHandler>();
            })
            .UseWolverine(options =>
            {
                options.ApplicationAssembly = typeof(WolverineCommandHandler).Assembly;
                options.Discovery.DisableConventionalDiscovery();
                options.Discovery.IncludeType<WolverineCommandHandler>();
                options.CodeGeneration.TypeLoadMode = JasperFx.CodeGeneration.TypeLoadMode.Dynamic;
            })
            .Build();

        await host.StartAsync(cancellationToken).ConfigureAwait(false);
        var wolverineScope = host.Services.CreateScope();
        return new ProviderHarness(
            name,
            null,
            host,
            wolverineScope,
            null,
            null,
            wolverineScope.ServiceProvider.GetRequiredService<IMessageBus>(),
            host.Services.GetRequiredService<BenchmarkWork>());
    }

    public static void ValidateName(string name)
    {
        if (name is not ("hero" or "masstransit" or "wolverine"))
            throw new ArgumentException("Provider must be hero, masstransit, or wolverine.", nameof(name));
    }

    public Task SendAsync(CompetitiveCommand command, CancellationToken cancellationToken) =>
        Hero is { } hero
            ? hero.SendAsync(command, cancellationToken)
            : Mediator is { } mediator
                ? mediator.Send(command, cancellationToken)
                : Wolverine!.InvokeAsync(command, cancellationToken);

    public Task SendUnhandledAsync(CancellationToken cancellationToken) =>
        Hero is { } hero
            ? hero.SendAsync(new UnhandledCommand(), cancellationToken)
            : Mediator is { } mediator
                ? mediator.Send(new UnhandledCommand(), cancellationToken)
                : Wolverine!.InvokeAsync(new UnhandledCommand(), cancellationToken);

    public async ValueTask DisposeAsync()
    {
        if (_scope is IAsyncDisposable asyncScope)
            await asyncScope.DisposeAsync().ConfigureAwait(false);
        else
            _scope?.Dispose();

        if (_host is not null)
        {
            await _host.StopAsync().ConfigureAwait(false);
            if (_host is IAsyncDisposable asyncHost)
                await asyncHost.DisposeAsync().ConfigureAwait(false);
            else
                _host.Dispose();
        }

        if (_provider is not null)
            await _provider.DisposeAsync().ConfigureAwait(false);
    }
}
