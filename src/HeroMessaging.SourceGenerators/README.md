# HeroMessaging.SourceGenerators

NativeAOT-compatible Roslyn incremental source generators for HeroMessaging.

## Installation

```bash
dotnet add package HeroMessaging.SourceGenerators
```

The package targets `netstandard2.0` as a Roslyn analyzer (`PrivateAssets="all"` recommended for library consumers) and emits zero runtime dependencies.

## Supported Generators

This package ships exactly two incremental generators:

### 1. `HandlerRegistrationGenerator`

Discovers all accessible, non-abstract, closed concrete handler classes in the compilation implementing HeroMessaging handler interfaces (`ICommandHandler<T>`, `ICommandHandler<T, TResponse>`, `IQueryHandler<T, TResponse>`, `IEventHandler<T>`).

**Generated entry points (`GeneratedHandlerRegistrationExtensions`):**

- `services.AddGeneratedHandlers()` — registers every discovered handler via `AddTransient` and, when `IKeyedServiceProvider` is available, emits keyed NativeAOT-safe dispatch factories for commands, response commands, queries, and events.
- `DispatchAsync(...)` — compile-time monomorphic generic extension methods on `ICommandSender` and `IQuerySender` when `HeroMessaging.Abstractions` typed dispatch extensions are referenced.

### 2. `AotMetadataGenerator`

Discovers all accessible, non-abstract, closed concrete `IMessage` and `IMessagingPlugin` implementations in the compilation.

**Generated entry points (`GeneratedAotMetadataExtensions`):**

- `services.AddGeneratedAotMetadata()` — registers the message type resolver, serialization dispatcher, and discovered plugins together.
- `services.AddGeneratedMessageTypeResolver()` — registers a reflection-free `IMessageTypeResolver` (`RegisteredMessageTypeResolver`) populated with all discovered message types.
- `services.AddGeneratedSerializationDispatcher()` — registers an `IMessageSerializationDispatcher` with derived-before-base type pattern matching.
- `services.AddGeneratedPlugins()` — idempotently registers discovered `IMessagingPlugin` implementations with `TryAddEnumerable`.

## Usage with NativeAOT

Pair the generated entry points with `AddHeroMessagingAot(...)` and a `System.Text.Json` source-generated `JsonSerializerContext`:

```csharp
services.AddHeroMessagingAot(AppJsonContext.Default, builder =>
{
    builder.WithMediator()
           .WithEventBus();
});
services.AddGeneratedHandlers();
services.AddGeneratedAotMetadata();
```

## Compile-Time Safety Guarantees

- Neither generator matches arbitrary partial classes or methods with unrelated attributes (such as `[JsonSerializable]`, `[LoggerMessage]`, or `[GeneratedRegex]`).
- Both generators exclude abstract, open-generic, nested-in-open-generic, `file`-local, and inaccessible types.
- Output is zero-warning and compatible with `TreatWarningsAsErrors` and NativeAOT trimming.
