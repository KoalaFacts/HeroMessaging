using HeroMessaging.SourceGenerators;
using HeroMessaging.SourceGenerators.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HeroMessaging.SourceGenerators.Tests;

[Trait("Category", "Unit")]
public class GeneratorBehaviorTests
{
    private static readonly MetadataReference[] References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(path => MetadataReference.CreateFromFile(path))];

    public class PackageSurface
    {
        [Fact]
        public void AllPackagedGenerators_DoNotConflictWithStandardPartialAttributes()
        {
            var generatorTypes = typeof(HandlerRegistrationGenerator).Assembly
                .GetTypes()
                .Where(t => t.GetCustomAttributes(typeof(GeneratorAttribute), inherit: false).Length > 0)
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                [nameof(AotMetadataGenerator), nameof(HandlerRegistrationGenerator)],
                [.. generatorTypes.Select(t => t.Name)]);

            const string source = """
                using System;
                using System.Collections.Generic;
                using System.Text.Json.Serialization;
                using System.Text.RegularExpressions;
                using System.Threading;
                using System.Threading.Tasks;

                namespace Microsoft.Extensions.Logging
                {
                    public interface ILogger { }
                    [AttributeUsage(AttributeTargets.Method)]
                    public sealed class LoggerMessageAttribute(int eventId, string message) : Attribute { }
                }

                namespace HeroMessaging.Abstractions.Messages
                {
                    public interface IMessage { }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                    public interface IEventHandler<TEvent>
                    {
                        Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default);
                    }
                }
                namespace HeroMessaging.Abstractions.Storage
                {
                    public interface IMessageTypeResolver
                    {
                        Type? Resolve(string typeName);
                    }
                    public sealed class RegisteredMessageTypeResolver : IMessageTypeResolver
                    {
                        public RegisteredMessageTypeResolver Register<TMessage>() where TMessage : HeroMessaging.Abstractions.Messages.IMessage => this;
                        public Type? Resolve(string typeName) => null;
                    }
                }
                namespace HeroMessaging.Abstractions.Serialization
                {
                    public interface IMessageSerializer
                    {
                        ValueTask<byte[]> SerializeAsync<T>(T message, CancellationToken cancellationToken = default);
                    }
                    public interface IMessageSerializationDispatcher
                    {
                        bool TrySerializeAsync(
                            IMessageSerializer serializer,
                            HeroMessaging.Abstractions.Messages.IMessage message,
                            CancellationToken cancellationToken,
                            out ValueTask<byte[]> result);
                    }
                }
                namespace HeroMessaging.Abstractions.Plugins
                {
                    public interface IMessagingPlugin
                    {
                        string Name { get; }
                        void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services);
                    }
                }

                namespace Sample
                {
                    public sealed class PingCommand : HeroMessaging.Abstractions.Messages.IMessage { }
                    public sealed class PingEvent : HeroMessaging.Abstractions.Messages.IMessage { }

                    public sealed class PingCommandHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<PingCommand>
                    {
                        public Task HandleAsync(PingCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }

                    public sealed class PingEventHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<PingEvent>
                    {
                        public Task HandleAsync(PingEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }

                    [JsonSerializable(typeof(PingCommand))]
                    public partial class AppJsonContext : JsonSerializerContext
                    {
                        public AppJsonContext() : base(null) { }
                        public override System.Text.Json.Serialization.Metadata.JsonTypeInfo? GetTypeInfo(Type type) => null;
                        protected override System.Text.Json.JsonSerializerOptions? GeneratedSerializerOptions => null;
                    }

                    public static partial class SampleLogs
                    {
                        [Microsoft.Extensions.Logging.LoggerMessage(1, "Ping")]
                        public static partial void LogPing(Microsoft.Extensions.Logging.ILogger logger);
                        public static partial void LogPing(Microsoft.Extensions.Logging.ILogger logger) { }
                    }

                    public static partial class SampleRegex
                    {
                        [GeneratedRegex("^[a-z]+$")]
                        public static partial Regex Identifier();
                        public static partial Regex Identifier() => new("^[a-z]+$");
                    }
                }
                """;

            var ct = TestContext.Current.CancellationToken;
            var compilation = CSharpCompilation.Create(
                "PackagedGeneratorsSafetyProbe",
                [CSharpSyntaxTree.ParseText(source, cancellationToken: ct)],
                References,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

            var generators = generatorTypes
                .Select(t => ((IIncrementalGenerator)Activator.CreateInstance(t)!).AsSourceGenerator())
                .ToArray();

            var driver = CSharpGeneratorDriver.Create(generators);
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics, ct);

            Assert.DoesNotContain(generatorDiagnostics, d => d.Severity >= DiagnosticSeverity.Warning);
            var generatedSources = outputCompilation.SyntaxTrees
                .Skip(1)
                .Select(t => t.GetText(ct).ToString())
                .ToArray();
            var combined = string.Join("\n", generatedSources);

            Assert.Contains("AddGeneratedHandlers", combined);
            Assert.Contains("AddGeneratedAotMetadata", combined);
            Assert.DoesNotContain("SampleLogs", combined);
            Assert.DoesNotContain("SampleRegex", combined);
            Assert.DoesNotContain("AppJsonContext", combined);

            using var peStream = new MemoryStream();
            var emitResult = outputCompilation.Emit(peStream, cancellationToken: ct);
            Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));
        }
    }

    public class HandlerRegistration
    {
        [Fact]
        public void QueryRegistration_CompilesAndRunsWithoutKeyedDependencyInjection()
        {
            const string source = """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { public int Count; }
                    public static class Extensions
                    {
                        public static IServiceCollection AddTransient(this IServiceCollection services, System.Type service, System.Type implementation)
                        {
                            if (service != typeof(HeroMessaging.Abstractions.Handlers.IQueryHandler<Sample.Query, int>) ||
                                implementation != typeof(Sample.Handler)) throw new System.InvalidOperationException();
                            ((ServiceCollection)services).Count++;
                            return services;
                        }
                    }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface IQueryHandler<TQuery, TResponse> { }
                }
                namespace Sample
                {
                    public sealed class Query { }
                    public sealed class Handler : HeroMessaging.Abstractions.Handlers.IQueryHandler<Query, int> { }
                    public static class Probe
                    {
                        public static int Run()
                        {
                            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                            GeneratedHandlerRegistrationExtensions.AddGeneratedHandlers(services);
                            return services.Count;
                        }
                    }
                }
                """;
            var references = References.Where(reference => reference.Display is not null &&
                new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "netstandard.dll" }
                    .Contains(Path.GetFileName(reference.Display), StringComparer.Ordinal));
            var compilation = CSharpCompilation.Create("LegacyDiQueryProbe", [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator().AsSourceGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            using var bytes = new MemoryStream();
            var result = output.Emit(bytes, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var assembly = System.Reflection.Assembly.Load(bytes.ToArray());
            var method = assembly.GetType("Sample.Probe", throwOnError: true)!.GetMethod("Run")!;
            Assert.Equal(1, Assert.IsType<int>(method.Invoke(null, null)));
        }

        [Fact]
        public void RegistersConcreteHandlersOnly()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                namespace HeroMessaging.Sample;
                public interface IMessageHandler { }
                public sealed class OrderHandler : IMessageHandler { }
                public abstract class BaseHandler : IMessageHandler { }
                """);

            Assert.Contains("GeneratedHandlerRegistrationExtensions", generated);
            Assert.Contains("OrderHandler", generated);
            Assert.DoesNotContain("BaseHandler", generated);
        }

        [Fact]
        public void SkipsOpenGenericHandlerClasses()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class ConcreteCommand { }
                    public sealed class GenericCommandHandler<T> : HeroMessaging.Abstractions.Handlers.ICommandHandler<T>
                    {
                        public Task HandleAsync(T command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class ConcreteCommandHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<ConcreteCommand>
                    {
                        public Task HandleAsync(ConcreteCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.Contains("ConcreteCommandHandler", generated);
            Assert.DoesNotContain("GenericCommandHandler", generated);
        }

        [Fact]
        public void SkipsNonGenericHandlersNestedInsideOpenGenericTypes()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class ConcreteCommand { }
                    public sealed class Outer<T>
                    {
                        public sealed class NestedHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<ConcreteCommand>
                        {
                            public Task HandleAsync(ConcreteCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }
                    }
                    public sealed class TopLevelHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<ConcreteCommand>
                    {
                        public Task HandleAsync(ConcreteCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.Contains("TopLevelHandler", generated);
            Assert.DoesNotContain("NestedHandler", generated);
        }

        [Fact]
        public void SkipsPrivateNestedHandlerClasses()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface IEventHandler<TEvent>
                    {
                        Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class ProbeEvent { }
                    file sealed class FileLocalHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                    {
                        public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public class InheritanceContainer
                    {
                        protected sealed class ProtectedNestedHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                        {
                            public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }

                        private protected sealed class PrivateProtectedNestedHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                        {
                            public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }

                        protected internal sealed class ProtectedInternalNestedHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                        {
                            public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }
                    }
                    internal static class Container
                    {
                        private sealed class PrivateNestedHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                        {
                            public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }

                        internal sealed class InternalNestedHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                        {
                            public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }

                        private sealed class PrivateOuter
                        {
                            public sealed class PublicInsidePrivateHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                            {
                                public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                            }
                        }
                    }
                    public sealed class TopLevelEventHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<ProbeEvent>
                    {
                        public Task HandleAsync(ProbeEvent @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.Contains("TopLevelEventHandler", generated);
            Assert.Contains("InternalNestedHandler", generated);
            Assert.Contains("ProtectedInternalNestedHandler", generated);
            Assert.DoesNotContain("PrivateNestedHandler", generated);
            Assert.DoesNotContain("PublicInsidePrivateHandler", generated);
            Assert.DoesNotContain("FileLocalHandler", generated);
            Assert.DoesNotContain("ProtectedNestedHandler", generated);
            Assert.DoesNotContain("PrivateProtectedNestedHandler", generated);
        }

        [Fact]
        public void TypedDispatch_GeneratesDeduplicatedDispatchAsyncExtensions()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IKeyedServiceProvider { }
                }
                namespace HeroMessaging.Abstractions
                {
                    public interface ICommandSender { }
                    public interface IQuerySender { }
                    public static class ExtensionsToICommandSender
                    {
                        public static Task SendCommandAsync<TCommand>(this ICommandSender sender, TCommand command, CancellationToken ct = default) => Task.CompletedTask;
                        public static Task<TResponse> SendCommandAsync<TCommand, TResponse>(this ICommandSender sender, TCommand command, CancellationToken ct = default) => Task.FromResult<TResponse>(default!);
                    }
                    public static class ExtensionsToIQuerySender
                    {
                        public static Task<TResponse> SendQueryAsync<TQuery, TResponse>(this IQuerySender sender, TQuery query, CancellationToken ct = default) => Task.FromResult<TResponse>(default!);
                    }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                    public interface ICommandHandler<TCommand, TResponse>
                    {
                        Task<TResponse> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                    public interface IQueryHandler<TQuery, TResponse>
                    {
                        Task<TResponse> HandleAsync(TQuery query, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class VoidCmd { }
                    public sealed class RespCmd { }
                    public sealed class DualCmd { }
                    public sealed class MyQuery { }
                    internal sealed class InternalCmd { }
                    public static class HiddenOwner
                    {
                        private sealed class HiddenCmd { }
                        public sealed class HiddenCmdHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<HiddenCmd>
                        {
                            public Task HandleAsync(HiddenCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                        }
                    }
                    public sealed class VoidCmdHandler1 : HeroMessaging.Abstractions.Handlers.ICommandHandler<VoidCmd>
                    {
                        public Task HandleAsync(VoidCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class VoidCmdHandler2 : HeroMessaging.Abstractions.Handlers.ICommandHandler<VoidCmd>
                    {
                        public Task HandleAsync(VoidCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class RespCmdHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<RespCmd, int>
                    {
                        public Task<int> HandleAsync(RespCmd command, CancellationToken cancellationToken = default) => Task.FromResult(1);
                    }
                    public sealed class DualVoidHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<DualCmd>
                    {
                        public Task HandleAsync(DualCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class DualRespHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<DualCmd, string>
                    {
                        public Task<string> HandleAsync(DualCmd command, CancellationToken cancellationToken = default) => Task.FromResult("ok");
                    }
                    public sealed class MyQueryHandler : HeroMessaging.Abstractions.Handlers.IQueryHandler<MyQuery, string>
                    {
                        public Task<string> HandleAsync(MyQuery query, CancellationToken cancellationToken = default) => Task.FromResult("q");
                    }
                    internal sealed class InternalCmdHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<InternalCmd>
                    {
                        public Task HandleAsync(InternalCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.Contains("public static global::System.Threading.Tasks.Task DispatchAsync(", generated);
            Assert.Contains("SendCommandAsync<global::Sample.VoidCmd>(sender, command, cancellationToken)", generated);
            Assert.Contains("SendCommandAsync<global::Sample.RespCmd, int>(sender, command, cancellationToken)", generated);
            Assert.Contains("SendCommandAsync<global::Sample.DualCmd, string>(sender, command, cancellationToken)", generated);
            Assert.DoesNotContain("SendCommandAsync<global::Sample.DualCmd>(sender, command, cancellationToken)", generated);
            Assert.Contains("SendQueryAsync<global::Sample.MyQuery, string>(sender, query, cancellationToken)", generated);
            Assert.Contains("internal static global::System.Threading.Tasks.Task DispatchAsync(", generated);
            Assert.Contains("SendCommandAsync<global::Sample.InternalCmd>(sender, command, cancellationToken)", generated);
            Assert.DoesNotContain("SendCommandAsync<global::Sample.HiddenOwner.HiddenCmd>", generated);
            Assert.Equal(1, generated.Split("SendCommandAsync<global::Sample.VoidCmd>").Length - 1);
        }

        [Fact]
        public void TypedDispatch_OmittedWhenAbstractionsTypedExtensionsAbsent()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IKeyedServiceProvider { }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class PingCmd { }
                    public sealed class PingHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<PingCmd>
                    {
                        public Task HandleAsync(PingCmd command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.DoesNotContain("DispatchAsync(", generated);
            Assert.DoesNotContain("ExtensionsToICommandSender", generated);
            Assert.DoesNotContain("ExtensionsToIQuerySender", generated);
        }

        [Fact]
        public void CommandRegistration_GeneratesKeyedDispatchWhenKeyedDiAvailable()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IKeyedServiceProvider { }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand>
                    {
                        Task HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                    public interface ICommandHandler<TCommand, TResponse>
                    {
                        Task<TResponse> HandleAsync(TCommand command, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class VoidCommand { }
                    public sealed class ResponseCommand { }
                    public sealed class VoidHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<VoidCommand>
                    {
                        public Task HandleAsync(VoidCommand command, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class ResponseHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<ResponseCommand, int>
                    {
                        public Task<int> HandleAsync(ResponseCommand command, CancellationToken cancellationToken = default) => Task.FromResult(42);
                    }
                }
                """);

            Assert.Contains("services.AddKeyedTransient<global::System.Tuple<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task>>>(", generated);
            Assert.Contains("(typeof(global::HeroMessaging.Abstractions.Handlers.ICommandHandler<>), typeof(global::Sample.VoidCommand)), static (provider, _) =>", generated);
            Assert.Contains("services.AddKeyedTransient<global::System.Tuple<object, global::System.Type, global::System.Func<object, object, global::System.Threading.CancellationToken, global::System.Threading.Tasks.Task<int>>>>(", generated);
            Assert.Contains("(typeof(global::HeroMessaging.Abstractions.Handlers.ICommandHandler<,>), typeof(global::Sample.ResponseCommand)), static (provider, _) =>", generated);
        }

        [Fact]
        public void CommandRegistration_CompilesAndRunsWithoutKeyedDependencyInjection()
        {
            const string source = """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { public int Count; }
                    public static class Extensions
                    {
                        public static IServiceCollection AddTransient(this IServiceCollection services, System.Type service, System.Type implementation)
                        {
                            ((ServiceCollection)services).Count++;
                            return services;
                        }
                    }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface ICommandHandler<TCommand> { }
                    public interface ICommandHandler<TCommand, TResponse> { }
                }
                namespace Sample
                {
                    public sealed class VoidCmd { }
                    public sealed class RespCmd { }
                    public sealed class VoidHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<VoidCmd> { }
                    public sealed class RespHandler : HeroMessaging.Abstractions.Handlers.ICommandHandler<RespCmd, int> { }
                    public static class Probe
                    {
                        public static int Run()
                        {
                            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                            GeneratedHandlerRegistrationExtensions.AddGeneratedHandlers(services);
                            return services.Count;
                        }
                    }
                }
                """;
            var references = References.Where(reference => reference.Display is not null &&
                new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "netstandard.dll" }
                    .Contains(Path.GetFileName(reference.Display), StringComparer.Ordinal));
            var compilation = CSharpCompilation.Create("LegacyDiCommandProbe", [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator().AsSourceGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            using var bytes = new MemoryStream();
            var result = output.Emit(bytes, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var assembly = System.Reflection.Assembly.Load(bytes.ToArray());
            var method = assembly.GetType("Sample.Probe", throwOnError: true)!.GetMethod("Run")!;
            Assert.Equal(2, Assert.IsType<int>(method.Invoke(null, null)));
        }

        [Fact]
        public void EventRegistration_GeneratesDeduplicatedKeyedSingletonDispatchWhenKeyedDiAvailable()
        {
            var generated = Generate(new HandlerRegistrationGenerator(), """
                using System.Threading;
                using System.Threading.Tasks;
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IKeyedServiceProvider { }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface IEventHandler<TEvent>
                    {
                        Task HandleAsync(TEvent @event, CancellationToken cancellationToken = default);
                    }
                }
                namespace Sample
                {
                    public sealed class OrderCreated { }
                    public sealed class FirstHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<OrderCreated>
                    {
                        public Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                    public sealed class SecondHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<OrderCreated>
                    {
                        public Task HandleAsync(OrderCreated @event, CancellationToken cancellationToken = default) => Task.CompletedTask;
                    }
                }
                """);

            Assert.Contains("FirstHandler", generated);
            Assert.Contains("SecondHandler", generated);
            Assert.Contains("services.AddKeyedSingleton(", generated);
            Assert.Contains("(typeof(global::HeroMessaging.Abstractions.Handlers.IEventHandler<>), typeof(global::Sample.OrderCreated)),", generated);
            var occurrences = generated.Split("services.AddKeyedSingleton(").Length - 1;
            Assert.Equal(1, occurrences);
        }

        [Fact]
        public void EventRegistration_CompilesAndRunsWithoutKeyedDependencyInjection()
        {
            const string source = """
                namespace Microsoft.Extensions.DependencyInjection
                {
                    public interface IServiceCollection { }
                    public sealed class ServiceCollection : IServiceCollection { public int Count; }
                    public static class Extensions
                    {
                        public static IServiceCollection AddTransient(this IServiceCollection services, System.Type service, System.Type implementation)
                        {
                            ((ServiceCollection)services).Count++;
                            return services;
                        }
                    }
                }
                namespace HeroMessaging.Abstractions.Handlers
                {
                    public interface IEventHandler<TEvent> { }
                }
                namespace Sample
                {
                    public sealed class OrderCreated { }
                    public sealed class FirstHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<OrderCreated> { }
                    public sealed class SecondHandler : HeroMessaging.Abstractions.Handlers.IEventHandler<OrderCreated> { }
                    public static class Probe
                    {
                        public static int Run()
                        {
                            var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
                            GeneratedHandlerRegistrationExtensions.AddGeneratedHandlers(services);
                            return services.Count;
                        }
                    }
                }
                """;
            var references = References.Where(reference => reference.Display is not null &&
                new[] { "System.Private.CoreLib.dll", "System.Runtime.dll", "netstandard.dll" }
                    .Contains(Path.GetFileName(reference.Display), StringComparer.Ordinal));
            var compilation = CSharpCompilation.Create("LegacyDiEventProbe", [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.Current.CancellationToken)], references,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            var driver = CSharpGeneratorDriver.Create(new HandlerRegistrationGenerator().AsSourceGenerator());
            driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics, TestContext.Current.CancellationToken);
            Assert.DoesNotContain(diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
            using var bytes = new MemoryStream();
            var result = output.Emit(bytes, cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(result.Success, string.Join("\n", result.Diagnostics));
            var assembly = System.Reflection.Assembly.Load(bytes.ToArray());
            var method = assembly.GetType("Sample.Probe", throwOnError: true)!.GetMethod("Run")!;
            Assert.Equal(2, Assert.IsType<int>(method.Invoke(null, null)));
        }
    }

    private static string Generate(IIncrementalGenerator generator, string source)
    {
        var compilation = CSharpCompilation.Create(
            "GeneratorTest",
            [CSharpSyntaxTree.ParseText(source)],
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(generator.AsSourceGenerator()).RunGenerators(compilation);
        var result = driver.GetRunResult();

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return string.Join("\n", result.Results[0].GeneratedSources.Select(item => item.SourceText.ToString()));
    }
}
