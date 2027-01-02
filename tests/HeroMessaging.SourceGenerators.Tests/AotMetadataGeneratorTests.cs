using HeroMessaging.SourceGenerators.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HeroMessaging.SourceGenerators.Tests;

[Trait("Category", "Unit")]
public sealed class AotMetadataGeneratorTests
{
    private static readonly MetadataReference[] References =
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator)
        .Select(path => MetadataReference.CreateFromFile(path))];

    private const string StubContracts = """
        namespace HeroMessaging.Abstractions.Messages
        {
            public interface IMessage { }
        }
        namespace HeroMessaging.Abstractions.Storage
        {
            public interface IMessageTypeResolver
            {
                System.Type? Resolve(string typeName);
            }
            public sealed class RegisteredMessageTypeResolver : IMessageTypeResolver
            {
                public RegisteredMessageTypeResolver Register<TMessage>() where TMessage : HeroMessaging.Abstractions.Messages.IMessage => this;
                public System.Type? Resolve(string typeName) => null;
            }
        }
        namespace HeroMessaging.Abstractions.Serialization
        {
            public interface IMessageSerializer
            {
                System.Threading.Tasks.ValueTask<byte[]> SerializeAsync<T>(T message, System.Threading.CancellationToken cancellationToken = default);
            }
            public interface IMessageSerializationDispatcher
            {
                bool TrySerializeAsync(
                    IMessageSerializer serializer,
                    HeroMessaging.Abstractions.Messages.IMessage message,
                    System.Threading.CancellationToken cancellationToken,
                    out System.Threading.Tasks.ValueTask<byte[]> result);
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
        """;

    [Fact]
    public void GeneratesResolverDispatcherAndPlugins_OrdersDerivedBeforeBaseAndCompilesCleanly()
    {
        var part1 = """
            using HeroMessaging.Abstractions.Messages;
            using HeroMessaging.Abstractions.Plugins;
            namespace Sample;
            public abstract class AbstractMessage : IMessage { }
            public class BaseEvent : IMessage { }
            public sealed class DerivedEvent : BaseEvent { }
            public sealed partial record OrderCreated : IMessage { }
            public readonly record struct PingStruct : IMessage;
            public sealed class GenericMessage<T> : IMessage { }
            public sealed class Outer
            {
                private sealed class HiddenMessage : IMessage { }
            }
            file sealed class FileLocalMessage : IMessage { }
            public sealed class SamplePlugin : IMessagingPlugin
            {
                public string Name => "Sample";
                public void Configure(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { }
            }
            """;

        var part2 = """
            using HeroMessaging.Abstractions.Messages;
            namespace Sample;
            public sealed partial record OrderCreated : IMessage { }
            """;

        // Include nested-in-open-generic test, zero warnings, keyword namespace sanitization, and runtime idempotent single-disposal check
        var (generated, outputDiagnostics) = RunGenerator(StubContracts, part1, part2);

        Assert.DoesNotContain(outputDiagnostics, d => d.Severity >= DiagnosticSeverity.Warning);
        Assert.NotEmpty(generated);

        // Included concrete accessible types
        Assert.Contains("resolver.Register<global::Sample.BaseEvent>();", generated);
        Assert.Contains("resolver.Register<global::Sample.DerivedEvent>();", generated);
        Assert.Contains("resolver.Register<global::Sample.OrderCreated>();", generated);
        Assert.Contains("resolver.Register<global::Sample.PingStruct>();", generated);
        Assert.Contains("global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<global::HeroMessaging.Abstractions.Plugins.IMessagingPlugin, global::Sample.SamplePlugin>());", generated);
        Assert.Contains("AddGeneratedAotMetadata(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)", generated);

        // Excluded types
        Assert.DoesNotContain("AbstractMessage", generated);
        Assert.DoesNotContain("GenericMessage", generated);
        Assert.DoesNotContain("HiddenMessage", generated);
        Assert.DoesNotContain("FileLocalMessage", generated);

        // Partial deduplication (exactly once in resolver) and derived-before-base switch ordering
        Assert.Equal(2, generated.Split("resolver.Register<global::Sample.OrderCreated>();").Length);
        var derivedIndex = generated.IndexOf("case global::Sample.DerivedEvent typed:", StringComparison.Ordinal);
        var baseIndex = generated.IndexOf("case global::Sample.BaseEvent typed:", StringComparison.Ordinal);
        Assert.True(derivedIndex > 0 && baseIndex > derivedIndex, "DerivedEvent must appear before BaseEvent in switch.");
        Assert.DoesNotContain("services.AddSingleton<global::HeroMessaging.Abstractions.Plugins.IMessagingPlugin, ", generated);
        Assert.DoesNotContain("services.AddSingleton<global::Sample.SamplePlugin>();", generated);
        Assert.DoesNotContain("sp.GetRequiredService<global::Sample.SamplePlugin>()", generated);
    }

    [Fact]
    public void GeneratesNothing_WhenNoMessagesOrPluginsExist()
    {
        var (generated, outputDiagnostics) = RunGenerator(StubContracts, """
            namespace Empty;
            public sealed class PlainType { }
            """);

        Assert.DoesNotContain(outputDiagnostics, d => d.Severity >= DiagnosticSeverity.Warning);
        Assert.Equal(string.Empty, generated);
    }

    [Fact]
    public void ExcludesNestedInOpenGeneric_AndEscapesKeywordNamespaceSegments()
    {
        var source = """
            using HeroMessaging.Abstractions.Messages;
            public sealed class OuterGeneric<T>
            {
                public sealed class NestedInGeneric : IMessage { }
            }
            public ref struct RefStructMessage : IMessage
            {
                public System.Guid MessageId => System.Guid.Empty;
                public System.DateTimeOffset Timestamp => System.DateTimeOffset.UnixEpoch;
                public string? CorrelationId => null;
                public string? CausationId => null;
                public System.Collections.Generic.Dictionary<string, object>? Metadata => null;
            }
            public sealed class GlobalMessage : IMessage { }
            """;

        var (generated, outputDiagnostics) = RunGeneratorWithAssemblyName(
            "namespace.class.0test",
            StubContracts,
            source);

        Assert.DoesNotContain(outputDiagnostics, d => d.Severity >= DiagnosticSeverity.Warning);
        Assert.DoesNotContain("NestedInGeneric", generated);
        Assert.DoesNotContain("RefStructMessage", generated);
        Assert.Contains("resolver.Register<global::GlobalMessage>();", generated);
        Assert.Contains("namespace @namespace.@class._0test", generated);
    }

    [Fact]
    public void AddGeneratedPlugins_IsIdempotent_AndDisposesDisposablePluginOnce()
    {
        var pluginSource = """
            using System;
            using HeroMessaging.Abstractions.Plugins;
            using Microsoft.Extensions.DependencyInjection;
            namespace SamplePlugins;
            public sealed class DisposablePlugin : IMessagingPlugin, IDisposable
            {
                public static int DisposeCount;
                public string Name => "Disposable";
                public void Configure(IServiceCollection services) { }
                public void Dispose() => DisposeCount++;
            }
            """;

        var ct = TestContext.Current.CancellationToken;
        var syntaxTrees = new[] { CSharpSyntaxTree.ParseText(StubContracts, cancellationToken: ct), CSharpSyntaxTree.ParseText(pluginSource, cancellationToken: ct) };
        var compilation = CSharpCompilation.Create(
            "AotMetadataGeneratorTests.Plugins",
            syntaxTrees,
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var generator = new AotMetadataGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics, ct);
        Assert.DoesNotContain(generatorDiagnostics, d => d.Severity >= DiagnosticSeverity.Warning);

        using var peStream = new MemoryStream();
        var emitResult = outputCompilation.Emit(peStream, cancellationToken: ct);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));

        var assembly = System.Reflection.Assembly.Load(peStream.ToArray());
        var extensionsType = assembly.GetType("SamplePlugins.GeneratedAotMetadataExtensions", throwOnError: true)!;
        var addPlugins = extensionsType.GetMethod("AddGeneratedPlugins", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        var pluginType = assembly.GetType("SamplePlugins.DisposablePlugin", throwOnError: true)!;
        var disposeField = pluginType.GetField("DisposeCount", System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)!;
        disposeField.SetValue(null, 0);

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        addPlugins.Invoke(null, [services]);
        addPlugins.Invoke(null, [services]);
        Assert.Single(services);

        var pluginInterface = assembly.GetType("HeroMessaging.Abstractions.Plugins.IMessagingPlugin", throwOnError: true)!;
        var builderExtensionsType = Type.GetType("Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions, Microsoft.Extensions.DependencyInjection", throwOnError: true)!;
        var buildMethod = builderExtensionsType.GetMethod("BuildServiceProvider", [typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)])!;
        using (var provider = (IDisposable)buildMethod.Invoke(null, [services])!)
        {
            var sp = (IServiceProvider)provider;
            var enumerableType = typeof(IEnumerable<>).MakeGenericType(pluginInterface);
            var resolved = ((System.Collections.IEnumerable)sp.GetService(enumerableType)!).Cast<object>().ToArray();
            Assert.Single(resolved);
        }

        Assert.Equal(1, (int)disposeField.GetValue(null)!);
    }

    private static (string GeneratedSource, IReadOnlyList<Diagnostic> OutputDiagnostics) RunGenerator(params string[] sources) =>
        RunGeneratorWithAssemblyName("AotMetadataGeneratorTests.Dynamic", sources);

    private static (string GeneratedSource, IReadOnlyList<Diagnostic> OutputDiagnostics) RunGeneratorWithAssemblyName(string assemblyName, params string[] sources)
    {
        var syntaxTrees = sources.Select(s => CSharpSyntaxTree.ParseText(s)).ToArray();
        var compilation = CSharpCompilation.Create(
            assemblyName,
            syntaxTrees,
            References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var generator = new AotMetadataGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(generator);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics);

        var runResult = driver.GetRunResult();
        var source = string.Join("\n", runResult.GeneratedTrees.Select(t => t.GetText().ToString()));
        var allDiagnostics = generatorDiagnostics.Concat(outputCompilation.GetDiagnostics()).ToArray();
        return (source, allDiagnostics);
    }
}
