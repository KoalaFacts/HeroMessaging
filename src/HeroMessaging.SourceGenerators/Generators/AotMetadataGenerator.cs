// Copyright (c) HeroMessaging Contributors. All rights reserved.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;

namespace HeroMessaging.SourceGenerators.Generators;

/// <summary>
/// Generates NativeAOT-compatible metadata helpers for discovered <c>IMessage</c> and <c>IMessagingPlugin</c> types:
/// <c>RegisteredMessageTypeResolver</c>, inheritance-ordered <c>IMessageSerializationDispatcher</c>,
/// and explicit <c>IMessagingPlugin</c> DI registrations.
/// </summary>
[Generator]
public class AotMetadataGenerator : IIncrementalGenerator
{
    /// <inheritdoc />
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var discoveredTypes = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => IsCandidateNode(node),
                transform: static (ctx, _) => GetDiscoveredTypeInfo(ctx))
            .Where(static info => info is not null)
            .Collect();

        var capabilities = context.CompilationProvider
            .Select(static (compilation, _) => new CompilationCapabilities(
                HasDi: compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.IServiceCollection") is not null,
                HasResolver: compilation.GetTypeByMetadataName("HeroMessaging.Abstractions.Storage.RegisteredMessageTypeResolver") is not null,
                HasDispatcher: compilation.GetTypeByMetadataName("HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher") is not null,
                HasPluginInterface: compilation.GetTypeByMetadataName("HeroMessaging.Abstractions.Plugins.IMessagingPlugin") is not null,
                AssemblyName: compilation.AssemblyName ?? "HeroMessaging.Generated"));

        var combined = discoveredTypes.Combine(capabilities);

        context.RegisterSourceOutput(combined, static (spc, pair) =>
        {
            var source = GenerateAotMetadataExtensions(pair.Left, pair.Right);
            if (source is null)
            {
                return;
            }

            spc.AddSource("AotMetadataExtensions.g.cs", SourceText.From(source, Encoding.UTF8));
        });
    }

    private static bool IsCandidateNode(SyntaxNode node)
    {
        return node is TypeDeclarationSyntax typeDecl &&
               typeDecl is ClassDeclarationSyntax or RecordDeclarationSyntax or StructDeclarationSyntax &&
               typeDecl.BaseList is not null &&
               !typeDecl.Modifiers.Any(static m => m.IsKind(SyntaxKind.AbstractKeyword));
    }

    private static bool HasOpenGenericContainingType(INamedTypeSymbol symbol)
    {
        for (var parent = symbol.ContainingType; parent is not null; parent = parent.ContainingType)
        {
            if (parent.TypeParameters.Length > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAccessibleToGeneratedExtension(INamedTypeSymbol symbol)
    {
        for (var current = symbol; current is not null; current = current.ContainingType)
        {
            if (current.IsFileLocal)
            {
                return false;
            }

            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
            {
                return false;
            }
        }

        return true;
    }

    private static int GetBaseTypeDepth(INamedTypeSymbol symbol)
    {
        var depth = 0;
        for (var current = symbol.BaseType; current is not null; current = current.BaseType)
        {
            depth++;
        }

        return depth;
    }

    private static DiscoveredTypeInfo? GetDiscoveredTypeInfo(GeneratorSyntaxContext context)
    {
        var typeDecl = (TypeDeclarationSyntax)context.Node;
        var symbol = context.SemanticModel.GetDeclaredSymbol(typeDecl);

        if (symbol is null ||
            symbol.IsAbstract ||
            symbol.IsRefLikeType ||
            symbol.TypeParameters.Length > 0 ||
            HasOpenGenericContainingType(symbol) ||
            !IsAccessibleToGeneratedExtension(symbol))
        {
            return null;
        }

        var isMessage = false;
        var isPlugin = false;
        var isClass = symbol.TypeKind == TypeKind.Class;

        foreach (var iface in symbol.AllInterfaces)
        {
            if (iface.Arity != 0)
            {
                continue;
            }

            var ns = iface.ContainingNamespace?.ToDisplayString();
            if (iface.Name == "IMessage" && ns == "HeroMessaging.Abstractions.Messages")
            {
                isMessage = true;
            }
            else if (isClass && iface.Name == "IMessagingPlugin" && ns == "HeroMessaging.Abstractions.Plugins")
            {
                isPlugin = true;
            }
        }

        if (!isMessage && !isPlugin)
        {
            return null;
        }

        var targetNs = symbol.ContainingNamespace is { IsGlobalNamespace: false } containingNs
            ? containingNs.ToDisplayString()
            : string.Empty;

        return new DiscoveredTypeInfo(
            FullyQualifiedName: symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
            Namespace: targetNs,
            IsMessage: isMessage,
            IsPlugin: isPlugin,
            BaseTypeDepth: GetBaseTypeDepth(symbol));
    }

    private static string? GenerateAotMetadataExtensions(
        ImmutableArray<DiscoveredTypeInfo?> discoveredInfos,
        CompilationCapabilities capabilities)
    {
        var uniqueByName = new Dictionary<string, DiscoveredTypeInfo>(StringComparer.Ordinal);
        foreach (var info in discoveredInfos)
        {
            if (info is null)
            {
                continue;
            }

            if (!uniqueByName.ContainsKey(info.FullyQualifiedName))
            {
                uniqueByName[info.FullyQualifiedName] = info;
            }
        }

        if (uniqueByName.Count == 0)
        {
            return null;
        }

        var messages = uniqueByName.Values
            .Where(static t => t.IsMessage)
            .OrderBy(static t => t.FullyQualifiedName, StringComparer.Ordinal)
            .ToList();

        var plugins = uniqueByName.Values
            .Where(static t => t.IsPlugin)
            .OrderBy(static t => t.FullyQualifiedName, StringComparer.Ordinal)
            .ToList();

        var emitResolver = messages.Count > 0 && capabilities.HasResolver;
        var emitDispatcher = messages.Count > 0 && capabilities.HasDispatcher;
        var emitPlugins = plugins.Count > 0 && capabilities.HasPluginInterface && capabilities.HasDi;

        if (!emitResolver && !emitDispatcher && !emitPlugins)
        {
            return null;
        }

        var targetNamespace = ResolveTargetNamespace(uniqueByName.Values, capabilities.AssemblyName);

        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine();
        if (capabilities.HasDi)
        {
            sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
            sb.AppendLine();
        }
        sb.AppendLine($"namespace {targetNamespace};");
        sb.AppendLine();
        sb.AppendLine("/// <summary>");
        sb.AppendLine("/// Auto-generated NativeAOT metadata helpers for discovered messages and plugins.");
        sb.AppendLine("/// </summary>");
        sb.AppendLine("public static class GeneratedAotMetadataExtensions");
        sb.AppendLine("{");

        if (emitResolver)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine($"    /// Creates a trim-safe <see cref=\"global::HeroMessaging.Abstractions.Storage.RegisteredMessageTypeResolver\"/> pre-populated with {messages.Count} discovered message type(s).");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static global::HeroMessaging.Abstractions.Storage.RegisteredMessageTypeResolver CreateGeneratedMessageTypeResolver()");
            sb.AppendLine("    {");
            sb.AppendLine("        var resolver = new global::HeroMessaging.Abstractions.Storage.RegisteredMessageTypeResolver();");
            foreach (var message in messages)
            {
                sb.AppendLine($"        resolver.Register<{message.FullyQualifiedName}>();");
            }
            sb.AppendLine("        return resolver;");
            sb.AppendLine("    }");
            sb.AppendLine();

            if (capabilities.HasDi)
            {
                sb.AppendLine("    /// <summary>");
                sb.AppendLine("    /// Registers the generated <see cref=\"global::HeroMessaging.Abstractions.Storage.IMessageTypeResolver\"/> singleton.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddGeneratedMessageTypeResolver(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
                sb.AppendLine("    {");
                sb.AppendLine("        if (services is null)");
                sb.AppendLine("        {");
                sb.AppendLine("            throw new global::System.ArgumentNullException(nameof(services));");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        services.AddSingleton<global::HeroMessaging.Abstractions.Storage.IMessageTypeResolver>(CreateGeneratedMessageTypeResolver());");
                sb.AppendLine("        return services;");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        if (emitDispatcher)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine($"    /// Creates a reflection-free <see cref=\"global::HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher\"/> covering {messages.Count} discovered message type(s).");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static global::HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher CreateGeneratedSerializationDispatcher()");
            sb.AppendLine("    {");
            sb.AppendLine("        return new GeneratedMessageSerializationDispatcher();");
            sb.AppendLine("    }");
            sb.AppendLine();

            if (capabilities.HasDi)
            {
                sb.AppendLine("    /// <summary>");
                sb.AppendLine("    /// Registers the generated <see cref=\"global::HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher\"/> singleton.");
                sb.AppendLine("    /// </summary>");
                sb.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddGeneratedSerializationDispatcher(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
                sb.AppendLine("    {");
                sb.AppendLine("        if (services is null)");
                sb.AppendLine("        {");
                sb.AppendLine("            throw new global::System.ArgumentNullException(nameof(services));");
                sb.AppendLine("        }");
                sb.AppendLine();
                sb.AppendLine("        services.AddSingleton<global::HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher>(CreateGeneratedSerializationDispatcher());");
                sb.AppendLine("        return services;");
                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        if (emitPlugins)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine($"    /// Explicitly registers all {plugins.Count} discovered <see cref=\"global::HeroMessaging.Abstractions.Plugins.IMessagingPlugin\"/> implementation(s) without reflection.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddGeneratedPlugins(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (services is null)");
            sb.AppendLine("        {");
            sb.AppendLine("            throw new global::System.ArgumentNullException(nameof(services));");
            sb.AppendLine("        }");
            sb.AppendLine();
            foreach (var plugin in plugins)
            {
                sb.AppendLine($"        global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddEnumerable(services, global::Microsoft.Extensions.DependencyInjection.ServiceDescriptor.Singleton<global::HeroMessaging.Abstractions.Plugins.IMessagingPlugin, {plugin.FullyQualifiedName}>());");
            }
            sb.AppendLine("        return services;");
            sb.AppendLine("    }");
            sb.AppendLine();
        }

        if (capabilities.HasDi)
        {
            sb.AppendLine("    /// <summary>");
            sb.AppendLine("    /// Registers all generated NativeAOT metadata helpers available for this assembly.");
            sb.AppendLine("    /// </summary>");
            sb.AppendLine("    public static global::Microsoft.Extensions.DependencyInjection.IServiceCollection AddGeneratedAotMetadata(this global::Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
            sb.AppendLine("    {");
            sb.AppendLine("        if (services is null)");
            sb.AppendLine("        {");
            sb.AppendLine("            throw new global::System.ArgumentNullException(nameof(services));");
            sb.AppendLine("        }");
            sb.AppendLine();
            if (emitResolver)
            {
                sb.AppendLine("        services.AddGeneratedMessageTypeResolver();");
            }
            if (emitDispatcher)
            {
                sb.AppendLine("        services.AddGeneratedSerializationDispatcher();");
            }
            if (emitPlugins)
            {
                sb.AppendLine("        services.AddGeneratedPlugins();");
            }
            sb.AppendLine("        return services;");
            sb.AppendLine("    }");
        }

        if (emitDispatcher)
        {
            var inheritanceOrdered = messages
                .OrderByDescending(static m => m.BaseTypeDepth)
                .ThenBy(static m => m.FullyQualifiedName, StringComparer.Ordinal)
                .ToList();

            sb.AppendLine();
            sb.AppendLine("    private sealed class GeneratedMessageSerializationDispatcher : global::HeroMessaging.Abstractions.Serialization.IMessageSerializationDispatcher");
            sb.AppendLine("    {");
            sb.AppendLine("        public bool TrySerializeAsync(");
            sb.AppendLine("            global::HeroMessaging.Abstractions.Serialization.IMessageSerializer serializer,");
            sb.AppendLine("            global::HeroMessaging.Abstractions.Messages.IMessage message,");
            sb.AppendLine("            global::System.Threading.CancellationToken cancellationToken,");
            sb.AppendLine("            out global::System.Threading.Tasks.ValueTask<byte[]> result)");
            sb.AppendLine("        {");
            sb.AppendLine("            if (serializer is null)");
            sb.AppendLine("            {");
            sb.AppendLine("                throw new global::System.ArgumentNullException(nameof(serializer));");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            if (message is null)");
            sb.AppendLine("            {");
            sb.AppendLine("                result = default;");
            sb.AppendLine("                return false;");
            sb.AppendLine("            }");
            sb.AppendLine();
            sb.AppendLine("            switch (message)");
            sb.AppendLine("            {");
            foreach (var message in inheritanceOrdered)
            {
                sb.AppendLine($"                case {message.FullyQualifiedName} typed:");
                sb.AppendLine("                    result = serializer.SerializeAsync(typed, cancellationToken);");
                sb.AppendLine("                    return true;");
            }
            sb.AppendLine("                default:");
            sb.AppendLine("                    result = default;");
            sb.AppendLine("                    return false;");
            sb.AppendLine("            }");
            sb.AppendLine("        }");
            sb.AppendLine("    }");
        }

        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string ResolveTargetNamespace(IEnumerable<DiscoveredTypeInfo> types, string assemblyName)
    {
        var mostCommon = types
            .Where(static t => t.Namespace.Length > 0)
            .GroupBy(static t => t.Namespace, StringComparer.Ordinal)
            .OrderByDescending(static g => g.Count())
            .ThenBy(static g => g.Key, StringComparer.Ordinal)
            .Select(static g => g.Key)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(mostCommon))
        {
            return mostCommon;
        }

        var segments = assemblyName
            .Split('.')
            .Select(SanitizeIdentifierSegment)
            .Where(static s => s.Length > 0)
            .ToArray();

        return segments.Length > 0 ? string.Join(".", segments) : "HeroMessaging.Generated";
    }

    private static string SanitizeIdentifierSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(segment.Length + 1);
        for (var i = 0; i < segment.Length; i++)
        {
            var ch = segment[i];
            if (i == 0 && char.IsDigit(ch))
            {
                sb.Append('_');
            }

            sb.Append(char.IsLetterOrDigit(ch) || ch == '_' ? ch : '_');
        }

        var sanitized = sb.ToString();
        return SyntaxFacts.GetKeywordKind(sanitized) != SyntaxKind.None ||
               SyntaxFacts.GetContextualKeywordKind(sanitized) != SyntaxKind.None
            ? "@" + sanitized
            : sanitized;
    }

    private sealed record DiscoveredTypeInfo(
        string FullyQualifiedName,
        string Namespace,
        bool IsMessage,
        bool IsPlugin,
        int BaseTypeDepth);

    private sealed record CompilationCapabilities(
        bool HasDi,
        bool HasResolver,
        bool HasDispatcher,
        bool HasPluginInterface,
        string AssemblyName);
}
